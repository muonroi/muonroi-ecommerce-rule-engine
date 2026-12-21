namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Single source of truth for Studio node types: Vietnamese label, purpose
/// group, description and config fields. Used by the Agent API manifest,
/// graph validation and the AI builder system prompt, so an external agent
/// (or the in-app AI) builds exactly what the engine/UI understand.
/// The browser palette mirrors these definitions in frontend/src/palette-config.js NODE_DEFS,
/// and GET /api/ui/contract (UiContractService) publishes them bilingual
/// (vi/en) with ports so FE/agent share this single source of truth.
/// </summary>
public static class NodeCatalog
{
    public sealed record ConfigField(
        string Key, string Type, bool Required, string Description,
        object? Default = null, string? Example = null, string[]? Options = null)
    {
        /// <summary>Vietnamese field label for generated forms (contract).</summary>
        public string LabelVi => ConfigMeta.TryGetValue(Key, out var m) ? m.LabelVi : Key;
        /// <summary>English field label for generated forms (contract).</summary>
        public string LabelEn => ConfigMeta.TryGetValue(Key, out var m) ? m.LabelEn : Key;
        /// <summary>English description; <see cref="Description"/> is Vietnamese.</summary>
        public string DescriptionEn => ConfigMeta.TryGetValue(Key, out var m) ? m.DescriptionEn : Description;
    }

    /// <summary>One canvas port. Kind is the edge kind it produces/accepts:
    /// "in" (input), "dependsOn" (normal output), "true"/"false" (branches).</summary>
    public sealed record PortDef(string Kind, string LabelVi, string LabelEn);

    public sealed record NodeDef(
        string Type, string LabelVi, string GroupVi, string DescriptionVi,
        ConfigField[] Config, string[] BranchKinds)
    {
        public string LabelEn => NodeEn.TryGetValue(Type, out var m) ? m.Label : LabelVi;
        public string GroupEn => GroupEnMap.TryGetValue(GroupVi, out string? g) ? g : GroupVi;
        public string DescriptionEn => NodeEn.TryGetValue(Type, out var m) ? m.Description : DescriptionVi;

        /// <summary>Input ports: trigger types start a workflow, so none;
        /// every other node takes one normal input. Mirrors frontend/src/palette-config.js
        /// TRIGGER_TYPES port rendering.</summary>
        public PortDef[] InputPorts => TriggerTypes.Contains(Type)
            ? []
            : [new PortDef("in", "Đầu vào", "Input")];

        /// <summary>Output ports: end/pdfOutput terminate (frontend/src/palette-config.js
        /// NO_OUTPUT_TYPES, even though pdfOutput lists dependsOn in
        /// BranchKinds for graph compat); condition/segment expose the
        /// Đúng/Sai branch ports; everything else one normal output.</summary>
        public PortDef[] OutputPorts =>
            NoOutputTypes.Contains(Type) ? []
            : BranchKinds.Contains("true") && BranchKinds.Contains("false")
                ? [new PortDef("true", "Đúng", "True"), new PortDef("false", "Sai", "False")]
            : BranchKinds.Contains("dependsOn")
                ? [new PortDef("dependsOn", "Tiếp theo", "Next")]
            : [];
    }

    private static ConfigField F(string key, string type, bool required, string desc,
        object? def = null, string? example = null, string[]? options = null) =>
        new(key, type, required, desc, def, example, options);

    private static readonly string[] Next = ["dependsOn"];
    private static readonly string[] Branches = ["true", "false"];

    public static readonly NodeDef[] All =
    [
        new("trigger", "Bắt đầu / Kích hoạt", "Bắt đầu",
            "Chạy khi dữ liệu thay đổi (CRUD), chạy tay, hoặc campaign bắt đầu.",
            [
                F("triggerKind", "string", true, "crud | manual | schedule", "crud", "crud",
                    ["crud", "manual", "schedule"]),
                F("entity", "string", false, "Loại dữ liệu khi triggerKind=crud", "products", "products",
                    ["products", "customers", "orders", "promotions"]),
                F("operation", "string", false, "Create | Update | Delete", "Create", "Create",
                    ["Create", "Update", "Delete"]),
                F("timing", "string", false, "Before (chặn/sửa được) | After (thông báo)", "Before", "Before",
                    ["Before", "After"])
            ], Next),
        new("webhook-trigger", "Nhận webhook", "Bắt đầu",
            "Hệ thống khác gửi JSON tới địa chỉ webhook riêng; các trường JSON thành dữ liệu đầu vào (facts). Xuất bản để nhận URL.",
            [
                F("secret", "string", false,
                    "Khoá bí mật tuỳ chọn; bên gửi phải kèm header X-Webhook-Secret", "", "khoa-bi-mat-123")
            ], Next),
        new("schedule-trigger", "Chạy theo lịch", "Bắt đầu",
            "Tự chạy theo lịch (giờ Việt Nam). Xuất bản để kích hoạt lịch.",
            [
                F("scheduleKind", "string", true, "everyMinutes | hourly | daily | weekly", "daily", "daily",
                    ["everyMinutes", "hourly", "daily", "weekly"]),
                F("everyMinutes", "number", false, "Số phút mỗi lần chạy (khi everyMinutes)", 30, "30"),
                F("time", "string", false, "Giờ chạy HH:mm (daily/weekly)", "09:00", "08:00"),
                F("weekday", "number", false, "Thứ trong tuần 0=Chủ nhật..6=thứ 7 (weekly)", 1, "1"),
                F("cron", "string", true, "Cron 5 trường phút giờ ngày tháng thứ, khớp với các lựa chọn trên",
                    "0 9 * * *", "0 8 * * *"),
                F("timezone", "string", false, "Múi giờ", "Asia/Bangkok", "Asia/Bangkok")
            ], Next),
        new("condition", "Điều kiện Đúng/Sai", "Kiểm tra & rẽ nhánh",
            "So sánh một trường dữ liệu; đi nhánh true nếu đúng, false nếu sai.",
            [
                F("field", "string", true, "Tên trường/fact cần so sánh", "total", "total"),
                F("operator", "string", true, "eq|ne|gt|gte|lt|lte|contains|in|isEmpty|notEmpty", "gte", "gte",
                    ["eq", "ne", "gt", "gte", "lt", "lte", "contains", "in", "isEmpty", "notEmpty"]),
                F("value", "string", false, "Giá trị so sánh (số hoặc chữ)", "100", "1000000")
            ], Branches),
        new("segment", "Chọn nhóm khách", "Kiểm tra & rẽ nhánh",
            "Giống điều kiện, dùng cho campaign (vd tier = vip).",
            [
                F("field", "string", true, "Trường khách hàng", "tier", "tier"),
                F("operator", "string", true, "eq|ne|gt|gte|lt|lte|contains|in", "eq", "eq"),
                F("value", "string", false, "Giá trị", "vip", "vip")
            ], Branches),
        new("validation", "Kiểm tra & chặn", "Kiểm tra & rẽ nhánh",
            "Nếu điều kiện đúng thì chặn lưu dữ liệu và báo lỗi cho người dùng.",
            [
                F("field", "string", true, "Trường cần kiểm tra", "price", "price"),
                F("operator", "string", true, "eq|ne|gt|gte|lt|lte|contains|in|isEmpty|notEmpty", "lte", "lte"),
                F("value", "string", false, "Giá trị so sánh", "0", "0"),
                F("message", "string", false, "Câu báo lỗi người dùng sẽ thấy",
                    "Giá phải lớn hơn 0.", "Giá sản phẩm phải lớn hơn 0.")
            ], Next),
        new("decisionTable", "Bảng quyết định", "Kiểm tra & rẽ nhánh",
            "Tra bảng quyết định FEEL (giảm giá/vận chuyển/thuế). Chạy đầy đủ trong quy trình tính giá.",
            [
                F("tableId", "string", false, "Mã bảng", "discount-pricing", "discount-pricing",
                    ["discount-pricing", "shipping-pricing", "tax-pricing"])
            ], Next),
        new("setField", "Đặt / biến đổi trường", "Xử lý dữ liệu",
            "Đặt một trường bằng công thức an toàn (số, tên trường, + - * / ngoặc) hoặc chữ trong nháy đơn.",
            [
                F("field", "string", true, "Trường cần đặt", "price", "price"),
                F("formula", "string", true, "Công thức, vd price * 1.05", "price * 1.05", "total * 0.9")
            ], Next),
        new("discount", "Mức giảm campaign", "Xử lý dữ liệu",
            "Mức giảm % cho campaign và giỏ hàng giả định để ước tính chi phí.",
            [
                F("percent", "number", false, "Giảm (%)", 15, "10"),
                F("assumedBasket", "number", false, "Giỏ hàng giả định", 200, "200")
            ], Next),
        new("http-request", "Gọi API bên ngoài (HTTP)", "Tích hợp",
            "Gọi REST API thật. URL/body/header chèn dữ liệu bằng {{tenTruong}}; khoá bí mật dùng {{env:TEN_BIEN}}. Kết quả vào httpStatus, httpBody, http_<trường>. Địa chỉ nội bộ bị chặn (SSRF).",
            [
                F("method", "string", true, "GET | POST | PUT | DELETE", "GET", "POST",
                    ["GET", "POST", "PUT", "DELETE"]),
                F("url", "string", true, "URL công khai http/https, chèn {{fact}} được", "",
                    "https://hooks.slack.com/services/XXX"),
                F("headers", "string", false, "Mỗi dòng một header 'Tên: giá trị'; bí mật: {{env:API_KEY}}",
                    "", "Authorization: Bearer {{env:SLACK_TOKEN}}"),
                F("body", "string", false, "Nội dung JSON gửi đi (POST/PUT), chèn {{fact}} được", "",
                    "{\"text\":\"Đơn mới {{name}}: {{total}}\"}"),
                F("timeoutSeconds", "number", false, "Chờ tối đa (giây, tối đa 30)", 15, "15"),
                F("retry", "number", false, "Số lần thử lại khi lỗi mạng/5xx (0-3)", 1, "1"),
                F("continueOnError", "boolean", false, "true = lỗi vẫn chạy tiếp (kết quả partial)", true, "true")
            ], Next),
        new("approval", "Cần duyệt", "Hành động",
            "Tạo yêu cầu duyệt trong hộp thư đi; bản ghi có status sẽ chuyển pending-approval.",
            [F("message", "string", false, "Nội dung yêu cầu duyệt", "Đơn cần duyệt", "Đơn lớn cần duyệt")], Next),
        new("createCoupon", "Tạo coupon", "Hành động",
            "Tạo mã giảm giá thật trong hệ thống.",
            [
                F("code", "string", false, "Mã coupon", "STUDIO10", "VIP10"),
                F("percent", "number", false, "Giảm (%)", 10, "10"),
                F("maxDiscount", "number", false, "Giảm tối đa", 100, "100")
            ], Next),
        new("notification", "Gửi thông báo", "Hành động",
            "Ghi thông báo vào hộp thư đi (demo không gửi email/SMS thật). Chèn dữ liệu bằng {tenTruong}.",
            [
                F("channel", "string", false, "email | sms | zalo", "email", "email",
                    ["email", "sms", "zalo"]),
                F("message", "string", false, "Nội dung, chèn {name} {total}…", "Xin chào {name}!",
                    "Đơn mới từ {name}: {total}")
            ], Next),
        new("generatePdf", "Tạo PDF", "Hành động",
            "Xếp hàng tạo PDF vào hộp thư đi; tải từ PDF Studio.",
            [
                F("documentType", "string", false, "invoice | quotation | decision-report", "invoice",
                    "invoice", ["invoice", "quotation", "decision-report"])
            ], Next),
        new("end", "Kết thúc", "Bắt đầu", "Điểm kết thúc quy trình.", [], []),
        // Pricing pipeline nodes (template Tính giá; compiled rules are locked in UI).
        new("cart", "Giỏ hàng", "Tính giá", "Điểm bắt đầu tính giá đơn hàng (rule hệ thống).", [], Next),
        new("stock", "Kiểm tra tồn kho", "Tính giá", "Hết hàng thì từ chối đơn (rule hệ thống).", [], Next),
        new("tier", "Hạng khách", "Tính giá", "Giảm theo hạng khách; tierOverride để giả lập hạng.",
            [F("tierOverride", "string", false, "standard|silver|gold|vip hoặc trống", "", "vip")], Next),
        new("generatedDiscount", "Giảm thân thiết/mùa vụ", "Tính giá",
            "Rule tự sinh trong engine (khoá, không sửa logic).", [], Next),
        new("coupon", "Coupon / Khuyến mãi", "Tính giá", "Áp mã giảm giá cho đơn.",
            [F("code", "string", false, "Mã coupon", "WELCOME10", "WELCOME10")], Next),
        new("customDiscount", "Giảm giá tùy chỉnh", "Tính giá", "Giảm thêm % hoặc số tiền cố định.",
            [
                F("mode", "string", false, "percent | fixed", "percent", "percent"),
                F("value", "number", false, "Mức giảm", 10, "10"),
                F("minSubtotal", "number", false, "Đơn tối thiểu", 0, "0"),
                F("requiredTier", "string", false, "Chỉ hạng khách này (trống = mọi hạng)", "", "vip")
            ], Next),
        new("shipping", "Vận chuyển", "Tính giá", "Miễn phí từ ngưỡng hoặc phí cố định.",
            [
                F("mode", "string", false, "threshold | flat", "threshold", "threshold"),
                F("freeShippingThreshold", "number", false, "Miễn phí khi đơn từ", 300, "300"),
                F("flatFee", "number", false, "Phí cố định", 0, "0")
            ], Next),
        new("tax", "Thuế", "Tính giá", "Thuế suất tùy chỉnh %; trống = theo quốc gia.",
            [F("taxRatePercent", "number", false, "Thuế suất %", null, "8")], Next),
        new("risk", "Rủi ro", "Tính giá", "Điểm rủi ro từ ngưỡng thì cần duyệt tay.",
            [F("reviewThreshold", "number", false, "Ngưỡng điểm cần duyệt", null, "60")], Next),
        new("final", "Tổng kết", "Tính giá", "Chốt tổng tiền và quyết định duyệt/từ chối (rule hệ thống).", [], Next),
        new("pdfOutput", "Xuất PDF", "Hành động", "Hoá đơn / báo giá / báo cáo quyết định.",
            [F("documentType", "string", false, "invoice | quotation | decision-report", "invoice", "invoice")], Next)
    ];

    public static NodeDef? Find(string type) =>
        All.FirstOrDefault(d => string.Equals(d.Type, type, StringComparison.OrdinalIgnoreCase));

    public static readonly string[] TriggerTypes = ["trigger", "webhook-trigger", "schedule-trigger", "cart"];

    /// <summary>Nodes with no output port in the designer (frontend NO_OUTPUT_TYPES).</summary>
    public static readonly string[] NoOutputTypes = ["end", "pdfOutput"];

    // ── English labels/descriptions (contract i18n; Vietnamese stays primary) ──
    private static readonly Dictionary<string, string> GroupEnMap = new()
    {
        ["Bắt đầu"] = "Start",
        ["Kiểm tra & rẽ nhánh"] = "Check & branch",
        ["Xử lý dữ liệu"] = "Process data",
        ["Tích hợp"] = "Integration",
        ["Hành động"] = "Actions",
        ["Tính giá"] = "Pricing"
    };

    private static readonly Dictionary<string, (string Label, string Description)> NodeEn = new()
    {
        ["trigger"] = ("Start / Trigger", "Runs when data changes (CRUD), manually, or when a campaign starts."),
        ["webhook-trigger"] = ("Receive webhook", "Another system POSTs JSON to a dedicated webhook URL; JSON fields become input facts. Publish to get the URL."),
        ["schedule-trigger"] = ("Run on schedule", "Runs automatically on a schedule (Vietnam time). Publish to activate the schedule."),
        ["condition"] = ("True/False condition", "Compares a data field; takes the true branch when it matches, false otherwise."),
        ["segment"] = ("Pick customer segment", "Like a condition, for campaigns (e.g. tier = vip)."),
        ["validation"] = ("Validate & block", "When the condition matches, blocks saving and shows an error to the user."),
        ["decisionTable"] = ("Decision table", "Looks up a FEEL decision table (discount/shipping/tax). Runs fully in the pricing pipeline."),
        ["setField"] = ("Set / transform field", "Sets a field with a safe formula (numbers, field names, + - * / parentheses) or a quoted string."),
        ["discount"] = ("Campaign discount", "Campaign discount % and an assumed basket to estimate cost."),
        ["http-request"] = ("Call external API (HTTP)", "Calls a real REST API. URL/body/headers insert data with {{field}}; secrets via {{env:NAME}}. Results land in httpStatus, httpBody, http_<field>. Internal addresses are blocked (SSRF)."),
        ["approval"] = ("Needs approval", "Creates an approval request in the outbox; records with a status move to pending-approval."),
        ["createCoupon"] = ("Create coupon", "Creates a real discount code in the system."),
        ["notification"] = ("Send notification", "Writes a notification to the outbox (demo sends no real email/SMS). Insert data with {field}."),
        ["generatePdf"] = ("Generate PDF", "Queues PDF generation into the outbox; download from PDF Studio."),
        ["end"] = ("End", "End point of the workflow."),
        ["cart"] = ("Cart", "Pricing start point for an order (system rule)."),
        ["stock"] = ("Check stock", "Rejects the order when out of stock (system rule)."),
        ["tier"] = ("Customer tier", "Discount by customer tier; tierOverride simulates a tier."),
        ["generatedDiscount"] = ("Loyalty/seasonal discount", "Rule generated inside the engine (locked, logic not editable)."),
        ["coupon"] = ("Coupon / Promotion", "Applies a discount code to the order."),
        ["customDiscount"] = ("Custom discount", "Extra discount as % or a fixed amount."),
        ["shipping"] = ("Shipping", "Free above a threshold or a flat fee."),
        ["tax"] = ("Tax", "Custom tax rate %; empty = by country."),
        ["risk"] = ("Risk", "Risk score at/above the threshold needs manual approval."),
        ["final"] = ("Finalize", "Closes the total and the approve/reject decision (system rule)."),
        ["pdfOutput"] = ("Export PDF", "Invoice / quotation / decision report.")
    };

    // Config field labels (vi/en) + English description, keyed by field key
    // (keys are shared across node types with the same meaning).
    private static readonly Dictionary<string, (string LabelVi, string LabelEn, string DescriptionEn)> ConfigMeta = new()
    {
        ["triggerKind"] = ("Loại kích hoạt", "Trigger kind", "crud | manual | schedule"),
        ["entity"] = ("Loại dữ liệu", "Entity", "Data type when triggerKind=crud"),
        ["operation"] = ("Thao tác", "Operation", "Create | Update | Delete"),
        ["timing"] = ("Thời điểm", "Timing", "Before (can block/edit) | After (notify)"),
        ["secret"] = ("Khoá bí mật", "Secret", "Optional secret; sender must send header X-Webhook-Secret"),
        ["scheduleKind"] = ("Kiểu lịch", "Schedule kind", "everyMinutes | hourly | daily | weekly"),
        ["everyMinutes"] = ("Mỗi bao nhiêu phút", "Every X minutes", "Minutes between runs (when everyMinutes)"),
        ["time"] = ("Giờ chạy", "Run time", "Run time HH:mm (daily/weekly)"),
        ["weekday"] = ("Thứ trong tuần", "Weekday", "Weekday 0=Sunday..6=Saturday (weekly)"),
        ["cron"] = ("Cron", "Cron", "5-field cron (minute hour day month weekday), matching the choices above"),
        ["timezone"] = ("Múi giờ", "Timezone", "Timezone"),
        ["field"] = ("Trường dữ liệu", "Field", "Field/fact name to compare or set"),
        ["operator"] = ("So sánh", "Operator", "eq|ne|gt|gte|lt|lte|contains|in|isEmpty|notEmpty"),
        ["value"] = ("Giá trị", "Value", "Comparison value (number or text) / discount amount"),
        ["message"] = ("Nội dung", "Message", "Message shown to the user / sent in the notification"),
        ["tableId"] = ("Bảng quyết định", "Decision table", "Table id"),
        ["formula"] = ("Công thức", "Formula", "Formula, e.g. price * 1.05"),
        ["percent"] = ("Giảm (%)", "Discount (%)", "Discount (%)"),
        ["assumedBasket"] = ("Giỏ hàng giả định", "Assumed basket", "Assumed basket value"),
        ["method"] = ("Cách gọi", "Method", "GET | POST | PUT | DELETE"),
        ["url"] = ("Địa chỉ API (URL)", "API URL", "Public http/https URL, {{fact}} insertion supported"),
        ["headers"] = ("Header", "Headers", "One header per line 'Name: value'; secrets via {{env:API_KEY}}"),
        ["body"] = ("Nội dung gửi đi", "Request body", "JSON body to send (POST/PUT), {{fact}} insertion supported"),
        ["timeoutSeconds"] = ("Chờ tối đa (giây)", "Timeout (seconds)", "Max wait (seconds, up to 30)"),
        ["retry"] = ("Thử lại (lần)", "Retries", "Retries on network error/5xx (0-3)"),
        ["continueOnError"] = ("Tiếp tục khi lỗi", "Continue on error", "true = keep running on error (partial result)"),
        ["code"] = ("Mã coupon", "Coupon code", "Coupon code"),
        ["maxDiscount"] = ("Giảm tối đa", "Max discount", "Maximum discount amount"),
        ["channel"] = ("Kênh", "Channel", "email | sms | zalo"),
        ["documentType"] = ("Loại PDF", "Document type", "invoice | quotation | decision-report"),
        ["tierOverride"] = ("Coi khách như hạng", "Tier override", "standard|silver|gold|vip or empty"),
        ["mode"] = ("Kiểu", "Mode", "percent | fixed (discount) or threshold | flat (shipping)"),
        ["minSubtotal"] = ("Đơn tối thiểu", "Minimum subtotal", "Minimum order value"),
        ["requiredTier"] = ("Chỉ hạng khách", "Required tier", "Only this customer tier (empty = all tiers)"),
        ["freeShippingThreshold"] = ("Miễn phí khi đơn từ", "Free-shipping threshold", "Free shipping for orders from this amount"),
        ["flatFee"] = ("Phí cố định", "Flat fee", "Flat fee"),
        ["taxRatePercent"] = ("Thuế suất %", "Tax rate %", "Tax rate % (empty = by country)"),
        ["reviewThreshold"] = ("Ngưỡng cần duyệt", "Review threshold", "Risk score threshold needing approval")
    };
}
