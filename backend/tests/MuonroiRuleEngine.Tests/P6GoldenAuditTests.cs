#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P6 nhánh B (blind vòng 8):
///  1. Bộ đơn mẫu thành bộ hồi quy so với bản ĐANG CHẠY thật (không cần
///     lưu mốc trước, không so với "không giảm"): từng case PASS/ĐỔI +
///     delta tiền đúng; xuất bản xong so lại thì PASS hết.
///  2. Preset VIP + WELCOME10 khớp workflow: graph wizard vẫn áp mã của
///     shop như đơn thật; graph tự dựng thiếu bước Coupon thì nói rõ
///     không áp — và cây giải thích/facts chốt cùng tổng hiển thị
///     (không còn tổng nội bộ lệch tổng hiển thị).
///  3. Chặn quota ở giao diện (tạo quy trình thứ 6) ghi audit
///     quota.blocked tìm được trong Nhật ký; chưa đầy hạn mức thì
///     báo cáo từ client không tạo audit giả.
/// </summary>
public sealed class P6GoldenAuditTests(P6GoldenAuditTests.Factory factory)
    : IClassFixture<P6GoldenAuditTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new WebApplicationFactoryClientOptions { HandleCookies = false });

    public sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath =
            Path.Combine(Path.GetTempPath(), $"muonroi-p6b-{Guid.NewGuid():N}.db");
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

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(
        HttpMethod method, string url, object? body = null, string? token = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage res = await _client.SendAsync(req);
        string raw = await res.Content.ReadAsStringAsync();
        JsonElement parsed = string.IsNullOrWhiteSpace(raw)
            ? default : JsonDocument.Parse(raw).RootElement.Clone();
        return (res.StatusCode, parsed);
    }

    private async Task<(string Token, string TenantId)> GuestAsync()
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        return (body.GetProperty("token").GetString()!,
            body.GetProperty("user").GetProperty("tenantId").GetString()!);
    }

    private static JsonElement Case(JsonElement report, string nameContains) =>
        report.GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString()!
                .Contains(nameContains, StringComparison.Ordinal));

    [Fact]
    public async Task GoldenCompare_DraftVsPublished_DeltaExact_ThenPassAfterPublish()
    {
        var (token, tenantId) = await GuestAsync();
        string name = "KM P6 " + Guid.NewGuid().ToString("N")[..8];

        // Graph khuyến mãi đang sửa lấy từ wizard preview (10%, đơn từ 500k).
        var (previewStatus, preview) = await SendAsync(HttpMethod.Post,
            "/api/studio/promotion-wizard/preview", new
            {
                tenantId, name, mode = "percent", value = 10,
                minSubtotal = 500_000, sampleTier = "standard"
            }, token);
        Assert.Equal(HttpStatusCode.OK, previewStatus);
        JsonElement graph = preview.GetProperty("graph").Clone();

        // Chưa xuất bản: so với bản đang chạy thật, đơn đạt ngưỡng ĐỔI
        // đúng khoản giảm + thuế giảm theo (10% × 600k × 1,08 = 64.800).
        var (cmpStatus, report) = await SendAsync(HttpMethod.Post,
            "/api/studio/golden-orders/compare-published",
            new { tenantId, graph }, token);
        Assert.Equal(HttpStatusCode.OK, cmpStatus);
        Assert.Equal("published", report.GetProperty("kind").GetString());
        Assert.False(report.GetProperty("passed").GetBoolean());
        Assert.Equal(5, report.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, report.GetProperty("passedCount").GetInt32());
        Assert.Equal(3, report.GetProperty("changedCount").GetInt32());
        Assert.Contains("bản đang chạy", report.GetProperty("summary")
            .GetString(), StringComparison.OrdinalIgnoreCase);

        JsonElement standard600 = Case(report, "Đơn thường 600.000");
        Assert.Equal("changed", standard600.GetProperty("status").GetString());
        Assert.Equal("ĐỔI", standard600.GetProperty("statusLabel").GetString());
        Assert.Equal(-64_800m, standard600.GetProperty("grandDelta").GetDecimal());
        Assert.Equal(
            standard600.GetProperty("actualGrandTotal").GetDecimal() -
            standard600.GetProperty("expectedGrandTotal").GetDecimal(),
            standard600.GetProperty("grandDelta").GetDecimal());
        JsonElement grandDiff = standard600.GetProperty("diffs")
            .EnumerateArray()
            .Single(d => d.GetProperty("key").GetString() == "grandTotal");
        Assert.Contains("bản đang chạy", grandDiff.GetProperty("text").GetString());
        Assert.Contains("chênh", grandDiff.GetProperty("text").GetString());

        // Đơn VIP nhập WELCOME10: mã của shop áp ở CẢ hai phía (graph
        // wizard không tắt coupon), delta chỉ là khoản khuyến mãi mới.
        JsonElement vip = Case(report, "VIP");
        Assert.Equal("changed", vip.GetProperty("status").GetString());
        Assert.Equal(-64_800m, vip.GetProperty("grandDelta").GetDecimal());

        JsonElement gold = Case(report, "Gold");
        Assert.Equal(-162_000m, gold.GetProperty("grandDelta").GetDecimal());

        foreach (string passName in new[] { "400.000", "Silver" })
        {
            JsonElement pass = Case(report, passName);
            Assert.Equal("passed", pass.GetProperty("status").GetString());
            Assert.StartsWith("PASS", pass.GetProperty("statusLabel").GetString());
            Assert.Equal(0m, pass.GetProperty("grandDelta").GetDecimal());
        }

        // Xuất bản khuyến mãi đó: bản đang chạy đã gồm nó, so lại cùng
        // graph phải PASS cả 5 (không đếm trùng khoản giảm).
        var (saveStatus, _) = await SendAsync(HttpMethod.Post,
            "/api/studio/promotion-wizard/save", new
            {
                tenantId, name, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "published"
            }, token);
        Assert.Equal(HttpStatusCode.Created, saveStatus);

        var (cmp2Status, report2) = await SendAsync(HttpMethod.Post,
            "/api/studio/golden-orders/compare-published",
            new { tenantId, graph }, token);
        Assert.Equal(HttpStatusCode.OK, cmp2Status);
        Assert.True(report2.GetProperty("passed").GetBoolean(),
            report2.GetProperty("summary").GetString());
        Assert.Equal(5, report2.GetProperty("passedCount").GetInt32());
        Assert.All(report2.GetProperty("cases").EnumerateArray(),
            c => Assert.Equal(0m, c.GetProperty("grandDelta").GetDecimal()));
    }

    [Fact]
    public async Task GoldenCompare_NonPricingGraph_VietnameseError()
    {
        var (token, tenantId) = await GuestAsync();
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        JsonElement crud = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "crud")
            .GetProperty("graph").Clone();
        var (status, body) = await SendAsync(HttpMethod.Post,
            "/api/studio/golden-orders/compare-published",
            new { tenantId, graph = crud }, token);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("chỉ so được quy trình tính giá",
            body.GetProperty("error").GetString());
    }

    private static object VipCart(string tenantId) => new
    {
        tenantId,
        customer = new
        {
            id = "c-vip", name = "Khách VIP", tier = "vip", loyaltyYears = 6
        },
        items = new[]
        {
            new
            {
                sku = "AO-KHOAC-DA", name = "Áo khoác dạ nữ",
                category = "fashion", unitPrice = 600_000m,
                quantity = 1, stock = 5
            }
        },
        couponCode = "WELCOME10", region = "VN-HCM", country = "VN"
    };

    private static IEnumerable<JsonElement> FlattenTrace(JsonElement node)
    {
        yield return node;
        if (node.TryGetProperty("children", out JsonElement children))
            foreach (JsonElement child in children.EnumerateArray())
                foreach (JsonElement flat in FlattenTrace(child))
                    yield return flat;
    }

    private static void AssertTraceConsistent(JsonElement simBody)
    {
        JsonElement result = simBody.GetProperty("result");
        decimal grand = result.GetProperty("grandTotal").GetDecimal();
        // Facts nội bộ chốt cùng tổng hiển thị.
        Assert.Equal(grand, result.GetProperty("facts")
            .GetProperty("grandTotal").GetDecimal());
        Assert.Equal(result.GetProperty("couponStatus").GetString(),
            result.GetProperty("facts").GetProperty("couponStatus").GetString());
        // Cây giải thích: FINAL_PRICING chốt đúng tổng hiển thị,
        // COUPON_PROMOTION khớp trạng thái coupon của kết quả.
        var nodes = FlattenTrace(simBody.GetProperty("decisionTrace")
            .GetProperty("root")).ToList();
        JsonElement final = nodes.Single(n =>
            n.GetProperty("code").GetString() == "FINAL_PRICING");
        JsonElement finalGrand = final.GetProperty("changes").EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == "grandTotal");
        Assert.Equal(grand, finalGrand.GetProperty("after").GetDecimal());
        JsonElement coupon = nodes.Single(n =>
            n.GetProperty("code").GetString() == "COUPON_PROMOTION");
        bool couponApplied =
            result.GetProperty("couponStatus").GetString() == "applied";
        Assert.Equal(couponApplied, coupon.GetProperty("applied").GetBoolean());
    }

    [Fact]
    public async Task PresetVipWelcome10_WizardGraphAppliesCoupon_TraceConsistent()
    {
        var (token, tenantId) = await GuestAsync();
        string name = "KM preset P6 " + Guid.NewGuid().ToString("N")[..8];
        var (_, preview) = await SendAsync(HttpMethod.Post,
            "/api/studio/promotion-wizard/preview", new
            {
                tenantId, name, mode = "percent", value = 12,
                minSubtotal = 0, sampleTier = "vip"
            }, token);
        JsonElement graph = preview.GetProperty("graph").Clone();

        var (status, sim) = await SendAsync(HttpMethod.Post,
            "/api/studio/workflows/simulate",
            new { graph, request = VipCart(tenantId) }, token);
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement result = sim.GetProperty("result");
        // Graph wizard 3 bước không có bước Coupon nhưng mã của shop
        // vẫn áp như đơn thật (không còn "coupon không áp vì thiếu bước").
        Assert.Equal("applied", result.GetProperty("couponStatus").GetString());
        Assert.True(result.GetProperty("couponDiscountAmount").GetDecimal() > 0);
        AssertTraceConsistent(sim);
    }

    [Fact]
    public async Task PresetVipWelcome10_GraphWithoutCouponStep_ExplainsAndTraceConsistent()
    {
        var (token, tenantId) = await GuestAsync();
        // Quy trình tính giá tự dựng: giảm tuỳ chỉnh 12%, KHÔNG bước Coupon.
        object graph = new
        {
            workflow = "pricing",
            metadata = new Dictionary<string, string>
                { ["templateType"] = "pricing" },
            nodes = new object[]
            {
                new { id = "cart", type = "cart", label = "Giỏ hàng", order = 10, x = 60, y = 180 },
                new
                {
                    id = "promo", type = "customDiscount", label = "Giảm 12%",
                    order = 55, x = 380, y = 180,
                    config = new { mode = "percent", value = 12, minSubtotal = 0, requiredTier = "" }
                },
                new { id = "final", type = "final", label = "Tổng kết", order = 70, x = 700, y = 180 }
            },
            edges = new object[]
            {
                new { from = "cart", to = "promo" },
                new { from = "promo", to = "final" }
            }
        };
        var (status, sim) = await SendAsync(HttpMethod.Post,
            "/api/studio/workflows/simulate",
            new { graph, request = VipCart(tenantId) }, token);
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement result = sim.GetProperty("result");
        Assert.Equal("disabled", result.GetProperty("couponStatus").GetString());
        Assert.Equal(0m, result.GetProperty("couponDiscountAmount").GetDecimal());
        // Lý do rõ ràng trong bảng tiền + cây giải thích, không mâu thuẫn.
        JsonElement couponLine = result.GetProperty("breakdown").EnumerateArray()
            .Single(l => l.GetProperty("code").GetString() == "coupon");
        Assert.Contains("chưa có bước", couponLine.GetProperty("note").GetString());
        AssertTraceConsistent(sim);
        var nodes = FlattenTrace(sim.GetProperty("decisionTrace")
            .GetProperty("root")).ToList();
        JsonElement couponNode = nodes.Single(n =>
            n.GetProperty("code").GetString() == "COUPON_PROMOTION");
        Assert.Contains("chưa có bước", couponNode.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task QuotaBlocked_ClientReport_AuditedOnlyWhenReallyFull()
    {
        var (token, tenantId) = await GuestAsync(); // Free 5 tự tạo; 2 seed không tính quota (P6-C)
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string earlyName = $"ChuaDay P6 {suffix}";

        // Chưa đầy hạn mức: client báo chặn cũng không ghi audit giả.
        var (earlyStatus, early) = await SendAsync(HttpMethod.Post,
            "/api/studio/workflows/quota-blocked", new
            {
                tenantId, actionLabel = "Tạo khuyến mãi mới",
                workflowName = earlyName
            }, token);
        Assert.Equal(HttpStatusCode.OK, earlyStatus);
        Assert.False(early.GetProperty("blocked").GetBoolean());

        // Lấp đầy cả 5 suất tự tạo (seed không ăn quota, P6-C).
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        JsonElement graph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "crud")
            .GetProperty("graph").Clone();
        for (int i = 1; i <= 5; i++)
        {
            var (st, _) = await SendAsync(HttpMethod.Post,
                "/api/studio/workflows", new
                {
                    tenantId, name = $"LapDay P6 {suffix} {i}",
                    status = "draft", graph
                }, token);
            Assert.Equal(HttpStatusCode.Created, st);
        }

        // Tạo cái thứ 6 bị giao diện chặn từ đầu -> báo máy chủ ghi Nhật ký.
        string blockedName = $"ThuSau P6 {suffix}";
        var (status, body) = await SendAsync(HttpMethod.Post,
            "/api/studio/workflows/quota-blocked", new
            {
                tenantId, actionLabel = "Tạo khuyến mãi mới",
                workflowName = blockedName
            }, token);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("blocked").GetBoolean());
        Assert.Equal(5, body.GetProperty("used").GetInt32());
        Assert.Equal(5, body.GetProperty("max").GetInt32());

        var (logStatus, logs) = await SendAsync(HttpMethod.Get,
            "/api/studio/logs?take=200&q=" + Uri.EscapeDataString(blockedName),
            token: token);
        Assert.Equal(HttpStatusCode.OK, logStatus);
        var entries = logs.GetProperty("entries").EnumerateArray()
            .Where(e => e.GetProperty("source").GetString() == "audit").ToList();
        Assert.Contains(entries, e =>
            e.GetProperty("action").GetString() == "quota.blocked" &&
            e.GetProperty("actionLabelVi").GetString() ==
                "Bị chặn hạn mức (quota)" &&
            e.GetProperty("level").GetString() == "Warning" &&
            (e.GetProperty("message").GetString() ?? "").Contains("5/5") &&
            (e.GetProperty("message").GetString() ?? "")
                .Contains("Tạo khuyến mãi mới"));

        // Lần báo sớm (chưa đầy) không để lại dòng audit nào.
        var (_, earlyLogs) = await SendAsync(HttpMethod.Get,
            "/api/studio/logs?take=200&q=" + Uri.EscapeDataString(earlyName),
            token: token);
        Assert.DoesNotContain(earlyLogs.GetProperty("entries").EnumerateArray(),
            e => e.GetProperty("action").GetString() == "quota.blocked");
    }
}
