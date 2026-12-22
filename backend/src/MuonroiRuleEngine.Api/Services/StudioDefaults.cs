using System.Text.Json;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>Default Studio content: the phase-1 pricing pipeline as a drag-drop graph
/// plus a starter invoice template. Seeded into DB and served as reset/default.</summary>
public static class StudioDefaults
{
    /// <summary>Sample operations-team inbox used as the default recipient
    /// for internal notifications in templates (never the customer's
    /// {email}). Replace with the shop's real ops address before sending
    /// for real; without an SMTP credential it lands in the outbox.</summary>
    public const string OpsSampleEmail = "doi-van-hanh@cuahang.example";

    /// <summary>P6-C (blind vòng 8): sample workflows seeded into a fresh
    /// trial/demo shop are marked CreatedBy="seed" and do NOT eat the
    /// plan workflow quota — a new Free trial must be able to create its
    /// first promotion immediately instead of starting at 2/5 (or 5/5
    /// after earlier sessions). Saving a new version of a seed workflow
    /// (CreatedBy=user/agent) makes that name count like any user
    /// workflow. See BillingService.UsageAsync.</summary>
    public const string SeedCreatedBy = "seed";
    public const string DefaultPricingWorkflowName = "Quy trình tính giá mặc định";
    public const string CrudSampleWorkflowName = "Quy tắc cho dữ liệu (mẫu)";

    /// <summary>Names of every workflow the seed may create (guest seed +
    /// shared demo seed). Used by the startup cleanup to re-mark seed
    /// rows in demo/guest tenants created before the marker existed.</summary>
    public static readonly string[] SeedWorkflowNames =
        [DefaultPricingWorkflowName, CrudSampleWorkflowName, PackingFeeWorkflowName];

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

    /// <summary>Default template for a document type (invoice when unknown).</summary>
    public static PdfTemplate DefaultPdfTemplate(string? documentType = null)
    {
        string type = documentType is "quotation" or "decision-report"
            ? documentType : "invoice";
        (string name, string title) = type switch
        {
            "quotation" => ("Báo giá mặc định", "BÁO GIÁ / QUOTATION"),
            "decision-report" => ("Báo cáo quyết định mặc định", "BÁO CÁO QUYẾT ĐỊNH / DECISION REPORT"),
            _ => ("Hoá đơn mặc định", "HÓA ĐƠN / INVOICE")
        };
        return new PdfTemplate
        {
        Name = name,
        DocumentType = type,
        Blocks =
        [
            Block("brand", "brandHeader", "{{shop.name}}",
                style: new PdfBlockStyle { FontSize = 20, Bold = true }),
            Block("shop", "shopInfo", "Shop: {{shop.name}} ({{shop.tenantId}}) — {{order.date}}"),
            Block("title", "heading", title,
                style: new PdfBlockStyle { FontSize = 16, Bold = true }),
            Block("customer", "customerInfo",
                "Khách hàng: {{customer.name}} ({{customer.id}}) — hạng {{customer.tier}}"),
            Block("vip-badge", "conditionalBadge", "Khách VIP — cảm ơn bạn đã đồng hành cùng {{shop.name}}!",
                condition: "vip",
                style: new PdfBlockStyle { Align = "center", Bold = true, Background = "#fff3cd", Color = "#7a5b00" }),
            Block("review-badge", "conditionalBadge", "Đơn hàng đang chờ duyệt (điểm rủi ro {{order.riskScore}})",
                condition: "requiresReview",
                style: new PdfBlockStyle { Align = "center", Bold = true, Background = "#fde8e8", Color = "#8a1f1f" }),
            Block("items", "itemsTable"),
            Block("discounts", "discountLines"),
            Block("totals", "totals"),
            Block("coupon-note", "note", "Coupon {{order.couponCode}} đã được áp dụng cho đơn này.",
                condition: "couponApplied"),
            Block("thanks", "note", "Cảm ơn {{customer.name}} đã mua hàng tại {{shop.name}}!"),
            Block("qr", "qrPlaceholder", "Quét mã để thanh toán {{order.total}}"),
            Block("barcode", "barcode", "{{customer.id}}"),
            Block("signature", "signature", "Người bán ký tên"),
            Block("terms", "terms", "Điều khoản: hàng đã bán được đổi trả trong 7 ngày nếu còn nguyên vẹn.")
        ]
        };
    }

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
            Node("check-category", "condition", "Danh mục Thời trang?", 30, 560, 180,
                new { field = "category", operator_ = "eq", value = "fashion" }),
            Node("add-fee", "setField", "Cộng phí đóng gói 5%", 40, 820, 80,
                new { field = "price", formula = "price * 1.05" }),
            Node("notify", "notification", "Thông báo đội vận hành", 50, 1080, 180,
                new { channel = "email", to = OpsSampleEmail,
                      subject = "Sản phẩm mới cần kiểm tra",
                      message = "Sản phẩm mới: {name} giá {price}đ. " +
                                "(Email mẫu của đội vận hành — hãy đổi thành địa chỉ thật của shop.)" }),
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
                new { percent = 15, assumedBasket = 500000 }),
            Node("coupon", "createCoupon", "Tạo coupon VIP15", 40, 820, 180,
                new { code = "VIP15", percent = 15, maxDiscount = 100000 }),
            Node("notify", "notification", "Gửi thông báo ưu đãi cho khách", 50, 1080, 180,
                new { channel = "email", to = "{email}",
                      subject = "Ưu đãi dành riêng cho bạn",
                      message = "Chào {name}, bạn được tặng coupon VIP15 giảm 15% (tối đa 100.000đ)!" }),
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


    /// <summary>Automation template: new order in Data (manual create or
    /// Excel/CSV import) AND/OR webhook in -> big-order check (VND)
    /// -> notify the operations team. The trigger source defaults to
    /// "both" so publishing the sample is enough for a new order in Data
    /// to run it (blind round 6: webhook-only left imported orders
    /// unprocessed with no run history). Narrow it in the trigger step's
    /// "Nguồn kích hoạt" choice. No external API call is included
    /// by default — add a "Gọi API bên ngoài" (HTTP) step yourself when
    /// you have a real endpoint to call.</summary>
    public static WorkflowGraph AutomationTemplate() => new()
    {
        Workflow = "automation-webhook-notify",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["templateType"] = "automation" },
        Nodes =
        [
            Node("webhook", "webhook-trigger",
                "Đơn mới trong Dữ liệu hoặc webhook từ hệ thống khác", 10, 40, 180,
                new { triggerSource = "both", dataEntity = "orders", secret = "" }),
            Node("check-total", "condition", "Tổng đơn trước khuyến mãi từ 500.000đ trở lên?", 20, 340, 180,
                new { field = "originalTotal", operator_ = "gte", value = "500000" }),
            Node("notify", "notification", "Thông báo đội vận hành", 30, 640, 180,
                new { channel = "email", to = OpsSampleEmail,
                      subject = "Đơn lớn cần xử lý: {originalTotal}đ",
                      message = "Đơn lớn từ {name}: tổng trước khuyến mãi {originalTotal}đ, phải trả {total}đ (ngưỡng 500.000đ). " +
                                "Đội vận hành kiểm tra và xử lý giúp nhé. " +
                                "(Email mẫu của đội vận hành — hãy đổi thành địa chỉ thật của shop.)" }),
            Node("end", "end", "Kết thúc", 40, 940, 180)
        ],
        Edges =
        [
            new() { From = "webhook", To = "check-total" },
            new() { From = "check-total", To = "notify", Kind = "true" },
            new() { From = "check-total", To = "end", Kind = "false" },
            new() { From = "notify", To = "end" }
        ]
    };

    /// <summary>Phase 3 schedule template: every day 09:00 (Asia/Bangkok) notify.
    /// Publish to activate; fires while the server is running.</summary>
    public static WorkflowGraph ScheduleTemplate() => new()
    {
        Workflow = "automation-schedule",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["templateType"] = "schedule" },
        Nodes =
        [
            Node("schedule", "schedule-trigger", "Mỗi ngày 9 giờ sáng", 10, 40, 180,
                new { scheduleKind = "daily", time = "09:00", everyMinutes = 30, weekday = 1,
                      cron = "0 9 * * *", timezone = "Asia/Bangkok" }),
            Node("notify", "notification", "Nhắc đội vận hành đầu ngày", 20, 340, 180,
                new { channel = "email", to = OpsSampleEmail,
                      subject = "Nhắc việc đầu ngày",
                      message = "Chào buổi sáng đội vận hành! Hôm nay là {scheduledAt}. Hãy kiểm tra đơn hàng mới. " +
                                "(Email mẫu của đội vận hành — hãy đổi thành địa chỉ thật của shop.)" }),
            Node("end", "end", "Kết thúc", 30, 640, 180)
        ],
        Edges =
        [
            new() { From = "schedule", To = "notify" },
            new() { From = "notify", To = "end" }
        ]
    };

    /// <summary>Demo child workflow for the subWorkflow node: computes a
    /// packing fee from subtotal. Seeded as a published workflow (default
    /// tenant) so the advanced-flow template runs out of the box.</summary>
    public const string PackingFeeWorkflowName = "Tính phí đóng gói";

    public static WorkflowGraph PackingFeeTemplate() => new()
    {
        Workflow = "packing-fee",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["templateType"] = "automation" },
        Nodes =
        [
            Node("start", "trigger", "Bắt đầu", 10, 40, 180, new { triggerKind = "manual" }),
            Node("fee", "setField", "Phí đóng gói 2% tạm tính", 20, 320, 180,
                new { field = "packingFee", formula = "subtotal * 0.02" }),
            Node("end", "end", "Kết thúc", 30, 600, 180)
        ],
        Edges =
        [
            new() { From = "start", To = "fee" },
            new() { From = "fee", To = "end" }
        ]
    };

    /// <summary>Advanced-flow demo: loop over item prices collecting line
    /// totals, fork two checks that merge, then call the packing-fee
    /// sub-workflow. Sample facts (VND): items=[100000,200000,300000], total=600000.</summary>
    public static WorkflowGraph AdvancedFlowTemplate() => new()
    {
        Workflow = "advanced-flow",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["templateType"] = "automation" },
        Nodes =
        [
            Node("start", "trigger", "Bắt đầu", 10, 40, 260, new { triggerKind = "manual" }),
            Node("loop", "loop", "Lặp qua từng món hàng", 20, 300, 260,
                new { sourceFact = "items", itemFact = "item", indexFact = "index",
                      collectFact = "lineTotal", resultFact = "loopResults",
                      maxIterations = 50, onItemError = "stop" }),
            Node("line", "setField", "Thành tiền từng món", 30, 580, 120,
                new { field = "lineTotal", formula = "item * 1.1" }),
            Node("check-a", "setField", "Nhánh A: ghi nhận tổng", 40, 580, 340,
                new { field = "branchA", formula = "total" }),
            Node("check-b", "setField", "Nhánh B: ghi nhận số món", 50, 580, 500,
                new { field = "branchB", formula = "loopCount" }),
            Node("merge", "merge", "Gộp hai nhánh kiểm tra", 60, 860, 420,
                new { mergePolicy = "lastWins", onBranchError = "continue" }),
            Node("sub", "subWorkflow", "Gọi quy trình tính phí đóng gói", 70, 1140, 420,
                new { workflowId = PackingFeeWorkflowName,
                      inputMapping = "subtotal=total",
                      outputMapping = "packingFee=packingFee",
                      onChildError = "stop" }),
            Node("notify", "notification", "Thông báo đội vận hành", 80, 1420, 420,
                new { channel = "email", to = OpsSampleEmail,
                      subject = "Kết quả xử lý đơn",
                      message = "Đã xử lý {loopCount} món, phí đóng gói {packingFee}đ, chi tiết {loopResults}. " +
                                "(Email mẫu của đội vận hành — hãy đổi thành địa chỉ thật của shop.)" }),
            Node("end", "end", "Kết thúc", 90, 1700, 420)
        ],
        Edges =
        [
            new() { From = "start", To = "loop" },
            new() { From = "loop", To = "line", Kind = "each" },
            new() { From = "line", To = "loop" },
            new() { From = "loop", To = "check-a", Kind = "done" },
            new() { From = "loop", To = "check-b", Kind = "done" },
            new() { From = "check-a", To = "merge" },
            new() { From = "check-b", To = "merge" },
            new() { From = "merge", To = "sub" },
            new() { From = "sub", To = "notify" },
            new() { From = "notify", To = "end" }
        ]
    };

    /// <summary>Rule-depth demo: CEP coupon-abuse guard + decision-table
    /// hit policy (CollectSum stacking) + JavaScript sandbox + Liquid text.
    /// Sample facts (VND): customerId, couponCode, tier=vip, subtotal=600000,
    /// couponCount=2, name. Run repeatedly with the same customerId to see
    /// the CEP branch flip after 5 attempts in 10 minutes.</summary>
    public static WorkflowGraph RuleDepthTemplate() => new()
    {
        Workflow = "rule-depth-demo",
        Metadata = new() { ["schema"] = "mui.engine.v2", ["templateType"] = "automation" },
        Nodes =
        [
            Node("start", "trigger", "Bắt đầu", 10, 40, 260, new { triggerKind = "manual" }),
            Node("cep", "cepCheck", "Chống lạm dụng coupon (CEP)", 20, 300, 260,
                new { cepKind = "coupon", customerField = "customerId" }),
            Node("block", "validation", "Chặn khi lạm dụng", 30, 580, 120,
                new { field = "cepFlagged", operator_ = "eq", value = "true",
                      message = "Khách thử coupon quá nhiều lần trong 10 phút — tạm chặn để kiểm tra." }),
            Node("stack", "decisionTable", "Cộng dồn khuyến mãi (CollectSum)", 40, 580, 400,
                new { tableId = "promotion-stacking", hitPolicy = "CollectSum",
                      inputMapping = "tier=tier\nsubtotal=subtotal\ncouponCount=couponCount" }),
            Node("code", "code", "Kiểm tra bằng JavaScript (sandbox)", 50, 880, 400,
                new { expression = "stackedDiscountRate > 0",
                      outputFields = "finalDiscount = subtotal * stackedDiscountRate" }),
            Node("text", "liquid", "Dựng nội dung thông báo (Liquid)", 60, 1180, 400,
                new { template = "Xin chào {{ name }}, bạn được giảm {{ finaldiscount }} cho đơn {{ subtotal }}.",
                      outputField = "messageText" }),
            Node("notify", "notification", "Thông báo đội vận hành", 70, 1480, 400,
                new { channel = "email", to = OpsSampleEmail,
                      subject = "Kết quả kiểm tra khuyến mãi",
                      message = "{messageText} (Email mẫu của đội vận hành — hãy đổi thành địa chỉ thật của shop.)" }),
            Node("end", "end", "Kết thúc", 80, 1740, 260)
        ],
        Edges =
        [
            new() { From = "start", To = "cep" },
            new() { From = "cep", To = "block", Kind = "true" },
            new() { From = "cep", To = "stack", Kind = "false" },
            new() { From = "block", To = "end" },
            new() { From = "stack", To = "code" },
            new() { From = "code", To = "text", Kind = "true" },
            new() { From = "code", To = "end", Kind = "false" },
            new() { From = "text", To = "notify" },
            new() { From = "notify", To = "end" }
        ]
    };
}
