using System.Net;
using System.Text;
using Muonroi.Pdf;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Export;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Pdf;

/// <summary>
/// Order documents built on the new Muonroi.Pdf core APIs (core-demo-b):
///  - master-detail invoice via <see cref="PdfReportBuilder{T}"/>: master
///    header fields, detail lines grouped by category with per-group
///    subtotals and a grand total computed by the core model;
///  - the same report model exported to Excel (.xlsx) / Word (.docx) via
///    <see cref="IDocumentExporter"/> (report HTML → OpenXML, tfoot totals
///    become live SUM formulas in Excel);
///  - a fillable order-confirmation form: real AcroForm fields
///    (<see cref="PdfFormField"/>) — text, check box, drop-down — attached
///    through <see cref="PdfRenderOptions.FormFields"/>.
///
/// NOTE (chờ feed): PdfReportBuilder / PdfFormField / IDocumentExporter ship
/// in the Muonroi.Pdf package built from muonroi-bb-core HEAD 56d2657e.
/// Until branch A publishes that build to the local NuGet feed and the
/// Muonroi.Pdf PackageReference version is bumped, this file does not
/// compile against the public 3.0.0 package. Keep the PackageReference —
/// do not replace it with a ProjectReference.
/// </summary>
public sealed class OrderDocumentService(IMPdfService pdf, IDocumentExporter exporter)
{
    public static string InvoiceNo(PricingResponse res) =>
        $"INV-{res.ExecutionId.ToString("N")[..8].ToUpperInvariant()}";

    /// <summary>Master-detail invoice model: grouped lines + subtotals + grand total.</summary>
    public static PdfReportDocument BuildInvoiceReport(
        PricingRequest req, PricingResponse res, ShopSettings shop)
    {
        var builder = new PdfReportBuilder<CartItemInput>("HÓA ĐƠN BÁN HÀNG")
            .Subtitle(shop.ShopName)
            .Culture("vi-VN")
            .MasterField("Số hoá đơn", InvoiceNo(res))
            .MasterField("Ngày lập",
                res.EvaluatedAt.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm"))
            .MasterField("Khách hàng", string.IsNullOrWhiteSpace(req.Customer.Name)
                ? req.Customer.Id : req.Customer.Name)
            .MasterField("Hạng khách", PricingLabels.Tier(req.Customer.Tier))
            .MasterField("Khu vực giao hàng", req.Region);
        if (!string.IsNullOrWhiteSpace(req.CouponCode))
            builder.MasterField("Mã giảm giá", req.CouponCode);
        builder.MasterField("Tạm tính tiền hàng", VndMoney.Format(res.Subtotal, res.Currency));
        // P6-A: each stacked discount is its own master field with its own
        // name/rate/amount — the same InvoiceMoneyLines the PDF preview
        // prints, so invoice PDF, Excel and Word (same report model) agree
        // line for line and sum exactly to the total discount.
        var discountLines = InvoiceMoneyLines.DiscountLines(res);
        if (discountLines.Count == 0)
            builder.MasterField("Giảm giá", "-" + VndMoney.Format(0m, res.Currency));
        foreach (InvoiceMoneyLines.Line line in discountLines)
            builder.MasterField(line.Label,
                (line.Amount < 0 ? "-" : "+") +
                VndMoney.Format(Math.Abs(line.Amount), res.Currency));
        builder
            .MasterField("Phí vận chuyển", VndMoney.Format(res.ShippingFee, res.Currency))
            .MasterField($"Thuế ({VndMoney.Percent(res.TaxRate)})", VndMoney.Format(res.TaxAmount, res.Currency))
            .MasterField("TỔNG THANH TOÁN", VndMoney.Format(res.GrandTotal, res.Currency))
            .Column("Sản phẩm", i => i.Name, widthPercent: 32)
            .Column("Mã SKU", i => i.Sku, widthPercent: 15)
            .Column("Đơn giá (đ)", i => i.UnitPrice, PdfReportAlign.Right,
                format: "#,##0", widthPercent: 18)
            .Column("Số lượng", i => i.Quantity, PdfReportAlign.Center,
                PdfAggregateFunction.Sum, "#,##0", widthPercent: 12)
            .Column("Thành tiền (đ)", i => i.UnitPrice * i.Quantity, PdfReportAlign.Right,
                PdfAggregateFunction.Sum, "#,##0", widthPercent: 23)
            // Group key is the friendly Vietnamese category label so the
            // subtotal row reads "Tổng phụ — Thời trang".
            .GroupBy(i => PricingLabels.Category(i.Category),
                key => $"Nhóm hàng: {key}")
            .Rows(req.Items)
            .SubtotalLabel("Tổng phụ")
            .GrandTotalLabel("Tổng tiền hàng")
            .EmptyText("Đơn hàng chưa có mặt hàng nào.")
            .PageFooter(new PdfHeaderFooter(
                LeftHtml: WebUtility.HtmlEncode(shop.ShopName),
                RightHtml: "Trang counter(page)/counter(pages)",
                HeightMm: 12, ShowLine: true));
        return builder.Build();
    }

    public Task<(byte[] Bytes, PdfRenderResult Result)> InvoicePdfAsync(
        PricingRequest req, PricingResponse res, ShopSettings shop, CancellationToken ct) =>
        pdf.RenderReportToBytesAsync(BuildInvoiceReport(req, res, shop),
            new PdfRenderOptions
            {
                PageSize = PdfPageSize.A4,
                Orientation = PdfOrientation.Portrait,
                Margins = PdfMargins.Uniform(15),
                TemplateId = "invoice-master-detail"
            }, ct);

    /// <summary>Same invoice model → .xlsx / .docx (no second template to maintain).</summary>
    public Task<(byte[] Bytes, DocumentExportResult Metadata)> InvoiceExportAsync(
        PricingRequest req, PricingResponse res, ShopSettings shop,
        DocumentExportFormat format, CancellationToken ct) =>
        exporter.ExportToBytesAsync(
            BuildInvoiceReport(req, res, shop).ToHtml(), format,
            new DocumentExportOptions
            {
                Title = $"Hoá đơn {InvoiceNo(res)} — {shop.ShopName}",
                SheetName = "Hoá đơn",
                Language = "vi-VN"
            }, ct);

    // ── Fillable AcroForm ───────────────────────────────────────────────────
    // A4 = 595.28 × 841.89 pt; 15 mm margins = 42.52 pt. Field coordinates
    // are absolute points from the page top-left (PdfFormField contract), so
    // the HTML below uses fixed pt heights that mirror these constants:
    // title 26 + subtitle 18 + intro 18 + spacer 12, then 30 pt rows.
    private const float MarginPt = 42.52f;
    private const float LabelWidthPt = 158f;
    private const float FieldWidthPt = 352f;
    private const float FirstRowTopPt = MarginPt + 26 + 18 + 18 + 12;
    private const float RowHeightPt = 30f;

    private static float RowTop(int row) => FirstRowTopPt + row * RowHeightPt;

    public static readonly string[] PaymentOptions =
        ["Tiền mặt", "Chuyển khoản", "Thẻ ngân hàng", "Thanh toán khi nhận hàng (COD)"];

    private static string PaymentDefault(string? method) => method?.Trim().ToLowerInvariant() switch
    {
        "cash" => "Tiền mặt",
        "card" => "Thẻ ngân hàng",
        "cod" => "Thanh toán khi nhận hàng (COD)",
        _ => "Chuyển khoản"
    };

    /// <summary>The AcroForm fields of the order-confirmation form (text/checkbox/dropdown).</summary>
    public static IReadOnlyList<PdfFormField> BuildFormFields(PricingRequest req)
    {
        float x = MarginPt + LabelWidthPt;
        return
        [
            PdfFormField.Text("customer_name", 0, x, RowTop(0) + 4, FieldWidthPt, 20,
                defaultValue: req.Customer.Name, required: true,
                tooltip: "Họ và tên người nhận hàng"),
            PdfFormField.Text("phone", 0, x, RowTop(1) + 4, FieldWidthPt, 20,
                required: true, tooltip: "Số điện thoại liên hệ khi giao hàng"),
            PdfFormField.Text("email", 0, x, RowTop(2) + 4, FieldWidthPt, 20,
                tooltip: "Email nhận hoá đơn điện tử"),
            PdfFormField.Text("address", 0, x, RowTop(3) + 4, FieldWidthPt, 20,
                required: true, tooltip: "Địa chỉ giao hàng đầy đủ"),
            PdfFormField.DropDown("payment_method", PaymentOptions, 0, x, RowTop(4) + 4,
                FieldWidthPt, 20, defaultValue: PaymentDefault(req.PaymentMethod),
                required: true, tooltip: "Chọn hình thức thanh toán"),
            PdfFormField.CheckBox("want_vat_invoice", 0, MarginPt, RowTop(5) + 5, 14,
                tooltip: "Tick nếu bạn cần xuất hoá đơn VAT"),
            PdfFormField.CheckBox("agree_terms", 0, MarginPt, RowTop(6) + 5, 14,
                required: true, tooltip: "Tick để xác nhận đồng ý điều khoản mua hàng"),
            PdfFormField.Text("note", 0, x, RowTop(7) + 4, FieldWidthPt, 50,
                multiline: true, tooltip: "Ghi chú thêm cho shop (không bắt buộc)"),
        ];
    }

    public async Task<(byte[] Bytes, PdfRenderResult Result)> FillableFormPdfAsync(
        PricingRequest req, PricingResponse res, ShopSettings shop, CancellationToken ct)
    {
        string html = BuildFormHtml(req, res, shop);
        var options = new PdfRenderOptions
        {
            PageSize = PdfPageSize.A4,
            Orientation = PdfOrientation.Portrait,
            Margins = PdfMargins.Uniform(15),
            TemplateId = "order-confirmation-form",
            FormFields = BuildFormFields(req)
        };
        using var ms = new MemoryStream();
        PdfRenderResult result = await pdf.RenderAsync(html, ms, options, ct);
        return (ms.ToArray(), result);
    }

    private static string Esc(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

    private static string BuildFormHtml(PricingRequest req, PricingResponse res, ShopSettings shop)
    {
        // Fixed pt heights mirror FirstRowTopPt/RowHeightPt so the printed
        // labels line up with the AcroForm widgets overlaid on top.
        var sb = new StringBuilder();
        sb.Append($$"""
        <!DOCTYPE html><html><head><meta charset="utf-8"/><style>
          body { font-family: Arial, sans-serif; font-size: 11pt; color: #222; margin: 0; }
          .title { height: 26pt; line-height: 26pt; font-size: 16pt; font-weight: bold;
                   color: {{shop.BrandColor}}; margin: 0; padding: 0; }
          .sub { height: 18pt; line-height: 18pt; margin: 0; padding: 0; color: #555; }
          .intro { height: 18pt; line-height: 18pt; margin: 0; padding: 0; }
          .spacer { height: 12pt; margin: 0; padding: 0; }
          .row { height: 30pt; line-height: 30pt; margin: 0; padding: 0; }
          .row-note { height: 58pt; line-height: 30pt; margin: 0; padding: 0; }
          .foot { margin-top: 18pt; color: #555; font-size: 10pt; }
        </style></head><body>
        <p class="title">PHIẾU XÁC NHẬN ĐƠN HÀNG</p>
        <p class="sub">{{Esc(shop.ShopName)}} — Đơn {{Esc(InvoiceNo(res))}} — Tổng thanh toán: <b>{{Esc(VndMoney.Format(res.GrandTotal, res.Currency))}}</b></p>
        <p class="intro">Vui lòng điền thông tin bên dưới (bấm vào ô trống để gõ), rồi lưu/gửi lại cho shop.</p>
        <p class="spacer"></p>
        """);
        foreach (string label in new[]
                 {
                     "Họ và tên người nhận *", "Số điện thoại *", "Email nhận hoá đơn",
                     "Địa chỉ giao hàng *", "Hình thức thanh toán *"
                 })
            sb.Append($"<p class=\"row\">{Esc(label)}</p>");
        sb.Append("<p class=\"row\">&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;Tôi cần xuất hoá đơn VAT</p>");
        sb.Append("<p class=\"row\">&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;Tôi đồng ý với điều khoản mua hàng *</p>");
        sb.Append("<p class=\"row-note\">Ghi chú cho shop</p>");
        sb.Append("""
        <p class="foot">Ô có dấu * là bắt buộc. File PDF này điền trực tiếp được bằng
        Adobe Acrobat, trình duyệt hoặc ứng dụng đọc PDF trên điện thoại — không cần in ra giấy.</p>
        </body></html>
        """);
        return sb.ToString();
    }
}
