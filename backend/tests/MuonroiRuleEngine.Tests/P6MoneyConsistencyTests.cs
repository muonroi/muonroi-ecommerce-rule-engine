using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Muonroi.Pdf.Abstractions;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P6-A (blind round 8, money consistency):
///  1. Invoice 1.100.000đ with 2% + 10% stacked discounts prints two
///     lines with their own name/rate/amount (22.000đ + 110.000đ), never
///     a repeated blended "Giảm giá (2%) −132.000đ" — same lines in the
///     Studio PDF preview, the master-detail invoice and Excel/Word
///     (same report model).
///  2. Wizard preview 600.000đ → payable 583.200đ (tax 8% 43.200đ) and a
///     real order in Dữ liệu shows the same components and total.
///  3. DecisionTrace workflow impact lines sum exactly to the grand
///     total (tax/shipping included, final node does not double-count),
///     loyalty years are a visible input, and the risk node names the
///     500.000đ high-value gate behind "Cần duyệt tay: Có".
/// </summary>
public sealed class P6InvoiceMoneyUnitTests
{
    private static PricingRequest Request() => new()
    {
        TenantId = "default",
        Customer = new CustomerInput { Id = "c1", Name = "Nguyễn Văn An", Tier = "standard", LoyaltyYears = 2 },
        Items =
        [
            new CartItemInput
            {
                Sku = "AO-1", Name = "Áo khoác dạ", Category = "fashion",
                UnitPrice = 1_100_000m, Quantity = 1, Stock = 5
            }
        ],
        Region = "VN-HCM", Country = "VN"
    };

    /// <summary>1.100.000đ − 2% thân thiết (22.000đ) − 10% khuyến mãi tự
    /// động (110.000đ) = 968.000đ + thuế 8% 77.440đ = 1.045.440đ.</summary>
    private static PricingResponse Response() => new()
    {
        ExecutionId = Guid.NewGuid(),
        Currency = "VND",
        Decision = "review",
        Subtotal = 1_100_000m,
        TotalDiscountRate = 0.02m,
        DiscountAmount = 132_000m,
        TotalDiscountAmount = 132_000m,
        AutoPromotionDiscountAmount = 110_000m,
        MerchandiseTotal = 968_000m,
        ShippingFee = 0m,
        TaxRate = 0.08m,
        TaxAmount = 77_440m,
        GrandTotal = 1_045_440m,
        EvaluatedAt = DateTimeOffset.UtcNow,
        Breakdown =
        [
            new("subtotal", "subtotal", "Tạm tính", 1_100_000m, true, ""),
            new("loyalty-discount", "discount", "Giảm thân thiết (2% × tạm tính)",
                -22_000m, true, "Khách gắn bó 2 năm nên được giảm thân thiết."),
            new("auto-promo-1", "discount",
                "Khuyến mãi tự động “Giảm 10% đơn từ 500.000đ” (không cần mã, giảm 10%)",
                -110_000m, true, "Khuyến mãi tự động: giảm 10% × tạm tính."),
            new("total-discount", "summary", "Tổng giảm giá", -132_000m, true, ""),
            new("merchandise", "summary", "Tiền hàng sau giảm", 968_000m, true, ""),
            new("shipping", "shipping", "Vận chuyển (miễn phí)", 0m, true, ""),
            new("tax", "tax", "Thuế (8%)", 77_440m, true, ""),
            new("grand-total", "total", "Tổng cộng", 1_045_440m, true, "")
        ]
    };

    private static ShopSettings Shop() =>
        new("default", "Muonroi Demo Shop", "#0f766e", "VND", 500_000m, 0.3m, 70);

    [Fact]
    public void InvoiceLines_TwoStackedDiscounts_OwnRateAndAmount_SumExact()
    {
        var lines = InvoiceMoneyLines.DiscountLines(Response());

        Assert.Equal(2, lines.Count);
        Assert.Contains("2%", lines[0].Label);
        Assert.Equal(-22_000m, lines[0].Amount);
        Assert.Contains("10%", lines[1].Label);
        Assert.Equal(-110_000m, lines[1].Amount);
        Assert.Equal(132_000m, InvoiceMoneyLines.TotalDiscount(Response()));
        // Subtotal + discount lines + shipping + tax == grand total.
        PricingResponse res = Response();
        Assert.Equal(res.GrandTotal,
            res.Subtotal + lines.Sum(l => l.Amount) + res.ShippingFee + res.TaxAmount);
    }

    [Fact]
    public void StudioInvoiceHtml_NoRepeatedBlendedDiscountLine()
    {
        string html = StudioPdfRenderer.BuildHtml(
            StudioDefaults.DefaultPdfTemplate("invoice"), Request(), Response(), Shop());

        Assert.DoesNotContain("Giảm giá (2%)", html);
        Assert.Equal(1, Count(html, "22.000đ"));
        Assert.Equal(1, Count(html, "110.000đ"));
        // Itemised lines + one summary line in totals, never a repeat.
        Assert.Equal(1, Count(html, "Tổng giảm giá"));
        Assert.Contains("132.000đ", html);
        Assert.Contains("1.045.440đ", html);
    }

    [Fact]
    public void MasterDetailInvoice_SameDiscountLines_ForPdfExcelWord()
    {
        PdfReportDocument report =
            OrderDocumentService.BuildInvoiceReport(Request(), Response(), Shop());

        var discountFields = report.MasterFields
            .Where(f => f.Value.StartsWith("-")).ToList();
        Assert.Equal(2, discountFields.Count);
        Assert.Contains(discountFields, f => f.Label.Contains("2%") && f.Value == "-22.000đ");
        Assert.Contains(discountFields, f => f.Label.Contains("10%") && f.Value == "-110.000đ");
        Assert.Contains(report.MasterFields,
            f => f.Label == "TỔNG THANH TOÁN" && f.Value == "1.045.440đ");
        // Excel/Word export renders this same report HTML.
        string html = report.ToHtml();
        Assert.Equal(1, Count(html, "22.000"));
        Assert.Equal(1, Count(html, "110.000"));
    }

    private static int Count(string text, string needle) =>
        text.Split(needle).Length - 1;
}

public sealed class P6MoneyApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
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

    private async Task<JsonElement> SendAsync(
        string token, HttpMethod method, string url, object? body = null,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(expected, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task WizardPreview600k_EqualsRealOrder600k_IncludingTax()
    {
        (string token, string tenantId) = await GuestAsync();
        string name = "KM P6 " + Guid.NewGuid().ToString("N")[..8];
        object wizard = new
        {
            tenantId, name, mode = "percent", value = 10, minSubtotal = 500_000
        };

        // Xem trước wizard: 600.000 − 60.000 + thuế 8% 43.200 = 583.200.
        JsonElement preview = await SendAsync(token, HttpMethod.Post,
            "/api/studio/promotion-wizard/preview", wizard);
        JsonElement sample = preview.GetProperty("samples").EnumerateArray()
            .Single(s => s.GetProperty("subtotal").GetDecimal() == 600_000m);
        Assert.Equal(583_200m, sample.GetProperty("grandTotal").GetDecimal());
        Assert.Equal(43_200m, sample.GetProperty("taxAmount").GetDecimal());
        Assert.Equal(540_000m, sample.GetProperty("merchandiseTotal").GetDecimal());

        await SendAsync(token, HttpMethod.Post,
            "/api/studio/promotion-wizard/save",
            new { tenantId, name, mode = "percent", value = 10, minSubtotal = 500_000, status = "published" },
            HttpStatusCode.Created);

        // Đơn thật cùng 600.000: đủ thành phần, tổng khớp xem trước.
        JsonElement created = await SendAsync(token, HttpMethod.Post,
            $"/api/dynamic/orders?tenantId={tenantId}", new
            {
                code = "DH-P6-1", customerName = "Nguyễn Văn A",
                total = 600_000m, quantity = 1, status = "new"
            }, HttpStatusCode.Created);
        JsonElement data = created.GetProperty("record").GetProperty("data");
        Assert.Equal(600_000m, data.GetProperty("originalTotal").GetDecimal());
        Assert.Equal(60_000m, data.GetProperty("promotionDiscount").GetDecimal());
        Assert.Equal(540_000m, data.GetProperty("merchandiseTotal").GetDecimal());
        Assert.Equal(0m, data.GetProperty("shippingFee").GetDecimal());
        Assert.Equal(43_200m, data.GetProperty("taxAmount").GetDecimal());
        Assert.Equal(sample.GetProperty("grandTotal").GetDecimal(),
            data.GetProperty("total").GetDecimal());
        string note = data.GetProperty("promotionNote").GetString()!;
        Assert.Contains("tổng phải trả 583.200đ", note);
        Assert.Contains("thuế 8%", note);
        // Giả định khu vực/quốc gia hiện rõ, không ẩn.
        Assert.Contains("TP.HCM", note);
        Assert.Equal("VN-HCM", data.GetProperty("region").GetString());
    }

    [Fact]
    public async Task Simulate_ImpactLinesSumToGrandTotal_RiskNamesHighValueGate()
    {
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        JsonElement graph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "pricing")
            .GetProperty("graph").Clone();
        // VIP gắn bó 6 năm, 600.000đ: giảm 15%+5%+5% = 150.000,
        // tiền hàng 450.000, thuế 8% 36.000, tổng 486.000, duyệt tay
        // vì tạm tính đạt ngưỡng 500.000 (điểm rủi ro thấp).
        var payload = new
        {
            graph,
            request = new
            {
                tenantId = "default",
                customer = new
                {
                    id = "c-p6", name = "Khách VIP", tier = "vip", loyaltyYears = 6
                },
                items = new[]
                {
                    new
                    {
                        sku = "AO-KHOAC-DA", name = "Áo khoác dạ nữ", category = "fashion",
                        unitPrice = 600_000m, quantity = 1, stock = 5
                    }
                },
                couponCode = (string?)null, region = "VN-HCM", country = "VN"
            }
        };
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/studio/workflows/simulate", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement sim = await res.Content.ReadFromJsonAsync<JsonElement>();
        JsonElement result = sim.GetProperty("result");
        Assert.Equal(486_000m, result.GetProperty("grandTotal").GetDecimal());
        Assert.Equal("review", result.GetProperty("decision").GetString());

        var effects = sim.GetProperty("nodeEffects").EnumerateArray().ToList();
        decimal impactSum = effects.Sum(e =>
            e.TryGetProperty("amountDelta", out JsonElement d) &&
            d.ValueKind == JsonValueKind.Number ? d.GetDecimal() : 0m);
        Assert.Equal(result.GetProperty("grandTotal").GetDecimal(), impactSum);

        JsonElement Effect(string type) => effects.First(e =>
            e.GetProperty("type").GetString() == type);
        // Giỏ hàng hiện giả định đầu vào, gồm số năm gắn bó.
        Assert.Contains("gắn bó 6 năm", Effect("cart").GetProperty("effectText").GetString());
        Assert.Equal(600_000m, Effect("cart").GetProperty("amountDelta").GetDecimal());
        // Thuế có dòng impact riêng; Tổng kết không cộng trùng tổng.
        Assert.Equal(36_000m, Effect("tax").GetProperty("amountDelta").GetDecimal());
        Assert.Equal(0m, Effect("shipping").GetProperty("amountDelta").GetDecimal());
        Assert.NotEqual(486_000m, Effect("final").GetProperty("amountDelta").GetDecimal());
        Assert.Contains("không cộng", Effect("final").GetProperty("effectText").GetString());
        // Rủi ro: nêu cả hai cổng, ngưỡng 500.000 là lý do duyệt tay.
        string risk = Effect("risk").GetProperty("effectText").GetString()!;
        Assert.Contains("500.000đ", risk);
        Assert.Contains("cần duyệt tay", risk);
        Assert.DoesNotContain("an toàn", risk);
    }
}
