using System.Net;
using System.Text;
using Muonroi.Pdf;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Export;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Pdf;

/// <summary>
/// Order documents built on the Muonroi.Pdf core APIs:
///  - master-detail invoice via <see cref="PdfReportBuilder{T}"/>: master
///    header fields, detail lines grouped two levels deep (nhóm hàng →
///    phân khúc giá) with a subtotal per level and a grand total computed
///    by the core model; group headers repeat on continuation pages;
///  - the same report model exported to Excel (.xlsx) / Word (.docx) via
///    <see cref="IDocumentExporter"/> (report HTML → OpenXML; the Excel
///    grand-total SUM covers detail rows only, never the nested subtotals);
///  - a fillable order-confirmation form: real AcroForm fields
///    (<see cref="PdfFormField"/>) — text, check box, drop-down — anchored
///    to <c>data-mr-field</c> placeholders in the HTML template
///    (<see cref="PdfFormField.AnchoredTo"/>), so no absolute coordinates
///    have to be kept in sync with the layout by hand.
///
/// NOTE (chờ feed): nested grouping / placeholder anchoring ship in the
/// Muonroi.Pdf package built from muonroi-bb-core branch
/// core/pdf-nested-anchor. Until that build is published to the local NuGet
/// feed (scripts/build-local-feed.sh --ref &lt;core commit&gt;) this file does
/// not compile against the older 3.1.0-dev package. Keep the
/// PackageReference — do not replace it with a ProjectReference.
/// </summary>
public sealed class OrderDocumentService(IMPdfService pdf, IDocumentExporter exporter)
{
    public static string InvoiceNo(PricingResponse res) =>
        $"INV-{res.ExecutionId.ToString("N")[..8].ToUpperInvariant()}";

    /// <summary>Second grouping level of the invoice: unit-price band.</summary>
    public static string PriceBand(decimal unitPrice) => unitPrice switch
    {
        < 200_000m => "Dưới 200.000đ",
        < 500_000m => "200.000đ – dưới 500.000đ",
        _ => "Từ 500.000đ trở lên"
    };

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
            // Two grouping levels: nhóm hàng → phân khúc giá. Group keys are
            // friendly Vietnamese labels so subtotal rows read e.g.
            // "Tổng phụ — Thời trang / Từ 500.000đ trở lên".
            .GroupBy(i => PricingLabels.Category(i.Category),
                key => $"Nhóm hàng: {key}")
            .GroupBy(i => PriceBand(i.UnitPrice),
                key => $"Phân khúc giá: {key}")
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

    // ── Fillable AcroForm (placeholder-anchored) ───────────────────────────
    // Fields anchor to data-mr-field placeholders in the HTML below; the
    // engine computes each widget's page/rectangle from the laid-out
    // placeholder, so editing the template (adding a row, longer shop name,
    // wrapping intro) never misaligns the form — no absolute pt constants
    // to keep in sync by hand.

    public static readonly string[] PaymentOptions =
        ["Tiền mặt", "Chuyển khoản", "Thẻ ngân hàng", "Thanh toán khi nhận hàng (COD)"];

    private static string PaymentDefault(string? method) => method?.Trim().ToLowerInvariant() switch
    {
        "cash" => "Tiền mặt",
        "card" => "Thẻ ngân hàng",
        "cod" => "Thanh toán khi nhận hàng (COD)",
        _ => "Chuyển khoản"
    };

    /// <summary>
    /// The AcroForm fields of the order-confirmation form (text/checkbox/
    /// dropdown), each anchored to its template placeholder. Page/coordinate
    /// factory arguments are 0 — the placeholder decides placement, and
    /// matchPlaceholderSize takes the widget size from the placeholder span.
    /// </summary>
    public static IReadOnlyList<PdfFormField> BuildFormFields(PricingRequest req) =>
    [
        PdfFormField.Text("customer_name", 0, 0, 0,
            defaultValue: req.Customer.Name, required: true,
            tooltip: "Họ và tên người nhận hàng")
            .AnchoredTo("customer_name", matchPlaceholderSize: true),
        PdfFormField.Text("phone", 0, 0, 0,
            required: true, tooltip: "Số điện thoại liên hệ khi giao hàng")
            .AnchoredTo("phone", matchPlaceholderSize: true),
        PdfFormField.Text("email", 0, 0, 0,
            tooltip: "Email nhận hoá đơn điện tử")
            .AnchoredTo("email", matchPlaceholderSize: true),
        PdfFormField.Text("address", 0, 0, 0,
            required: true, tooltip: "Địa chỉ giao hàng đầy đủ")
            .AnchoredTo("address", matchPlaceholderSize: true),
        PdfFormField.DropDown("payment_method", PaymentOptions, 0, 0, 0,
            defaultValue: PaymentDefault(req.PaymentMethod),
            required: true, tooltip: "Chọn hình thức thanh toán")
            .AnchoredTo("payment_method", matchPlaceholderSize: true),
        PdfFormField.CheckBox("want_vat_invoice", 0, 0, 0,
            tooltip: "Tick nếu bạn cần xuất hoá đơn VAT")
            .AnchoredTo("want_vat_invoice", matchPlaceholderSize: true),
        PdfFormField.CheckBox("agree_terms", 0, 0, 0,
            required: true, tooltip: "Tick để xác nhận đồng ý điều khoản mua hàng")
            .AnchoredTo("agree_terms", matchPlaceholderSize: true),
        PdfFormField.Text("note", 0, 0, 0,
            multiline: true, tooltip: "Ghi chú thêm cho shop (không bắt buộc)")
            .AnchoredTo("note", matchPlaceholderSize: true),
    ];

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
        // Placeholder spans carry the field geometry (width/height in pt);
        // labels are plain flow content. The anchored widgets land exactly
        // on the spans wherever the layout puts them.
        var sb = new StringBuilder();
        sb.Append($$"""
        <!DOCTYPE html><html><head><meta charset="utf-8"/><style>
          body { font-family: Arial, sans-serif; font-size: 11pt; color: #222; margin: 0; }
          .title { font-size: 16pt; font-weight: bold; color: {{shop.BrandColor}}; margin: 0 0 4pt 0; }
          .sub { margin: 0 0 4pt 0; color: #555; }
          .intro { margin: 0 0 14pt 0; }
          table { width: 100%; border-collapse: separate; border-spacing: 0; table-layout: fixed; }
          td { padding: 5pt 0; vertical-align: top; }
          .foot { margin-top: 18pt; color: #555; font-size: 10pt; }
        </style></head><body>
        <p class="title">PHIẾU XÁC NHẬN ĐƠN HÀNG</p>
        <p class="sub">{{Esc(shop.ShopName)}} — Đơn {{Esc(InvoiceNo(res))}} — Tổng thanh toán: <b>{{Esc(VndMoney.Format(res.GrandTotal, res.Currency))}}</b></p>
        <p class="intro">Vui lòng điền thông tin bên dưới (bấm vào ô trống để gõ), rồi lưu/gửi lại cho shop.</p>
        <table><tbody>
        """);
        foreach ((string label, string field) in new[]
                 {
                     ("Họ và tên người nhận *", "customer_name"),
                     ("Số điện thoại *", "phone"),
                     ("Email nhận hoá đơn", "email"),
                     ("Địa chỉ giao hàng *", "address"),
                     ("Hình thức thanh toán *", "payment_method")
                 })
        {
            sb.Append($"<tr><td style=\"width:34%;\">{Esc(label)}</td>" +
                      $"<td><span data-mr-field=\"{field}\" style=\"display:inline-block;width:320pt;height:20pt\"></span></td></tr>");
        }
        sb.Append("<tr><td colspan=\"2\"><span data-mr-field=\"want_vat_invoice\" style=\"display:inline-block;width:14pt;height:14pt\"></span> Tôi cần xuất hoá đơn VAT</td></tr>");
        sb.Append("<tr><td colspan=\"2\"><span data-mr-field=\"agree_terms\" style=\"display:inline-block;width:14pt;height:14pt\"></span> Tôi đồng ý với điều khoản mua hàng *</td></tr>");
        sb.Append("<tr><td>Ghi chú cho shop</td>" +
                  "<td><span data-mr-field=\"note\" style=\"display:inline-block;width:320pt;height:50pt\"></span></td></tr>");
        sb.Append("</tbody></table>");
        sb.Append("""
        <p class="foot">Ô có dấu * là bắt buộc. File PDF này điền trực tiếp được bằng
        Adobe Acrobat, trình duyệt hoặc ứng dụng đọc PDF trên điện thoại — không cần in ra giấy.</p>
        </body></html>
        """);
        return sb.ToString();
    }
}
