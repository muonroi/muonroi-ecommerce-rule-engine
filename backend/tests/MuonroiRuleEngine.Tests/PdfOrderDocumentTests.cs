#pragma warning disable MBB002 // tests use JsonSerializer/ZipArchive directly for payload shaping
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Muonroi.Pdf.Abstractions;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Master-detail invoice with two-level grouping (PdfReportBuilder),
/// placeholder-anchored fillable AcroForm (PdfFormField.AnchoredTo) and
/// Excel/Word export (IDocumentExporter) from the same order. Requires the
/// Muonroi.Pdf build from muonroi-bb-core branch core/pdf-nested-anchor
/// (local feed) — see the CHỜ FEED note in OrderDocumentService.
/// </summary>
public sealed class PdfOrderDocumentUnitTests
{
    private static PricingRequest Request() => new()
    {
        TenantId = "default",
        Customer = new CustomerInput { Id = "c1", Name = "Nguyễn Văn An", Tier = "vip" },
        Items =
        [
            new CartItemInput { Sku = "AO-1", Name = "Áo khoác dạ", Category = "fashion", UnitPrice = 600_000m, Quantity = 1 },
            new CartItemInput { Sku = "TUI-1", Name = "Túi xách da", Category = "fashion", UnitPrice = 250_000m, Quantity = 2 },
            new CartItemInput { Sku = "TN-1", Name = "Tai nghe Bluetooth", Category = "electronics", UnitPrice = 450_000m, Quantity = 1 },
            new CartItemInput { Sku = "SON-1", Name = "Son môi đỏ", Category = "beauty", UnitPrice = 180_000m, Quantity = 2 },
        ],
        CouponCode = "WELCOME10",
        Region = "VN-HCM",
        PaymentMethod = "card"
    };

    private static PricingResponse Response() => new()
    {
        ExecutionId = Guid.NewGuid(),
        Currency = "VND",
        Subtotal = 1_910_000m,
        TotalDiscountAmount = 191_000m,
        ShippingFee = 30_000m,
        TaxAmount = 0m,
        GrandTotal = 1_749_000m,
        EvaluatedAt = DateTimeOffset.UtcNow
    };

    private static ShopSettings Shop() =>
        new("default", "Muonroi Demo Shop", "#0f766e", "VND", 500_000m, 0.3m, 70);

    [Fact]
    public void InvoiceReport_GroupsTwoLevels_WithSubtotalsAndGrandTotal()
    {
        PdfReportDocument report =
            OrderDocumentService.BuildInvoiceReport(Request(), Response(), Shop());

        // Level 1: nhóm hàng; level 2: phân khúc giá.
        Assert.Equal(2, report.GroupDepth);
        Assert.Equal(3, report.Groups.Count);
        Assert.Equal(new[] { "Thời trang", "Điện tử", "Làm đẹp" },
            report.Groups.Select(g => g.Key!).ToArray());
        // Thành tiền is column 4, Số lượng column 3.
        Assert.Equal(1_100_000m, report.Groups[0].Subtotals[4]);
        Assert.Equal(3m, report.Groups[0].Subtotals[3]);
        Assert.Equal(450_000m, report.Groups[1].Subtotals[4]);
        Assert.Equal(360_000m, report.Groups[2].Subtotals[4]);
        Assert.Equal(1_910_000m, report.GrandTotals[4]);
        Assert.Equal(6m, report.GrandTotals[3]);
        Assert.Contains(report.MasterFields, f => f.Label == "TỔNG THANH TOÁN");

        // Thời trang splits into two price bands: áo 600k (≥500k) and
        // túi 250k×2 (200k–500k); band subtotals sum to the category subtotal.
        PdfReportGroup fashion = report.Groups[0];
        Assert.True(fashion.IsIntermediate);
        Assert.Equal(new[] { "Từ 500.000đ trở lên", "200.000đ – dưới 500.000đ" },
            fashion.Children.Select(g => g.Key!).ToArray());
        Assert.Equal(600_000m, fashion.Children[0].Subtotals[4]);
        Assert.Equal(500_000m, fashion.Children[1].Subtotals[4]);
        Assert.Equal(fashion.Subtotals[4],
            fashion.Children.Sum(c => c.Subtotals[4] ?? 0m));
        Assert.All(fashion.Children, c => Assert.Equal(1, c.Level));

        string html = report.ToHtml();
        Assert.Contains("Nhóm hàng: Thời trang", html);
        Assert.Contains("Phân khúc giá: Từ 500.000đ trở lên", html);
        Assert.Contains("Tổng phụ — Thời trang / Từ 500.000đ trở lên", html);
        Assert.Contains("Tổng phụ — Thời trang<", html);
        Assert.Contains("Tổng tiền hàng", html);
        Assert.Contains("1.910.000", html); // vi-VN grouping
    }

    [Fact]
    public void FormFields_HaveTextCheckboxAndDropdown_WithDefaults()
    {
        IReadOnlyList<PdfFormField> fields = OrderDocumentService.BuildFormFields(Request());

        Assert.Contains(fields, f => f.Name == "customer_name"
            && f.Type == PdfFormFieldType.Text && f.Required
            && f.DefaultValue == "Nguyễn Văn An");
        Assert.Contains(fields, f => f.Name == "note" && f.Multiline);
        Assert.Equal(2, fields.Count(f => f.Type == PdfFormFieldType.CheckBox));
        PdfFormField dropdown = Assert.Single(fields, f => f.Type == PdfFormFieldType.DropDown);
        Assert.Equal("payment_method", dropdown.Name);
        Assert.Equal("Thẻ ngân hàng", dropdown.DefaultValue); // card → thẻ
        Assert.Contains("Chuyển khoản", dropdown.Options);
        // Every field is placeholder-anchored (no absolute coordinates):
        // the template decides placement, size comes from the placeholder.
        Assert.All(fields, f =>
        {
            Assert.NotNull(f.Anchor);
            Assert.Equal(f.Name, f.Anchor!.Key);
            Assert.True(f.Anchor.MatchPlaceholderSize);
        });
    }
}

public sealed class PdfOrderDocumentApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static object Order() => new
    {
        tenantId = "default",
        customer = new { id = "c1", name = "Nguyễn Văn An", tier = "vip", loyaltyYears = 6 },
        items = new[]
        {
            new { sku = "AO-1", name = "Áo khoác dạ", category = "fashion", unitPrice = 600_000m, quantity = 1, stock = 5 },
            new { sku = "TN-1", name = "Tai nghe Bluetooth", category = "electronics", unitPrice = 450_000m, quantity = 1, stock = 9 },
            new { sku = "SON-1", name = "Son môi đỏ", category = "beauty", unitPrice = 180_000m, quantity = 2, stock = 9 }
        },
        couponCode = "WELCOME10", region = "VN-HCM", country = "VN", paymentMethod = "card"
    };

    private async Task<byte[]> PostBytesAsync(string path)
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync(path, Order());
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsByteArrayAsync();
    }

    private static string UnzipText(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        var sb = new StringBuilder();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            sb.Append(reader.ReadToEnd());
        }
        return sb.ToString();
    }

    [Fact]
    public async Task InvoicePdf_IsRealPdf()
    {
        byte[] bytes = await PostBytesAsync("/api/studio/pdf-documents/invoice");
        Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.True(bytes.Length > 2_000);
    }

    [Fact]
    public async Task FormPdf_HasAcroFormFields()
    {
        byte[] bytes = await PostBytesAsync("/api/studio/pdf-documents/form");
        Assert.Equal("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        string raw = Encoding.Latin1.GetString(bytes);
        Assert.Contains("/AcroForm", raw);
        Assert.Contains("customer_name", raw);
        Assert.Contains("payment_method", raw);
        Assert.Contains("agree_terms", raw);
        // All 8 anchored fields resolved to real widgets.
        Assert.Equal(8, System.Text.RegularExpressions.Regex
            .Matches(raw, "/Subtype /Widget").Count);
    }

    [Fact]
    public async Task InvoiceExcel_IsXlsxWithInvoiceContent()
    {
        HttpResponseMessage res =
            await _client.PostAsJsonAsync("/api/studio/pdf-documents/invoice/excel", Order());
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("spreadsheetml", res.Content.Headers.ContentType!.MediaType);
        byte[] bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal("PK", Encoding.ASCII.GetString(bytes, 0, 2));
        string xml = UnzipText(bytes);
        Assert.Contains("Áo khoác dạ", xml);
        Assert.Contains("Tổng tiền hàng", xml);
    }

    [Fact]
    public async Task InvoiceWord_IsDocxWithInvoiceContent()
    {
        HttpResponseMessage res =
            await _client.PostAsJsonAsync("/api/studio/pdf-documents/invoice/word", Order());
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("wordprocessingml", res.Content.Headers.ContentType!.MediaType);
        byte[] bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal("PK", Encoding.ASCII.GetString(bytes, 0, 2));
        string xml = UnzipText(bytes);
        Assert.Contains("Tai nghe Bluetooth", xml);
        Assert.Contains("Nhóm hàng: Điện tử", xml);
    }

    [Fact]
    public async Task EmptyOrder_ReturnsVietnameseError()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/studio/pdf-documents/invoice",
            new { tenantId = "default", customer = new { id = "c1", name = "An" }, items = Array.Empty<object>() });
        // Model validation (MinLength) or our guard — either way not a file.
        Assert.NotEqual(HttpStatusCode.OK, res.StatusCode);
    }
}
