using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.Core;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Nhánh C (core-demo-c): demo chạy trên lõi mới —
/// (1) wizard/bảng quyết định cộng dồn nhiều khoản giảm bằng CollectSum
/// của core, idempotency key chống chạy trùng khi xuất bản/áp đơn,
/// limits mặc định của core;
/// (2) golden-set bộ đơn mẫu: lưu baseline, chạy lại, báo case đổi +
/// delta tiền tiếng Việt.
/// </summary>
public sealed class CoreDemoCUnitTests
{
    private static PromotionRule AutoPromo(
        int id, string name, string type, decimal value,
        decimal minSubtotal = 0, string? tier = null) => new()
    {
        Id = id, TenantId = "t", Code = "@AUTO@" + id, Kind = "auto",
        Name = name, Description = name, DiscountType = type, Value = value,
        MinSubtotal = minSubtotal, RequiredTier = tier, IsActive = true
    };

    [Fact]
    public async Task CollectSum_StacksMultipleAutoPromotions()
    {
        var promos = new[]
        {
            AutoPromo(1, "Giảm 10% đơn từ 500k", "Percent", 0.10m, 500_000m),
            AutoPromo(2, "Giảm cố định 50k", "Fixed", 50_000m),
            AutoPromo(3, "Chỉ VIP giảm 5%", "Percent", 0.05m, tier: "vip"),
            AutoPromo(4, "Đơn từ 2 triệu giảm 100k", "Fixed", 100_000m, 2_000_000m)
        };
        AutoPromotionService.Result result =
            await AutoPromotionService.EvaluateCollectAsync(
                new DecisionTableExecutor(limits: RuleExecutionLimits.Default),
                promos, subtotal: 600_000m, tier: "vip");
        // 60.000 (10%) + 50.000 (cố định) + 30.000 (VIP 5%) = 140.000;
        // khoản ngưỡng 2 triệu không khớp nên không vào tổng CollectSum.
        Assert.Equal(140_000m, result.TotalAmount);
        Assert.Equal(["auto-promo-1", "auto-promo-2", "auto-promo-3"],
            result.CollectMatchedRowIds);
        Assert.Equal(3, result.Applied.Count);
    }

    [Fact]
    public async Task CollectPolicies_MinMaxCountAnyRuleOrderOutputOrder()
    {
        DecisionTable table = SeedData.BuildHitPolicyTables()
            .First(t => t.Id == "promotion-stacking");
        var executor = new HitPolicyExecutor(new DecisionTableExecutor());
        var facts = new Dictionary<string, object?>
            { ["tier"] = "vip", ["subtotal"] = 600_000m, ["couponCount"] = 2m };

        HitPolicyExecutor.Result min = await executor.ExecuteAsync(
            table, facts, HitPolicy.CollectMin);
        Assert.Equal(0.02m, min.Outputs["stackedDiscountRate"]);
        Assert.True(min.AggregatedByCore);

        HitPolicyExecutor.Result ruleOrder = await executor.ExecuteAsync(
            table, facts, HitPolicy.RuleOrder);
        Assert.Equal(["vip", "big-order", "multi-coupon"], ruleOrder.MatchedRowIds);
        Assert.Equal(3, ruleOrder.Rows.Count);

        HitPolicyExecutor.Result outputOrder = await executor.ExecuteAsync(
            table, facts, HitPolicy.OutputOrder);
        Assert.Equal(["multi-coupon", "big-order", "vip"], outputOrder.MatchedRowIds);

        // Any: các dòng khớp cho kết quả khác nhau -> lỗi tiếng Việt.
        await Assert.ThrowsAsync<HitPolicyExecutor.HitPolicyViolationException>(
            () => executor.ExecuteAsync(table, facts, HitPolicy.Any));
    }

    [Fact]
    public async Task DecisionTableLimits_DefaultGuardTrips()
    {
        // Limits mặc định của core chặn bảng quá nhiều fact thay vì chạy
        // không giới hạn.
        var executor = new DecisionTableExecutor(
            limits: new RuleExecutionLimits { MaxFacts = 1 });
        DecisionTable table = SeedData.BuildHitPolicyTables()
            .First(t => t.Id == "promotion-stacking");
        var facts = new Dictionary<string, object?>
            { ["tier"] = "vip", ["subtotal"] = 600_000m };
        await Assert.ThrowsAnyAsync<Exception>(
            () => executor.ExecuteAsync(table, facts));
    }
}

public sealed class CoreDemoCApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<(string Token, string TenantId)> GuestAsync()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        JsonElement guest = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (guest.GetProperty("token").GetString()!,
                guest.GetProperty("user").GetProperty("tenantId").GetString()!);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, bool Replayed)> SendAsync(
        string token, HttpMethod method, string url, object? body = null,
        string? idempotencyKey = null)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey is not null)
            req.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body is not null) req.Content = JsonContent.Create(body);
        HttpResponseMessage res = await _client.SendAsync(req);
        bool replayed = res.Headers.TryGetValues("Idempotency-Replayed", out var v) &&
                        v.FirstOrDefault() == "true";
        return (res.StatusCode,
            await res.Content.ReadFromJsonAsync<JsonElement>(), replayed);
    }

    [Fact]
    public void CoreLimitsAndIdempotencyStore_AreRegistered()
    {
        using IServiceScope scope = factory.Services.CreateScope();
        IOptions<MRuleEngineOptions> ruleOptions =
            scope.ServiceProvider.GetRequiredService<IOptions<MRuleEngineOptions>>();
        Assert.NotNull(ruleOptions.Value.ExecutionLimits);
        Assert.Equal(RuleExecutionLimits.DefaultMaxSteps,
            ruleOptions.Value.ExecutionLimits!.MaxSteps);
        Assert.NotNull(scope.ServiceProvider
            .GetRequiredService<IRuleIdempotencyStore>());
        Assert.NotNull(scope.ServiceProvider
            .GetRequiredService<IDecisionTableExecutor>());
    }

    [Fact]
    public async Task WizardPublish_SameIdempotencyKey_DoesNotRunTwice()
    {
        (string token, string tenantId) = await GuestAsync();
        string name = "KM chống trùng " + Guid.NewGuid().ToString("N")[..8];
        object payload = new
        {
            tenantId, name, mode = "percent", value = 10,
            minSubtotal = 500_000, status = "published"
        };
        string key = "test-publish-" + Guid.NewGuid().ToString("N")[..12];

        var first = await SendAsync(token, HttpMethod.Post,
            "/api/studio/promotion-wizard/save", payload, key);
        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.False(first.Replayed);

        var second = await SendAsync(token, HttpMethod.Post,
            "/api/studio/promotion-wizard/save", payload, key);
        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.True(second.Replayed);
        Assert.Equal(
            first.Body.GetProperty("workflow").GetProperty("id").GetInt32(),
            second.Body.GetProperty("workflow").GetProperty("id").GetInt32());
        Assert.Equal(
            first.Body.GetProperty("autoPromotion").GetProperty("version").GetInt32(),
            second.Body.GetProperty("autoPromotion").GetProperty("version").GetInt32());

        // Chỉ một khuyến mãi tự động, phiên bản 1 — không có version 2.
        var list = await SendAsync(token, HttpMethod.Get,
            $"/api/studio/promotion-wizard/auto-promotions?tenantId={tenantId}");
        JsonElement mine = list.Body.EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == name);
        Assert.Equal(1, mine.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task OrderCreate_SameIdempotencyKey_AppliesPromotionOnce()
    {
        (string token, string tenantId) = await GuestAsync();
        string name = "KM áp đơn " + Guid.NewGuid().ToString("N")[..8];
        var saved = await SendAsync(token, HttpMethod.Post,
            "/api/studio/promotion-wizard/save", new
            {
                tenantId, name, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "published"
            });
        Assert.Equal(HttpStatusCode.Created, saved.Status);

        string orderCode = "DH-" + Guid.NewGuid().ToString("N")[..6];
        object order = new
        {
            code = orderCode,
            customerName = "Khách chống trùng", total = 600_000, status = "new"
        };
        string key = "test-order-" + Guid.NewGuid().ToString("N")[..12];
        var first = await SendAsync(token, HttpMethod.Post,
            $"/api/dynamic/orders?tenantId={tenantId}", order, key);
        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.False(first.Replayed);
        JsonElement data = first.Body.GetProperty("record").GetProperty("data");
        Assert.Equal(60_000m, data.GetProperty("promotionDiscount").GetDecimal());
        Assert.Equal(583_200m, data.GetProperty("total").GetDecimal()); // gồm thuế 8% như xem trước (P6-A)

        var second = await SendAsync(token, HttpMethod.Post,
            $"/api/dynamic/orders?tenantId={tenantId}", order, key);
        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.True(second.Replayed);
        Assert.Equal(
            first.Body.GetProperty("record").GetProperty("id").GetInt32(),
            second.Body.GetProperty("record").GetProperty("id").GetInt32());

        var orders = await SendAsync(token, HttpMethod.Get,
            $"/api/dynamic/orders?tenantId={tenantId}");
        // Seeded sample orders carry no "code" field; match defensively.
        Assert.Single(orders.Body.EnumerateArray(), o =>
            o.GetProperty("data").TryGetProperty("code", out JsonElement code)
            && code.GetString() == orderCode);
    }

    [Fact]
    public async Task GoldenOrders_CaptureRunChangeDelta_ThenRebaseline()
    {
        (string token, string tenantId) = await GuestAsync();

        var before = await SendAsync(token, HttpMethod.Get,
            $"/api/studio/golden-orders?tenantId={tenantId}");
        Assert.False(before.Body.GetProperty("exists").GetBoolean());
        Assert.Contains("chưa có mốc", before.Body.GetProperty("message")
            .GetString(), StringComparison.OrdinalIgnoreCase);

        var captured = await SendAsync(token, HttpMethod.Post,
            "/api/studio/golden-orders/capture", new { tenantId });
        Assert.Equal(HttpStatusCode.OK, captured.Status);
        Assert.Equal(1, captured.Body.GetProperty("version").GetInt32());
        Assert.Equal(5, captured.Body.GetProperty("caseNames").GetArrayLength());

        var clean = await SendAsync(token, HttpMethod.Post,
            "/api/studio/golden-orders/run", new { tenantId });
        Assert.True(clean.Body.GetProperty("passed").GetBoolean());
        Assert.Equal(5, clean.Body.GetProperty("passedCount").GetInt32());

        // Xuất bản khuyến mãi tự động 10% đơn từ 500k: các đơn mẫu
        // 600k/1.500k phải đổi tiền, đơn 400k/250k giữ nguyên.
        string name = "KM golden " + Guid.NewGuid().ToString("N")[..8];
        var saved = await SendAsync(token, HttpMethod.Post,
            "/api/studio/promotion-wizard/save", new
            {
                tenantId, name, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "published"
            });
        Assert.Equal(HttpStatusCode.Created, saved.Status);

        var changed = await SendAsync(token, HttpMethod.Post,
            "/api/studio/golden-orders/run", new { tenantId });
        Assert.False(changed.Body.GetProperty("passed").GetBoolean());
        Assert.True(changed.Body.GetProperty("changedCount").GetInt32() >= 2);
        JsonElement vipCase = changed.Body.GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString()!.Contains("VIP"));
        Assert.Equal("changed", vipCase.GetProperty("status").GetString());
        JsonElement grandDiff = vipCase.GetProperty("diffs").EnumerateArray()
            .Single(d => d.GetProperty("key").GetString() == "grandTotal");
        // Giảm thêm 60.000đ tiền hàng, thuế giảm theo -> tổng trả giảm.
        Assert.True(grandDiff.GetProperty("delta").GetDecimal() < 0);
        Assert.Contains("Tổng khách trả", grandDiff.GetProperty("text").GetString());
        Assert.Contains("lệch", grandDiff.GetProperty("text").GetString());
        JsonElement smallCase = changed.Body.GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString()!.Contains("400.000"));
        Assert.Equal("passed", smallCase.GetProperty("status").GetString());

        // Chốt mốc mới (phiên bản 2) thì chạy lại phải xanh.
        var recaptured = await SendAsync(token, HttpMethod.Post,
            "/api/studio/golden-orders/capture", new { tenantId });
        Assert.Equal(2, recaptured.Body.GetProperty("version").GetInt32());
        var green = await SendAsync(token, HttpMethod.Post,
            "/api/studio/golden-orders/run", new { tenantId });
        Assert.True(green.Body.GetProperty("passed").GetBoolean());
    }
}
