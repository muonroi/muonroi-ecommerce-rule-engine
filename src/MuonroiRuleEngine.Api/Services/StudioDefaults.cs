using System.Text.Json;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>Default Studio content: the phase-1 pricing pipeline as a drag-drop graph
/// plus a starter invoice template. Seeded into DB and served as reset/default.</summary>
public static class StudioDefaults
{
    private static Dictionary<string, JsonElement> Cfg(object value)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(value)) ?? new();
        // "operator" is a C# keyword in anonymous types; author it as operator_.
        if (dict.Remove("operator_", out JsonElement op)) dict["operator"] = op;
        return dict;
    }

    private static WorkflowNode Node(string id, string type, string label, int order,
        double x, double y, object? config = null, string? ruleCode = null) => new()
    {
        Id = id, Type = type, Label = label, Order = order, X = x, Y = y,
        Config = config is null ? new() : Cfg(config),
        Metadata = ruleCode is null ? new() : new() { ["ruleCode"] = ruleCode, ["source"] = "compiled" }
    };

    public static WorkflowGraph DefaultWorkflow() => new()
    {
        Workflow = "ecommerce-pricing",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["studio"] = "workflow-canvas", ["templateType"] = "pricing" },
        Nodes =
        [
            Node("cart", "cart", "Giỏ hàng", 10, 40, 180, ruleCode: "CART_VALIDATION"),
            Node("stock", "stock", "Kiểm tra tồn kho", 20, 260, 60, ruleCode: "STOCK_ELIGIBILITY"),
            Node("tier", "tier", "Hạng khách", 30, 260, 180, new { tierOverride = "" }, "CUSTOMER_TIER"),
            Node("loyalty", "generatedDiscount", "Giảm thân thiết", 35, 260, 300, ruleCode: "LOYALTY_DISCOUNT"),
            Node("seasonal", "generatedDiscount", "Giảm mùa vụ", 36, 260, 400, ruleCode: "SEASONAL_DISCOUNT"),
            Node("first-order", "generatedDiscount", "Giảm đơn đầu", 37, 260, 500, ruleCode: "FIRST_ORDER_DISCOUNT"),
            Node("decision-table", "decisionTable", "Bảng quyết định", 40, 500, 180,
                new { tableId = "discount-pricing" }, "DECISION_TABLE_PRICING"),
            Node("coupon", "coupon", "Coupon / Khuyến mãi", 50, 720, 180,
                new { code = "WELCOME10" }, "COUPON_PROMOTION"),
            Node("custom-discount", "customDiscount", "Giảm giá tùy chỉnh", 55, 720, 330,
                new { mode = "percent", value = 0, minSubtotal = 0, requiredTier = "" }),
            Node("shipping", "shipping", "Vận chuyển", 56, 940, 90,
                new { mode = "threshold", freeShippingThreshold = 0, flatFee = 0 }),
            Node("tax", "tax", "Thuế", 57, 940, 210, new { taxRatePercent = (decimal?)null }),
            Node("risk", "risk", "Rủi ro", 60, 720, 60,
                new { reviewThreshold = (int?)null }, "RISK_ASSESSMENT"),
            Node("final", "final", "Tổng kết", 70, 1160, 180, ruleCode: "FINAL_PRICING"),
            Node("pdf", "pdfOutput", "Xuất PDF", 80, 1380, 180, new { documentType = "invoice" })
        ],
        Edges =
        [
            new() { From = "cart", To = "stock" },
            new() { From = "cart", To = "tier" },
            new() { From = "cart", To = "loyalty" },
            new() { From = "cart", To = "seasonal" },
            new() { From = "cart", To = "first-order" },
            new() { From = "tier", To = "decision-table" },
            new() { From = "decision-table", To = "coupon" },
            new() { From = "coupon", To = "custom-discount" },
            new() { From = "decision-table", To = "shipping" },
            new() { From = "decision-table", To = "tax" },
            new() { From = "cart", To = "risk" },
            new() { From = "stock", To = "final" },
            new() { From = "custom-discount", To = "final" },
            new() { From = "shipping", To = "final" },
            new() { From = "tax", To = "final" },
            new() { From = "risk", To = "final" },
            new() { From = "loyalty", To = "final" },
            new() { From = "seasonal", To = "final" },
            new() { From = "first-order", To = "final" },
            new() { From = "final", To = "pdf" }
        ]
    };

    private static PdfBlock Block(string id, string type, string text = "",
        string condition = "always", PdfBlockStyle? style = null) => new()
    {
        Id = id, Type = type, Text = text, Condition = condition, Style = style ?? new()
    };

    public static PdfTemplate DefaultPdfTemplate() => new()
    {
        Name = "Hoá đơn mặc định",
        DocumentType = "invoice",
        Blocks =
        [
            Block("brand", "brandHeader", "{{shop.name}}",
                style: new PdfBlockStyle { FontSize = 20, Bold = true }),
            Block("shop", "shopInfo", "Shop: {{shop.name}} ({{shop.tenantId}}) — {{order.date}}"),
            Block("title", "heading", "HÓA ĐƠN / INVOICE",
                style: new PdfBlockStyle { FontSize = 16, Bold = true }),
            Block("customer", "customerInfo",
                "Khách hàng: {{customer.name}} ({{customer.id}}) — hạng {{customer.tier}}"),
            Block("vip-badge", "conditionalBadge", "★ Khách VIP — cảm ơn bạn đã đồng hành cùng {{shop.name}}!",
                condition: "vip",
                style: new PdfBlockStyle { Align = "center", Bold = true, Background = "#fff3cd", Color = "#7a5b00" }),
            Block("review-badge", "conditionalBadge", "⚠ Đơn hàng đang chờ duyệt (điểm rủi ro {{order.riskScore}})",
                condition: "requiresReview",
                style: new PdfBlockStyle { Align = "center", Bold = true, Background = "#fde8e8", Color = "#8a1f1f" }),
            Block("items", "itemsTable"),
            Block("discounts", "discountLines"),
            Block("totals", "totals"),
            Block("coupon-note", "note", "Coupon {{order.couponCode}} đã được áp dụng cho đơn này.",
                condition: "couponApplied"),
            Block("thanks", "note", "Cảm ơn {{customer.name}} đã mua hàng tại {{shop.name}}!"),
            Block("qr", "qrPlaceholder", "Quét mã để thanh toán {{order.total}}"),
            Block("signature", "signature", "Người bán ký tên"),
            Block("terms", "terms", "Điều khoản: hàng đã bán được đổi trả trong 7 ngày nếu còn nguyên vẹn.")
        ]
    };

    /// <summary>Supported {{variable}} chips for the PDF Studio editor.</summary>
    public static readonly string[] PdfVariables =
    [
        "shop.name", "shop.tenantId", "customer.name", "customer.id", "customer.tier",
        "order.subtotal", "order.discount", "order.coupon", "order.shipping",
        "order.tax", "order.total", "order.decision", "order.riskScore",
        "order.currency", "order.region", "order.country", "order.couponCode", "order.date"
    ];

    /// <summary>CRUD API rule template: validate + transform product before save,
    /// notify after. Publish it, then create a product in the sandbox to see it run.</summary>
    public static WorkflowGraph CrudTemplate() => new()
    {
        Workflow = "crud-product-rule",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["templateType"] = "crud" },
        Nodes =
        [
            Node("trigger", "trigger", "Khi tạo Sản phẩm", 10, 40, 180,
                new { triggerKind = "crud", entity = "products", operation = "Create", timing = "Before" }),
            Node("validate-price", "validation", "Giá phải > 0", 20, 300, 180,
                new { field = "price", operator_ = "lte", value = "0", message = "Giá sản phẩm phải lớn hơn 0." }),
            Node("check-category", "condition", "Danh mục electronics?", 30, 560, 180,
                new { field = "category", operator_ = "eq", value = "electronics" }),
            Node("add-fee", "setField", "Cộng phí xử lý 5%", 40, 820, 80,
                new { field = "price", formula = "price * 1.05" }),
            Node("notify", "notification", "Thông báo đội vận hành", 50, 1080, 180,
                new { channel = "email", message = "Sản phẩm mới: {name} giá {price}" }),
            Node("end", "end", "Kết thúc", 60, 1320, 180)
        ],
        Edges =
        [
            new() { From = "trigger", To = "validate-price" },
            new() { From = "validate-price", To = "check-category" },
            new() { From = "check-category", To = "add-fee", Kind = "true" },
            new() { From = "check-category", To = "notify", Kind = "false" },
            new() { From = "add-fee", To = "notify" },
            new() { From = "notify", To = "end" }
        ]
    };

    /// <summary>Campaign template: segment VIP customers, create coupon, notify (outbox).</summary>
    public static WorkflowGraph CampaignTemplate() => new()
    {
        Workflow = "campaign-vip",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["templateType"] = "campaign" },
        Nodes =
        [
            Node("trigger", "trigger", "Campaign bắt đầu", 10, 40, 180,
                new { triggerKind = "schedule", schedule = "Chạy thủ công / theo lịch" }),
            Node("segment", "segment", "Khách VIP", 20, 300, 180,
                new { field = "tier", operator_ = "eq", value = "vip" }),
            Node("discount", "discount", "Giảm 15%", 30, 560, 180,
                new { percent = 15, assumedBasket = 200 }),
            Node("coupon", "createCoupon", "Tạo coupon VIP15", 40, 820, 180,
                new { code = "VIP15", percent = 15, maxDiscount = 100 }),
            Node("notify", "notification", "Gửi thông báo ưu đãi", 50, 1080, 180,
                new { channel = "email", message = "Chào {name}, bạn được tặng coupon VIP15 giảm 15%!" }),
            Node("end", "end", "Kết thúc", 60, 1320, 180)
        ],
        Edges =
        [
            new() { From = "trigger", To = "segment" },
            new() { From = "segment", To = "discount", Kind = "true" },
            new() { From = "segment", To = "end", Kind = "false" },
            new() { From = "discount", To = "coupon" },
            new() { From = "coupon", To = "notify" },
            new() { From = "notify", To = "end" }
        ]
    };

    public static WorkflowGraph BlankTemplate() => new()
    {
        Workflow = "blank-workflow",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["templateType"] = "blank" },
        Nodes =
        [
            Node("trigger", "trigger", "Bắt đầu", 10, 40, 180,
                new { triggerKind = "manual" }),
            Node("end", "end", "Kết thúc", 20, 360, 180)
        ],
        Edges = [new() { From = "trigger", To = "end" }]
    };

}
