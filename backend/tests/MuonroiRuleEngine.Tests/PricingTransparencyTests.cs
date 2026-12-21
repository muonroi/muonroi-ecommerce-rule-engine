#pragma warning disable MBB002 // tests use JsonSerializer directly for payload shaping
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Blind round 3, P2 group (1) — transparent pricing:
/// coupon is opt-in (empty field never auto-applies WELCOME10), the 8% tax
/// and the manual-review threshold are explained in the result, and
/// "Vì sao ra số này?" lists every money line — stacked discounts summing
/// exactly to the total discount (the loyalty line worth 30 was missing),
/// tax, shipping, and rules that did not apply with the reason.
/// </summary>
public sealed class PricingTransparencyTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static object VipCart(string? couponCode) => new
    {
        tenantId = "default",
        customer = new { id = "c1", name = "An Nguyen", tier = "vip", loyaltyYears = 6 },
        items = new[] { new { sku = "SKU1", name = "Laptop", category = "electronics", unitPrice = 600_000m, quantity = 1, stock = 5 } },
        couponCode, region = "VN-HCM", country = "VN"
    };

    private async Task<JsonElement> QuoteAsync(object payload)
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/pricing/quote", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<JsonElement> SimulateAsync(object request, string? customDiscountConfig = null)
    {
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>("/api/studio/workflow-templates");
        JsonElement graph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "pricing").GetProperty("graph").Clone();
        using JsonDocument doc = JsonDocument.Parse(graph.GetRawText());
        var nodes = doc.RootElement.GetProperty("nodes").EnumerateArray()
            .Select(n => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(n.GetRawText())!).ToList();
        if (customDiscountConfig is not null)
            foreach (var node in nodes.Where(n => n["type"].GetString() == "customDiscount"))
                node["config"] = JsonDocument.Parse(customDiscountConfig).RootElement.Clone();
        var payload = new
        {
            graph = new
            {
                workflow = "ecommerce-pricing",
                nodes,
                edges = doc.RootElement.GetProperty("edges"),
                metadata = doc.RootElement.GetProperty("metadata")
            },
            request
        };
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/studio/workflows/simulate", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static JsonElement Line(JsonElement result, string code) =>
        result.GetProperty("breakdown").EnumerateArray()
            .First(l => l.GetProperty("code").GetString() == code);

    /// <summary>Subtotal + every applied money line must equal the grand
    /// total, and discount lines must sum to the discount taken.</summary>
    private static void AssertBreakdownReconciles(JsonElement result)
    {
        var lines = result.GetProperty("breakdown").EnumerateArray().ToList();
        decimal moneySum = lines
            .Where(l => l.GetProperty("applied").GetBoolean() &&
                        l.GetProperty("kind").GetString() is "subtotal" or "discount" or "coupon"
                            or "shipping" or "tax" or "adjustment")
            .Sum(l => l.GetProperty("amount").GetDecimal());
        Assert.Equal(result.GetProperty("grandTotal").GetDecimal(), moneySum);
        decimal discountSum = lines
            .Where(l => l.GetProperty("applied").GetBoolean() &&
                        l.GetProperty("kind").GetString() == "discount")
            .Sum(l => l.GetProperty("amount").GetDecimal());
        Assert.Equal(-result.GetProperty("discountAmount").GetDecimal(), discountSum);
        Assert.Equal(
            result.GetProperty("discountAmount").GetDecimal() +
            result.GetProperty("couponDiscountAmount").GetDecimal(),
            result.GetProperty("totalDiscountAmount").GetDecimal());
    }

    [Fact]
    public async Task Quote_EmptyCoupon_NothingAutoApplied_AndExplained()
    {
        JsonElement body = await QuoteAsync(VipCart(""));
        Assert.Equal("none", body.GetProperty("couponStatus").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("couponCode").ValueKind);
        Assert.Equal(0m, body.GetProperty("couponDiscountAmount").GetDecimal());
        // 600.000 - 25% stacked discount = 450.000 merchandise, +8% tax = 486.000.
        Assert.Equal(486_000m, body.GetProperty("grandTotal").GetDecimal());

        JsonElement coupon = Line(body, "coupon");
        Assert.False(coupon.GetProperty("applied").GetBoolean());
        Assert.Contains("để trống", coupon.GetProperty("note").GetString());
        Assert.Contains("không tự áp", coupon.GetProperty("note").GetString());

        // The loyalty component blind round 3 could not find (5% of 600.000 = 30.000).
        JsonElement loyalty = Line(body, "loyalty-discount");
        Assert.True(loyalty.GetProperty("applied").GetBoolean());
        Assert.Equal(-30_000m, loyalty.GetProperty("amount").GetDecimal());
        Assert.Equal(-90_000m, Line(body, "tier-discount").GetProperty("amount").GetDecimal());
        Assert.Equal(-30_000m, Line(body, "decision-table-discount").GetProperty("amount").GetDecimal());
        // Rules that did not apply stay visible with the reason.
        Assert.False(Line(body, "seasonal-discount").GetProperty("applied").GetBoolean());
        Assert.False(Line(body, "first-order-discount").GetProperty("applied").GetBoolean());

        // Tax explained: rate, source and the base it is charged on.
        string taxNote = Line(body, "tax").GetProperty("note").GetString()!;
        Assert.Contains("8%", taxNote);
        Assert.Contains("450.000đ", taxNote);
        Assert.Contains("sau giảm", taxNote);
        Assert.Equal(36_000m, Line(body, "tax").GetProperty("amount").GetDecimal());
        Assert.True(Line(body, "shipping").GetProperty("applied").GetBoolean());

        // Manual-review threshold explained: subtotal 600.000đ reaches the
        // shop threshold 500.000đ (pre-discount), so review — not reject.
        string decision = body.GetProperty("decisionExplanation").GetString()!;
        Assert.Contains("Cần duyệt tay", decision);
        Assert.Contains("ngưỡng duyệt tay 500.000đ", decision);
        Assert.Contains("không phải từ chối", decision);
        AssertBreakdownReconciles(body);
    }

    [Fact]
    public async Task Quote_EnteredCoupon_AppliedAndLabelledOptIn()
    {
        JsonElement body = await QuoteAsync(VipCart("WELCOME10"));
        Assert.Equal("applied", body.GetProperty("couponStatus").GetString());
        Assert.Equal("WELCOME10", body.GetProperty("couponCode").GetString());
        Assert.Equal(50_000m, body.GetProperty("couponDiscountAmount").GetDecimal());
        Assert.Equal(432_000m, body.GetProperty("grandTotal").GetDecimal());
        JsonElement coupon = Line(body, "coupon");
        Assert.Contains("bạn đã nhập", coupon.GetProperty("label").GetString());
        // 10% of 600.000 = 60.000 but the code caps at 50.000 — cap spelled out.
        Assert.Contains("tối đa", coupon.GetProperty("note").GetString());
        AssertBreakdownReconciles(body);
    }

    [Fact]
    public async Task Simulate_EmptyCoupon_TemplateNodeDoesNotAutoApplyWelcome10()
    {
        // Regression: the pricing template's coupon node is configured with
        // WELCOME10; clearing the cart coupon field must still mean no coupon.
        JsonElement body = await SimulateAsync(VipCart(""));
        JsonElement result = body.GetProperty("result");
        Assert.Equal("none", result.GetProperty("couponStatus").GetString());
        Assert.Equal(0m, result.GetProperty("couponDiscountAmount").GetDecimal());
        Assert.Equal(486_000m, result.GetProperty("grandTotal").GetDecimal());
        JsonElement couponEffect = body.GetProperty("nodeEffects").EnumerateArray()
            .First(e => e.GetProperty("type").GetString() == "coupon");
        Assert.Contains("để trống", couponEffect.GetProperty("effectText").GetString());
        Assert.Contains("WELCOME10", couponEffect.GetProperty("effectText").GetString());
        AssertBreakdownReconciles(result);
    }

    [Fact]
    public async Task Simulate_EnteredCouponMatchingNode_Applies()
    {
        JsonElement body = await SimulateAsync(VipCart("WELCOME10"));
        JsonElement result = body.GetProperty("result");
        Assert.Equal("applied", result.GetProperty("couponStatus").GetString());
        Assert.Equal(50_000m, result.GetProperty("couponDiscountAmount").GetDecimal());
        Assert.Equal(432_000m, result.GetProperty("grandTotal").GetDecimal());
        AssertBreakdownReconciles(result);
    }

    [Fact]
    public async Task Simulate_CouponNotAcceptedByWorkflow_NotAppliedWithReason()
    {
        JsonElement body = await SimulateAsync(VipCart("SALE20"));
        JsonElement result = body.GetProperty("result");
        Assert.Equal("mismatch", result.GetProperty("couponStatus").GetString());
        Assert.Equal(0m, result.GetProperty("couponDiscountAmount").GetDecimal());
        string note = Line(result, "coupon").GetProperty("note").GetString()!;
        Assert.Contains("chỉ chấp nhận mã WELCOME10", note);
        AssertBreakdownReconciles(result);
    }

    [Fact]
    public async Task Simulate_CustomDiscountBelowThreshold_ExplainsWhyNotApplied()
    {
        var cart = new
        {
            tenantId = "default",
            customer = new { id = "c9", name = "Binh", tier = "standard", loyaltyYears = 0 },
            items = new[] { new { sku = "SKU2", name = "Ao", category = "fashion", unitPrice = 400_000m, quantity = 1, stock = 5 } },
            couponCode = "", region = "VN-HCM", country = "VN"
        };
        JsonElement body = await SimulateAsync(cart,
            """{"mode":"percent","value":10,"minSubtotal":500000,"requiredTier":""}""");
        JsonElement result = body.GetProperty("result");
        JsonElement custom = result.GetProperty("breakdown").EnumerateArray()
            .First(l => l.GetProperty("code").GetString()!.StartsWith("custom-discount"));
        Assert.False(custom.GetProperty("applied").GetBoolean());
        string note = custom.GetProperty("note").GetString()!;
        Assert.Contains("400.000đ", note);
        Assert.Contains("nhỏ hơn ngưỡng 500.000đ", note);
        Assert.Contains(body.GetProperty("explanations").EnumerateArray()
            .Select(e => e.GetString()), e => e!.Contains("nhỏ hơn ngưỡng"));
        // Tax still explained on the undiscounted merchandise.
        Assert.Contains("8%", Line(result, "tax").GetProperty("note").GetString());
        AssertBreakdownReconciles(result);
    }

    [Fact]
    public async Task Quote_HighValueOrder_ManualReviewExplainedWithThreshold()
    {
        // fashion-shop manual-review threshold is 500.000đ (shop setting).
        var order = new
        {
            tenantId = "fashion-shop",
            customer = new { id = "c7", name = "Chi", tier = "standard", loyaltyYears = 0 },
            items = new[] { new { sku = "DRS1", name = "Vay", category = "fashion", unitPrice = 600_000m, quantity = 1, stock = 5 } },
            couponCode = "", region = "VN-HCM", country = "VN"
        };
        JsonElement body = await QuoteAsync(order);
        Assert.Equal("review", body.GetProperty("decision").GetString());
        string decision = body.GetProperty("decisionExplanation").GetString()!;
        Assert.Contains("Cần duyệt tay", decision);
        Assert.Contains("ngưỡng duyệt tay 500.000đ", decision);
        Assert.Contains("không phải từ chối", decision);
        AssertBreakdownReconciles(body);
    }

    [Fact]
    public void Builder_VndAmountsAndThresholdReason_FormatVietnamese()
    {
        Assert.Equal("500.000đ", MoneyText.Format(500_000m, "VND"));
        Assert.Equal("8%", MoneyText.Percent(0.08m));
        PricingExplanation explanation = PricingExplanationBuilder.Build(new PricingExplanationInput
        {
            Currency = "VND",
            Subtotal = 400_000m,
            Components = PricingExplanationBuilder.Components(
                "standard", 0m, 0m, 0m, 0m, 0m, loyaltyYears: 0,
                isCampaignPeriod: false, isFirstOrder: false),
            MaxDiscountRate = 0.40m,
            RateDiscountAmount = 0m,
            ExtraDiscounts =
            [
                new ExtraDiscountLine("custom-1", "Giảm 10% đơn từ 500.000đ", 0m, false,
                    "Không áp dụng: tạm tính 400.000đ nhỏ hơn ngưỡng 500.000đ của bước này.")
            ],
            CouponCode = null,
            CouponStatus = "none",
            CouponAmount = 0m,
            CouponNote = "Không áp coupon: ô mã giảm giá để trống.",
            ShippingFee = 30_000m,
            ShippingNote = "Phí vận chuyển 30.000đ theo khu vực.",
            TaxRate = 0.08m,
            TaxAmount = 32_000m,
            TaxSourceNote = "theo quốc gia VN (bảng thuế của shop)",
            MerchandiseTotal = 400_000m,
            GrandTotal = 462_000m,
            Decision = "approve",
            RiskScore = 0,
            RiskThreshold = 60,
            HighValueThreshold = 500_000m
        });
        Assert.Contains("400.000đ nhỏ hơn ngưỡng 500.000đ",
            explanation.Lines.First(l => l.Code == "custom-1").Note);
        Assert.Contains("8% × 400.000đ = 32.000đ",
            explanation.Lines.First(l => l.Code == "tax").Note);
        Assert.Contains("tổng 462.000đ dưới ngưỡng duyệt tay 500.000đ",
            explanation.DecisionExplanation);
        decimal sum = explanation.Lines
            .Where(l => l.Applied && l.Kind is "subtotal" or "discount" or "coupon"
                or "shipping" or "tax" or "adjustment")
            .Sum(l => l.Amount);
        Assert.Equal(462_000m, sum);
    }

    [Fact]
    public void Builder_StackedDiscountsOverShopCap_CapLineReconciles()
    {
        // 15+5+5+5+3 = 33% raw, shop cap 30% of 600 = 180 taken.
        PricingExplanation explanation = PricingExplanationBuilder.Build(new PricingExplanationInput
        {
            Currency = "USD",
            Subtotal = 600m,
            Components = PricingExplanationBuilder.Components(
                "vip", 0.15m, 0.05m, 0.05m, 0.05m, 0.03m, loyaltyYears: 6,
                isCampaignPeriod: true, isFirstOrder: true),
            MaxDiscountRate = 0.30m,
            RateDiscountAmount = 180m,
            CouponCode = null,
            CouponStatus = "none",
            CouponAmount = 0m,
            CouponNote = "Không áp coupon: ô mã giảm giá để trống.",
            ShippingFee = 0m,
            ShippingNote = "Miễn phí vận chuyển.",
            TaxRate = 0.08m,
            TaxAmount = 33.60m,
            TaxSourceNote = "theo quốc gia VN (bảng thuế của shop)",
            MerchandiseTotal = 420m,
            GrandTotal = 453.60m,
            Decision = "approve",
            RiskScore = 0,
            RiskThreshold = 60,
            HighValueThreshold = 1000m
        });
        decimal discountSum = explanation.Lines
            .Where(l => l.Applied && l.Kind == "discount").Sum(l => l.Amount);
        Assert.Equal(-180m, discountSum);
        Assert.Contains(explanation.Lines, l => l.Code == "discount-cap" && l.Amount == 18m);
    }
}
