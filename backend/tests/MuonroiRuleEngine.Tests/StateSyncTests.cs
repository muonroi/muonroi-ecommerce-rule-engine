#pragma warning disable MBB001 // tests: fixed timestamps
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MuonroiRuleEngine.Api.Logging;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Vòng P2 đồng bộ trạng thái (blind vòng 3): gói/header khớp sau nâng cấp,
/// gating Pro khớp bảng giá (khoá API/phòng ban/khoá kết nối), audit ghi
/// hành động chính + chặn quota/gói, tìm kiếm nhật ký không bị bỏ qua.
/// DB riêng để kiểm soát Edition của shop demo (mặc định Free).
/// </summary>
public sealed class StateSyncFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"muonroi-statesync-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
        builder.UseSetting("Schedule:Enabled", "false");
        builder.UseEnvironment("Development");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }
}

public sealed class StateSyncTests(StateSyncFactory factory) : IClassFixture<StateSyncFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<string> LoginDemoAsync()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("token").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAsync(
        string token, HttpMethod method, string path, object? payload = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await _client.SendAsync(request);
    }

    private async Task SetPlanAsync(string token, string plan)
    {
        HttpResponseMessage res = await SendAsync(token, HttpMethod.Post,
            "/api/billing/change-plan", new { plan });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    private async Task<JsonElement> AuditAsync(string token, string? q = null)
    {
        HttpResponseMessage res = await SendAsync(token, HttpMethod.Get,
            "/api/admin/audit?take=200" + (q is null ? "" : "&q=" + Uri.EscapeDataString(q)));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static bool AuditHas(JsonElement audit, string action) =>
        (audit.ValueKind == JsonValueKind.Array ? audit : audit.GetProperty("entries"))
            .EnumerateArray()
            .Any(e => e.GetProperty("action").GetString() == action);

    [Fact]
    public async Task BillingPlans_Public_AndMe_Anonymous401()
    {
        JsonElement plans = await _client.GetFromJsonAsync<JsonElement>("/api/billing/plans");
        JsonElement free = plans.GetProperty("plans").EnumerateArray()
            .First(p => p.GetProperty("key").GetString() == "Free");
        Assert.Equal("Miễn phí", free.GetProperty("nameVi").GetString());
        Assert.Equal(5, free.GetProperty("maxWorkflows").GetInt32());
        JsonElement pro = plans.GetProperty("plans").EnumerateArray()
            .First(p => p.GetProperty("key").GetString() == "Pro");
        Assert.Contains(pro.GetProperty("featuresVi").EnumerateArray(),
            f => (f.GetString() ?? "").Contains("Phòng ban"));

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.GetAsync("/api/billing/me")).StatusCode);
    }

    [Fact]
    public async Task UpgradePro_BillingMeAndAuthMeReflectImmediately()
    {
        string token = await LoginDemoAsync();
        await SetPlanAsync(token, "Free");

        HttpResponseMessage upgrade = await SendAsync(token, HttpMethod.Post,
            "/api/billing/change-plan", new { plan = "Pro" });
        Assert.Equal(HttpStatusCode.OK, upgrade.StatusCode);
        JsonElement upgraded = await upgrade.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Pro", upgraded.GetProperty("plan").GetProperty("nameVi").GetString());
        Assert.NotEmpty(upgraded.GetProperty("invoices").EnumerateArray());

        // Trang Gói và header (qua /api/auth/me) phải khớp ngay, không kẹt Free.
        JsonElement me = await (await SendAsync(token, HttpMethod.Get, "/api/billing/me"))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Pro", me.GetProperty("plan").GetProperty("key").GetString());
        JsonElement authMe = await (await SendAsync(token, HttpMethod.Get, "/api/auth/me"))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Pro", authMe.GetProperty("user").GetProperty("edition").GetString());

        Assert.True(AuditHas(await AuditAsync(token, "billing.change_plan"),
            "billing.change_plan"));
    }

    [Fact]
    public async Task Free_ApiKeyOrgUnitNotifyKey_Blocked403Vietnamese_ThenProSucceeds()
    {
        string token = await LoginDemoAsync();
        await SetPlanAsync(token, "Free");

        HttpResponseMessage keyRes = await SendAsync(token, HttpMethod.Post,
            "/api/api-keys", new { name = "Khoá thử" });
        Assert.Equal(HttpStatusCode.Forbidden, keyRes.StatusCode);
        string keyBody = await keyRes.Content.ReadAsStringAsync();
        Assert.Contains("gói Pro", keyBody);
        Assert.Contains("Miễn phí", keyBody);

        HttpResponseMessage orgRes = await SendAsync(token, HttpMethod.Post,
            "/api/org-units", new { name = "Kinh doanh " + Guid.NewGuid().ToString("N")[..6] });
        Assert.Equal(HttpStatusCode.Forbidden, orgRes.StatusCode);
        Assert.Contains("Phòng ban", await orgRes.Content.ReadAsStringAsync());

        HttpResponseMessage notifyRes = await SendAsync(token, HttpMethod.Put,
            "/api/notify-channels/slack", new { secret = "xoxb-test", targetId = "#kenh" });
        Assert.Equal(HttpStatusCode.Forbidden, notifyRes.StatusCode);
        Assert.Contains("gói Pro", await notifyRes.Content.ReadAsStringAsync());

        // Bị chặn cũng phải có trong nhật ký kiểm toán.
        Assert.True(AuditHas(await AuditAsync(token, "plan.gate_blocked"),
            "plan.gate_blocked"));

        await SetPlanAsync(token, "Pro");
        HttpResponseMessage created = await SendAsync(token, HttpMethod.Post,
            "/api/api-keys", new { name = "Khoá thật" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonElement createdBody = await created.Content.ReadFromJsonAsync<JsonElement>();
        string rawKey = createdBody.GetProperty("apiKey").GetString()!;
        Assert.StartsWith("muonroi_", rawKey);

        // Danh sách không bao giờ trả lại khoá gốc.
        string listBody = await (await SendAsync(token, HttpMethod.Get, "/api/api-keys"))
            .Content.ReadAsStringAsync();
        Assert.DoesNotContain(rawKey, listBody);

        string unitName = "Kinh doanh " + Guid.NewGuid().ToString("N")[..6];
        HttpResponseMessage unit = await SendAsync(token, HttpMethod.Post,
            "/api/org-units", new { name = unitName });
        Assert.Equal(HttpStatusCode.Created, unit.StatusCode);
        HttpResponseMessage dup = await SendAsync(token, HttpMethod.Post,
            "/api/org-units", new { name = unitName });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
    }

    [Fact]
    public async Task Audit_RecordsPricingSimulatePublishAndQuotaBlock()
    {
        string token = await LoginDemoAsync();
        await SetPlanAsync(token, "Pro");

        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        JsonElement pricingGraph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "pricing")
            .GetProperty("graph").Clone();
        JsonElement crudGraph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "crud")
            .GetProperty("graph").Clone();

        // Chạy thử pricing (đã đăng nhập) -> audit pricing.simulate.
        HttpResponseMessage sim = await SendAsync(token, HttpMethod.Post,
            "/api/studio/workflows/simulate", new
            {
                graph = pricingGraph,
                request = new
                {
                    tenantId = "default",
                    customer = new { id = "c1", name = "An", tier = "vip", loyaltyYears = 6 },
                    items = new[]
                    {
                        new { sku = "SKU1", name = "Laptop", category = "electronics",
                              unitPrice = 600_000m, quantity = 1, stock = 5 }
                    },
                    couponCode = "WELCOME10", region = "VN-HCM", country = "VN"
                }
            });
        Assert.Equal(HttpStatusCode.OK, sim.StatusCode);
        Assert.True(AuditHas(await AuditAsync(token, "pricing.simulate"),
            "pricing.simulate"));

        // Xuất bản -> audit workflow.publish.
        string name = "Audit publish " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage publish = await SendAsync(token, HttpMethod.Post,
            "/api/studio/workflows",
            new { tenantId = "default", name, status = "published", graph = crudGraph });
        Assert.Equal(HttpStatusCode.Created, publish.StatusCode);
        Assert.True(AuditHas(await AuditAsync(token, "workflow.publish"),
            "workflow.publish"));

        // Về Free rồi tạo quy trình mới tới khi vượt hạn mức 5 -> 403 + audit.
        await SetPlanAsync(token, "Free");
        HttpResponseMessage? blocked = null;
        for (int i = 0; i < 10 && blocked is null; i++)
        {
            HttpResponseMessage res = await SendAsync(token, HttpMethod.Post,
                "/api/studio/workflows", new
                {
                    tenantId = "default",
                    name = "Quota " + Guid.NewGuid().ToString("N")[..8],
                    status = "draft",
                    graph = crudGraph
                });
            if (res.StatusCode == HttpStatusCode.Forbidden) blocked = res;
            else Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        }
        Assert.NotNull(blocked);
        Assert.Contains("hạn mức", await blocked!.Content.ReadAsStringAsync());
        Assert.True(AuditHas(await AuditAsync(token, "quota.blocked"), "quota.blocked"));
    }

    [Fact]
    public void LogSearch_MatchesOnlyDisplayedFields()
    {
        // P3-A: phạm vi tìm = trường hiển thị (nội dung/mức/nguồn/mã shop/
        // mã truy vết/mã lượt chạy). Tên property ẩn không khớp nữa.
        var buffer = new LogRingBuffer(capacity: 10);
        buffer.Add(new LogEntry(DateTime.UtcNow, "Information",
            "MuonroiRuleEngine.Api.Pricing", "Quote approved",
            new Dictionary<string, string>
            {
                ["CorrelationId"] = "abc123", ["TenantId"] = "default"
            },
            TenantId: "default"));
        buffer.Add(new LogEntry(DateTime.UtcNow, "Error", "Webhook",
            "Delivery failed", new Dictionary<string, string>()));

        Assert.Single(buffer.Query(null, "Error", 10, allTenants: true));
        Assert.Empty(buffer.Query(null, "CorrelationId", 10, allTenants: true));
        Assert.Single(buffer.Query(null, "abc123", 10, allTenants: true));
        Assert.Single(buffer.Query(null, "webhook", 10, allTenants: true));
        // Mã shop hiển thị thì tìm được; tên property ẩn "tenant" không
        // kéo về dòng chỉ vì nó có property TenantId (dòng 1 khớp nhờ
        // mã shop "default" chứa… không chứa "tenant" nên phải rỗng).
        Assert.Single(buffer.Query(null, "default", 10, allTenants: true));
        Assert.Empty(buffer.Query(null, "tenant", 10, allTenants: true));
        Assert.Empty(buffer.Query(null, "khong-ton-tai", 10, allTenants: true));
        Assert.Single(buffer.Query("Error", null, 10, allTenants: true));
    }
}
