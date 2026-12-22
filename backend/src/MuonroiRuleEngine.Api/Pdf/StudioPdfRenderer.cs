using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Muonroi.Pdf.Abstractions;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Pdf;

/// <summary>
/// Renders PDF Studio templates (DevExpress-style bands + controls) with the
/// Muonroi PDF engine. The template is block/band based: the server builds
/// sanitized HTML from known control types only, every user text and every
/// substituted variable value is HTML-escaped, and style values are
/// whitelisted/clamped — arbitrary HTML/script never reaches the engine.
///
/// Honest limit: bands are an HTML/CSS flow-layout approximation of a report
/// designer (controls stack inside bands), not pixel-absolute positioning.
/// Page size/orientation/margins are real PdfRenderOptions.
/// </summary>
public sealed partial class StudioPdfRenderer(IMPdfService pdf,
    Muonroi.Logging.Abstractions.IMLog<StudioPdfRenderer>? log = null)
{
    public static readonly string[] KnownBlockTypes =
    [
        "brandHeader", "shopInfo", "customerInfo", "heading", "label", "field", "text",
        "itemsTable", "table", "discountLines", "totals", "conditionalBadge", "note",
        "terms", "qrPlaceholder", "qrCode", "barcode", "signature", "imagePlaceholder", "line", "divider",
        "spacer", "pageInfo"
    ];

    public static readonly string[] KnownConditions =
        ["always", "requiresReview", "vip", "couponApplied", "approved", "review", "rejected"];

    public static readonly string[] KnownBands =
        ["reportHeader", "pageHeader", "detail", "reportFooter", "pageFooter"];

    public Task<(byte[] Bytes, PdfRenderResult Result)> RenderAsync(
        PdfTemplate template, PricingRequest req, PricingResponse res, ShopSettings shop,
        CancellationToken ct) =>
        RenderCoreAsync(template, req, res, shop, extraVariables: null, ct);

    /// <summary>
    /// Render a template from generic workflow facts (generatePdf node).
    /// Facts map onto the template variables: every fact is available as
    /// {{factName}}, plus friendly aliases {{name}}, {{total}},
    /// {{customer.name}}, {{order.total}}... Items/totals are derived from
    /// facts (name/productName, price/subtotal, quantity, discount...).
    /// All values are HTML-escaped exactly like the pricing path.
    /// </summary>
    public Task<(byte[] Bytes, PdfRenderResult Result)> RenderFromFactsAsync(
        PdfTemplate template, IReadOnlyDictionary<string, object?> facts,
        ShopSettings shop, CancellationToken ct)
    {
        string Fact(string[] keys, string fallback = "")
        {
            foreach (string key in keys)
                if (facts.TryGetValue(key, out object? v) && v is not null &&
                    v.ToString() is { Length: > 0 } s)
                    return s;
            return fallback;
        }
        decimal? Num(string[] keys)
        {
            foreach (string key in keys)
                if (facts.TryGetValue(key, out object? v) && v is not null &&
                    decimal.TryParse(v.ToString(), NumberStyles.Any,
                        CultureInfo.InvariantCulture, out decimal d))
                    return d;
            return null;
        }

        string currency = Fact(["currency"], shop.Currency);
        string customerName = Fact(["customerName", "name", "customer.name"], "Khách hàng");
        string tier = Fact(["tier", "customerTier"], "standard");
        decimal quantity = Math.Max(1m, Num(["quantity", "qty"]) ?? 1m);
        decimal subtotal = Num(["subtotal", "orderSubtotal"]) ??
            Num(["total", "grandTotal", "orderTotal", "amount"]) ??
            (Num(["price", "unitPrice"]) ?? 0m) * quantity;
        subtotal = VndMoney.Round(subtotal);
        decimal discount = VndMoney.Round(Num(["discountAmount", "discount"]) ??
            subtotal * (Num(["extraDiscountRate"]) ??
                        (Num(["discountPercent"]) ?? 0m) / 100m));
        decimal coupon = VndMoney.Round(Num(["couponDiscountAmount", "couponAmount"]) ?? 0m);
        decimal shipping = VndMoney.Round(Num(["shippingFee", "shipping"]) ?? 0m);
        decimal taxRate = Num(["taxRate"]) ?? 0m;
        decimal tax = VndMoney.Round(Num(["taxAmount", "tax"]) ??
            Math.Max(0m, subtotal - discount - coupon) * taxRate);
        decimal grandTotal = VndMoney.Round(Num(["total", "grandTotal", "orderTotal", "amount"]) ??
            Math.Max(0m, subtotal - discount - coupon + shipping + tax));
        string decision = Fact(["decision", "status"], "approve");

        var req = new PricingRequest
        {
            TenantId = shop.TenantId,
            Customer = new CustomerInput
            {
                Id = Fact(["customerId", "id"], ""),
                Name = customerName,
                Tier = tier
            },
            Items =
            [
                new CartItemInput
                {
                    Sku = Fact(["sku"], ""),
                    Name = Fact(["productName", "itemName", "name"], "Sản phẩm / dịch vụ"),
                    UnitPrice = quantity == 0 ? subtotal : VndMoney.Round(subtotal / quantity),
                    Quantity = (int)quantity
                }
            ],
            CouponCode = Fact(["couponCode", "coupon"], "") is { Length: > 0 } cc ? cc : null,
            Region = Fact(["region"], ""),
            Country = Fact(["country"], "")
        };
        var res = new PricingResponse
        {
            Currency = currency,
            Decision = decision,
            Subtotal = subtotal,
            TotalDiscountRate = subtotal > 0 ? discount / subtotal : 0m,
            DiscountAmount = discount,
            CouponDiscountAmount = coupon,
            MerchandiseTotal = Math.Max(0m, subtotal - discount - coupon),
            ShippingFee = shipping,
            TaxRate = taxRate,
            TaxAmount = tax,
            GrandTotal = grandTotal,
            RequiresReview = decision is "review" or "pending-approval",
            RiskScore = (int)(Num(["riskScore"]) ?? 0m),
            EvaluatedAt = DateTimeOffset.UtcNow
        };

        var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, object? value) in facts)
            extra[key] = FormatFact(value);
        // Friendly aliases win over raw facts of the same name.
        extra["name"] = customerName;
        extra["total"] = Money(grandTotal, currency);
        extra["subtotal"] = Money(subtotal, currency);
        extra["customer.name"] = customerName;
        extra["customer.tier"] = tier;
        extra["order.total"] = Money(grandTotal, currency);
        extra["order.subtotal"] = Money(subtotal, currency);
        extra["shop.name"] = shop.ShopName;
        return RenderCoreAsync(template, req, res, shop, extra, ct);
    }

    private static string FormatFact(object? value) => value switch
    {
        null => "",
        decimal d => d.ToString("0.##", CultureInfo.InvariantCulture),
        double db => db.ToString("0.##", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => value.ToString() ?? ""
    };

    private async Task<(byte[] Bytes, PdfRenderResult Result)> RenderCoreAsync(
        PdfTemplate template, PricingRequest req, PricingResponse res, ShopSettings shop,
        IReadOnlyDictionary<string, string>? extraVariables, CancellationToken ct)
    {
        string html = BuildHtml(template, req, res, shop, extraVariables);
        var options = new PdfRenderOptions
        {
            PageSize = string.Equals(template.Page?.Size, "Letter", StringComparison.OrdinalIgnoreCase)
                ? PdfPageSize.Letter : PdfPageSize.A4,
            Orientation = string.Equals(template.Page?.Orientation, "Landscape", StringComparison.OrdinalIgnoreCase)
                ? PdfOrientation.Landscape : PdfOrientation.Portrait,
            Margins = PdfMargins.Uniform(Math.Clamp(template.Page?.MarginMm ?? 15, 5, 40)),
            Header = new PdfHeaderFooter(
                CenterHtml: $"<b style=\"color:{SafeColor(shop.BrandColor, "#0c6b6b")};\">{Esc(shop.ShopName)}</b>",
                RightHtml: "Trang counter(page)/counter(pages)", HeightMm: 16, ShowLine: true),
            Footer = new PdfHeaderFooter(
                CenterHtml: "Generated by Muonroi Rule Engine + Muonroi.Pdf (PDF Studio)",
                HeightMm: 12, ShowLine: true),
            TemplateId = "studio-" + template.DocumentType
        };
        using var ms = new MemoryStream();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        PdfRenderResult result = await pdf.RenderAsync(html, ms, options, ct);
        stopwatch.Stop();
        log?.Info("PDF rendered: template {TemplateName} type {DocumentType}, {PageCount} pages, " +
                  "{ByteCount} bytes, {DurationMs}ms",
            template.Name, template.DocumentType, result.PageCount, ms.Length,
            Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1));
        return (ms.ToArray(), result);
    }

    /// <summary>Normalize flat block list into bands (backward compatible).</summary>
    public static List<PdfBand> NormalizeBands(PdfTemplate template)
    {
        if (template.Bands is { Count: > 0 })
        {
            var ordered = KnownBands
                .Select(type => template.Bands.FirstOrDefault(b => b.Type == type)
                                ?? new PdfBand { Id = type, Type = type, Label = BandLabel(type) })
                .ToList();
            foreach (PdfBand extra in template.Bands.Where(b => !KnownBands.Contains(b.Type)))
                ordered.Add(extra);
            return ordered;
        }
        var bands = KnownBands.Select(t => new PdfBand { Id = t, Type = t, Label = BandLabel(t) }).ToList();
        foreach (PdfBlock block in template.Blocks)
        {
            string bandType = block.Type switch
            {
                "brandHeader" or "shopInfo" or "heading" => "reportHeader",
                "itemsTable" or "table" => "detail",
                "terms" or "signature" => "pageFooter",
                _ => "reportFooter"
            };
            bands.First(b => b.Type == bandType).Controls.Add(block);
        }
        return bands;
    }

    public static string BandLabel(string type) => type switch
    {
        "reportHeader" => "Đầu báo cáo (Report Header)",
        "pageHeader" => "Đầu trang (Page Header)",
        "detail" => "Chi tiết (Detail)",
        "reportFooter" => "Cuối báo cáo (Report Footer)",
        "pageFooter" => "Cuối trang (Page Footer)",
        _ => type
    };

    public static bool ConditionMatches(string? condition, PricingRequest req, PricingResponse res) =>
        (condition ?? "always") switch
        {
            "always" => true,
            "requiresReview" => res.RequiresReview || res.Decision == "review",
            "vip" => string.Equals(req.Customer.Tier, "vip", StringComparison.OrdinalIgnoreCase),
            "couponApplied" => res.CouponDiscountAmount > 0 ||
                (res.Facts.TryGetValue("couponStatus", out object? s) && s?.ToString() == "applied"),
            "approved" => res.Decision == "approve",
            "review" => res.Decision == "review",
            "rejected" => res.Decision == "reject",
            _ => false
        };

    public static Dictionary<string, string> Variables(
        PricingRequest req, PricingResponse res, ShopSettings shop) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["shop.name"] = shop.ShopName,
        ["shop.tenantId"] = shop.TenantId,
        ["customer.name"] = req.Customer.Name,
        ["customer.id"] = req.Customer.Id,
        ["customer.tier"] = req.Customer.Tier,
        ["order.subtotal"] = Money(res.Subtotal, res.Currency),
        ["order.discount"] = Money(res.DiscountAmount, res.Currency),
        ["order.coupon"] = Money(res.CouponDiscountAmount, res.Currency),
        ["order.shipping"] = Money(res.ShippingFee, res.Currency),
        ["order.tax"] = Money(res.TaxAmount, res.Currency),
        ["order.total"] = Money(res.GrandTotal, res.Currency),
        ["order.decision"] = res.Decision.ToUpperInvariant(),
        ["order.riskScore"] = res.RiskScore.ToString(CultureInfo.InvariantCulture),
        ["order.currency"] = res.Currency,
        ["order.region"] = req.Region,
        ["order.country"] = req.Country,
        ["order.couponCode"] = req.CouponCode ?? "",
        ["order.date"] = res.EvaluatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC"
    };

    /// <summary>Escape user text first, then substitute {{variables}} with escaped values.</summary>
    public static string Substitute(string? text, IReadOnlyDictionary<string, string> variables)
    {
        string escaped = Esc(text ?? string.Empty);
        return VariableRegex().Replace(escaped, m =>
            variables.TryGetValue(m.Groups[1].Value.Trim(), out string? value)
                ? Esc(value)
                : m.Value); // unknown variable stays visible so the designer notices
    }

    public static string BuildHtml(PdfTemplate template, PricingRequest req, PricingResponse res,
        ShopSettings shop, IReadOnlyDictionary<string, string>? extraVariables = null)
    {
        var vars = Variables(req, res, shop);
        if (extraVariables is not null)
            foreach ((string key, string value) in extraVariables)
                vars[key] = value;
        string brand = SafeColor(shop.BrandColor, "#0c6b6b");
        var sb = new StringBuilder();
        sb.Append($$"""
        <!DOCTYPE html><html><head><meta charset="utf-8"/><style>
          body { font-family: Arial, sans-serif; font-size: 11pt; color: #222; margin: 0; }
          /* Long titles/labels wrap onto the next line instead of being
             silently clipped at the page edge (blind round 3). */
          h1, p, div, td, th { overflow-wrap: anywhere; word-break: break-word; }
          h1 { line-height: 1.25; }
          .band { margin-bottom: 10px; }
          .band-label { font-size: 8pt; color: #999; border-bottom: 1px dashed #ddd; margin-bottom: 4px; }
          table { width: 100%; border-collapse: collapse; table-layout: fixed; margin-bottom: 10px; }
          th, td { border: 1px solid #ccc; padding: 6px 8px; }
          th { background-color: {{brand}}; color: #fff; text-align: left; }
          .num { text-align: right; }
          .totals { float: right; width: 45%; }
          .totals td { border: none; padding: 3px 8px; }
          .grand { font-weight: bold; border-top: 2px solid {{brand}}; font-size: 12pt; }
          .badge { border-radius: 6px; padding: 8px 10px; margin: 8px 0; }
          .qr { border: 2px dashed #888; border-radius: 8px; padding: 18px; text-align: center; color: #555; margin: 10px 0; }
          .logo { border: 2px dashed {{brand}}; color: {{brand}}; border-radius: 8px; padding: 14px; text-align: center; font-weight: bold; }
          .sig { margin-top: 36px; }
          .sig-line { border-top: 1px solid #333; width: 40%; padding-top: 4px; }
        </style></head><body>
        """);

        // P6-A: the default template carries BOTH a discountLines block and
        // a totals block. discountLines itemises each discount; totals then
        // shows only the "Tổng giảm giá" summary — the same line must never
        // print twice (blind round 8). Repeated money blocks render once.
        var allVisible = NormalizeBands(template)
            .SelectMany(b => b.Controls)
            .Where(c => KnownBlockTypes.Contains(c.Type) && ConditionMatches(c.Condition, req, res))
            .ToList();
        bool itemisedElsewhere = allVisible.Any(c => c.Type == "discountLines");
        var renderedMoneyBlocks = new HashSet<string>();
        foreach (PdfBand band in NormalizeBands(template))
        {
            var visible = band.Controls
                .Where(c => KnownBlockTypes.Contains(c.Type) && ConditionMatches(c.Condition, req, res))
                .ToList();
            if (visible.Count == 0) continue;
            sb.Append("<div class=\"band\">");
            foreach (PdfBlock block in visible)
            {
                if (block.Type is "discountLines" or "totals" &&
                    !renderedMoneyBlocks.Add(block.Type))
                    continue;
                sb.Append(RenderBlock(block, req, res, shop, vars, brand, itemisedElsewhere));
            }
            sb.Append("</div>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static string RenderBlock(PdfBlock block, PricingRequest req, PricingResponse res,
        ShopSettings shop, Dictionary<string, string> vars, string brand,
        bool itemisedElsewhere = false)
    {
        PdfBlockStyle style = block.Style ?? new PdfBlockStyle();
        string align = style.Align is "center" or "right" ? style.Align : "left";
        int fontSize = Math.Clamp(style.FontSize, 8, 32);
        string color = SafeColor(style.Color, block.Type == "brandHeader" ? brand : "#222222");
        string bg = style.Background is null ? "" : $"background-color:{SafeColor(style.Background, "#ffffff")};";
        int width = Math.Clamp(block.WidthPercent <= 0 ? 100 : block.WidthPercent, 10, 100);
        string css = $"text-align:{align};font-size:{fontSize}pt;color:{color};{bg}" +
                     (style.Bold ? "font-weight:bold;" : "") +
                     (width < 100 ? $"width:{width}%;" : "");
        string text = Substitute(block.Text, vars);

        return block.Type switch
        {
            "itemsTable" or "table" => ItemsTable(req, res, brand),
            "discountLines" => DiscountLines(res),
            "totals" => TotalsTable(res, itemisedElsewhere),
            "conditionalBadge" => $"<div class=\"badge\" style=\"{css}\">{text}</div>",
            "qrPlaceholder" or "qrCode" => QrBlock(block, vars, css),
            "barcode" => BarcodeBlock(block, vars, css),
            "imagePlaceholder" => $"<div class=\"logo\" style=\"{css}\">{(text.Length > 0 ? text : Esc(shop.ShopName))}</div>",
            "signature" => $"<div class=\"sig\" style=\"{css}\"><div class=\"sig-line\">{text}</div></div>",
            "line" or "divider" => "<hr style=\"border:none;border-top:1px solid #bbb;margin:10px 0;\"/>",
            "spacer" => "<div style=\"height:16px;\"></div>",
            "pageInfo" => $"<p style=\"{css}\">{(text.Length > 0 ? text : "Trang counter(page)/counter(pages)")}</p>",
            "heading" => $"<h1 style=\"{css};margin:6px 0 10px 0;\">{text}</h1>",
            "brandHeader" => $"<div style=\"{css}\">{text}</div>",
            _ => $"<p style=\"{css};margin:4px 0;\">{text}</p>"
        };
    }


    /// <summary>Substitute {{variables}} into the raw payload (no HTML
    /// escaping: the value is encoded into modules, captions are escaped
    /// by the SVG builder). Unknown variables stay visible, like Substitute.</summary>
    public static string SubstituteRaw(string? text, IReadOnlyDictionary<string, string> variables) =>
        VariableRegex().Replace(text ?? string.Empty, m =>
            variables.TryGetValue(m.Groups[1].Value.Trim(), out string? value) ? value : m.Value);

    private static string QrBlock(PdfBlock block, Dictionary<string, string> vars, string css)
    {
        string payload = SubstituteRaw(block.Text, vars).Trim();
        if (payload.Length == 0) payload = "Muonroi";
        try
        {
            return $"<div style=\"{css};margin:10px 0;\">{BarcodeSvg.QrSvg(payload, moduleSize: 4, showCaption: true)}</div>";
        }
        catch (ArgumentException ex)
        {
            return $"<div class=\"qr\" style=\"{css}\">Mã QR không tạo được: {Esc(ex.Message)}</div>";
        }
    }

    private static string BarcodeBlock(PdfBlock block, Dictionary<string, string> vars, string css)
    {
        string payload = SubstituteRaw(block.Text, vars).Trim();
        if (payload.Length == 0) payload = "MUONROI";
        try
        {
            return $"<div style=\"{css};margin:10px 0;\">{BarcodeSvg.Code128Svg(payload)}</div>";
        }
        catch (ArgumentException)
        {
            return $"<div class=\"qr\" style=\"{css}\">Mã vạch không tạo được: nội dung \"{Esc(payload)}\" " +
                   "chứa ký tự ngoài ASCII in được (Code 128-B). Hãy dùng mã đơn/mã khách dạng chữ-số.</div>";
        }
    }

    private static string ItemsTable(PricingRequest req, PricingResponse res, string brand)
    {
        var sb = new StringBuilder();
        sb.Append("<table><thead><tr><th style=\"width:38%\">Sản phẩm</th><th style=\"width:16%\">SKU</th>" +
                  "<th class=\"num\" style=\"width:14%\">Đơn giá</th><th class=\"num\" style=\"width:10%\">SL</th>" +
                  "<th class=\"num\" style=\"width:22%\">Thành tiền</th></tr></thead><tbody>");
        foreach (CartItemInput item in req.Items)
        {
            sb.Append($"<tr><td>{Esc(item.Name)}</td><td>{Esc(item.Sku)}</td>" +
                      $"<td class=\"num\">{Money(item.UnitPrice, res.Currency)}</td>" +
                      $"<td class=\"num\">{item.Quantity}</td>" +
                      $"<td class=\"num\">{Money(item.UnitPrice * item.Quantity, res.Currency)}</td></tr>");
        }
        sb.Append("</tbody></table>");
        return sb.ToString();
    }

    /// <summary>Each stacked discount on its own line with its own
    /// name/rate/amount (InvoiceMoneyLines) — never one blended line whose
    /// percent label does not produce its amount.</summary>
    private static string DiscountRows(PricingResponse res)
    {
        var lines = InvoiceMoneyLines.DiscountLines(res);
        if (lines.Count == 0)
            return $"<tr><td>Giảm giá</td><td class=\"num\">-{Money(0m, res.Currency)}</td></tr>";
        return string.Concat(lines.Select(l =>
            $"<tr><td>{Esc(l.Label)}</td><td class=\"num\">" +
            $"{(l.Amount < 0 ? "-" + Money(-l.Amount, res.Currency) : "+" + Money(l.Amount, res.Currency))}</td></tr>"));
    }

    private static string DiscountLines(PricingResponse res) =>
        $"<table class=\"totals\">{DiscountRows(res)}</table><div style=\"clear: both;\"></div>";

    private static string TotalsTable(PricingResponse res, bool itemisedElsewhere = false)
    {
        // With a discountLines block in the template the itemised lines are
        // already printed; totals carries the summary only, so no discount
        // line repeats. Without it, totals itemises inline.
        string discountRows = itemisedElsewhere
            ? $"<tr><td>Tổng giảm giá</td><td class=\"num\">-{Money(InvoiceMoneyLines.TotalDiscount(res), res.Currency)}</td></tr>"
            : DiscountRows(res);
        return $"""
        <table class="totals">
          <tr><td>Tạm tính</td><td class="num">{Money(res.Subtotal, res.Currency)}</td></tr>
          {discountRows}
          <tr><td>Vận chuyển</td><td class="num">{Money(res.ShippingFee, res.Currency)}</td></tr>
          <tr><td>Thuế ({VndMoney.Percent(res.TaxRate)})</td><td class="num">{Money(res.TaxAmount, res.Currency)}</td></tr>
          <tr class="grand"><td>Tổng cộng</td><td class="num">{Money(res.GrandTotal, res.Currency)}</td></tr>
        </table><div style="clear: both;"></div>
        """;
    }

    public static string Esc(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

    private static string Money(decimal v, string currency) =>
        VndMoney.Format(v, currency);

    private static string SafeColor(string? color, string fallback) =>
        color is not null && ColorRegex().IsMatch(color) ? color : fallback;

    [GeneratedRegex(@"\{\{\s*([a-zA-Z0-9_.]+)\s*\}\}")]
    private static partial Regex VariableRegex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColorRegex();
}
