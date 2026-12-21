#pragma warning disable MBB001 // tests: fixed timestamps
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Vòng P3 nhánh A (lỗi thật người khó tính): audit đủ cho tạo/thu hồi
/// khoá API + nâng/hạ gói + chặn quota, chống bấm đúp tạo khoá API
/// (Idempotency-Key), gating Pro cho khoá kết nối và chính sách khoá cũ
/// tạm ngưng khi hạ về Miễn phí (vẫn xem/thu hồi/xoá được).
/// DB riêng để kiểm soát Edition của shop demo.
/// </summary>
public sealed class P3TrustFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"muonroi-p3trust-{Guid.NewGuid():N}.db");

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

public sealed class P3TrustTests(P3TrustFactory factory) : IClassFixture<P3TrustFactory>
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
        string token, HttpMethod method, string path, object? payload = null,
        string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await _client.SendAsync(request);
    }

    private async Task SetPlanAsync(string token, string plan)
    {
        HttpResponseMessage res = await SendAsync(token, HttpMethod.Post,
            "/api/billing/change-plan", new { plan });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    private async Task<JsonElement> AuditAsync(string token, string q)
    {
        HttpResponseMessage res = await SendAsync(token, HttpMethod.Get,
            "/api/admin/audit?take=200&q=" + Uri.EscapeDataString(q));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static int AuditCount(JsonElement audit, string action, string? detailsPart = null) =>
        audit.EnumerateArray().Count(e =>
            e.GetProperty("action").GetString() == action &&
            (detailsPart is null ||
             (e.GetProperty("details").GetString() ?? "").Contains(detailsPart)));

    [Fact]
    public async Task ApiKey_DoubleSubmitSameIdempotencyKey_CreatesOneKey_AndAuditsOnce()
    {
        string token = await LoginDemoAsync();
        await SetPlanAsync(token, "Pro");
        string idem = "p3-" + Guid.NewGuid().ToString("N");
        string name = "Khoá bấm đúp " + Guid.NewGuid().ToString("N")[..6];

        HttpResponseMessage first = await SendAsync(token, HttpMethod.Post,
            "/api/api-keys", new { name }, idem);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        JsonElement firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith("muonroi_", firstBody.GetProperty("apiKey").GetString());
        Assert.False(firstBody.GetProperty("replayed").GetBoolean());

        // Bấm đúp / thử lại cùng Idempotency-Key: không tạo khoá thứ hai,
        // không trả lại khoá gốc (máy chủ chỉ giữ hash).
        HttpResponseMessage second = await SendAsync(token, HttpMethod.Post,
            "/api/api-keys", new { name }, idem);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        JsonElement secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(secondBody.GetProperty("replayed").GetBoolean());
        Assert.Equal(firstBody.GetProperty("id").GetInt32(),
            secondBody.GetProperty("id").GetInt32());
        Assert.Equal(JsonValueKind.Null, secondBody.GetProperty("apiKey").ValueKind);

        JsonElement list = await (await SendAsync(token, HttpMethod.Get, "/api/api-keys"))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(list.GetProperty("keys").EnumerateArray(),
            k => k.GetProperty("name").GetString() == name);
        Assert.Equal(1, AuditCount(await AuditAsync(token, "apikey.create"),
            "apikey.create", name));

        // Thu hồi: audit một lần; thu hồi lại không ghi trùng.
        int id = firstBody.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(token, HttpMethod.Delete, $"/api/api-keys/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(token, HttpMethod.Delete, $"/api/api-keys/{id}")).StatusCode);
        Assert.Equal(1, AuditCount(await AuditAsync(token, "apikey.revoke"),
            "apikey.revoke", name));
    }

    [Fact]
    public async Task DowngradeToFree_ApiKeySuspendedButRevocable_AndPlanAuditSaysHa()
    {
        string token = await LoginDemoAsync();
        await SetPlanAsync(token, "Pro");
        string name = "Khoá hạ gói " + Guid.NewGuid().ToString("N")[..6];
        HttpResponseMessage created = await SendAsync(token, HttpMethod.Post,
            "/api/api-keys", new { name });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        int id = (await created.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetInt32();

        await SetPlanAsync(token, "Free");

        // Danh sách nói rõ tạm ngưng (không còn "Đang dùng" mâu thuẫn banner).
        JsonElement list = await (await SendAsync(token, HttpMethod.Get, "/api/api-keys"))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Free", list.GetProperty("plan").GetString());
        JsonElement key = list.GetProperty("keys").EnumerateArray()
            .First(k => k.GetProperty("id").GetInt32() == id);
        Assert.Equal("suspended", key.GetProperty("status").GetString());

        // Tạo mới bị chặn, thu hồi khoá cũ vẫn được.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(token, HttpMethod.Post, "/api/api-keys",
                new { name = "Khoá mới" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(token, HttpMethod.Delete, $"/api/api-keys/{id}")).StatusCode);

        // Audit phân biệt nâng/hạ gói.
        JsonElement audit = await AuditAsync(token, "billing.change_plan");
        Assert.True(AuditCount(audit, "billing.change_plan", "Hạ gói") >= 1);
        Assert.True(AuditCount(audit, "billing.change_plan", "Nâng gói") >= 1);
    }

    [Fact]
    public async Task Credentials_FreeGated403Audited_ProCreates_DowngradeSuspends()
    {
        string token = await LoginDemoAsync();
        await SetPlanAsync(token, "Free");
        string name = "Slack P3 " + Guid.NewGuid().ToString("N")[..6];
        object payload = new
        {
            name,
            type = "slack-webhook",
            values = new Dictionary<string, string>
            {
                ["webhookUrl"] = "https://hooks.slack.com/services/T000/B000/XXXX"
            }
        };

        HttpResponseMessage blocked = await SendAsync(token, HttpMethod.Post,
            "/api/studio/credentials", payload);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        string blockedBody = await blocked.Content.ReadAsStringAsync();
        Assert.Contains("gói Pro", blockedBody);
        Assert.True(AuditCount(await AuditAsync(token, "plan.gate_blocked"),
            "plan.gate_blocked", "Khoá kết nối") >= 1);

        await SetPlanAsync(token, "Pro");
        HttpResponseMessage created = await SendAsync(token, HttpMethod.Post,
            "/api/studio/credentials", payload);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        int id = (await created.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetInt32();

        await SetPlanAsync(token, "Free");
        JsonElement list = await (await SendAsync(token, HttpMethod.Get,
                "/api/studio/credentials")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Free", list.GetProperty("plan").GetString());
        JsonElement item = list.GetProperty("items").EnumerateArray()
            .First(c => c.GetProperty("id").GetInt32() == id);
        Assert.Equal("suspended", item.GetProperty("status").GetString());

        // Tạm ngưng: không kiểm tra được, vẫn xoá được.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(token, HttpMethod.Post,
                $"/api/studio/credentials/{id}/test", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(token, HttpMethod.Delete,
                $"/api/studio/credentials/{id}")).StatusCode);
    }

    [Fact]
    public async Task QuotaBlocked_OnDuplicate_Audited()
    {
        string token = await LoginDemoAsync();
        await SetPlanAsync(token, "Pro");
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        JsonElement crudGraph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "crud")
            .GetProperty("graph").Clone();

        string name = "P3 dup " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage saved = await SendAsync(token, HttpMethod.Post,
            "/api/studio/workflows",
            new { tenantId = "default", name, status = "draft", graph = crudGraph });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        int id = (await saved.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetInt32();

        // Về Free và lấp đầy hạn mức 5 quy trình (nếu chưa đầy).
        await SetPlanAsync(token, "Free");
        for (int i = 0; i < 10; i++)
        {
            HttpResponseMessage fill = await SendAsync(token, HttpMethod.Post,
                "/api/studio/workflows",
                new
                {
                    tenantId = "default",
                    name = "P3 fill " + Guid.NewGuid().ToString("N")[..8],
                    status = "draft",
                    graph = crudGraph
                });
            if (fill.StatusCode == HttpStatusCode.Forbidden) break;
            Assert.Equal(HttpStatusCode.Created, fill.StatusCode);
        }

        int before = AuditCount(await AuditAsync(token, "quota.blocked"),
            "quota.blocked", "nhân bản");
        HttpResponseMessage dup = await SendAsync(token, HttpMethod.Post,
            $"/api/studio/workflows/{id}/duplicate", new { });
        Assert.Equal(HttpStatusCode.Forbidden, dup.StatusCode);
        int after = AuditCount(await AuditAsync(token, "quota.blocked"),
            "quota.blocked", "nhân bản");
        Assert.Equal(before + 1, after);
    }
}
