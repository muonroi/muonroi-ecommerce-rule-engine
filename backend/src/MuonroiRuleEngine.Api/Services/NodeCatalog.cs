namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Single source of truth for Studio node types: Vietnamese label, purpose
/// group, description and config fields. Used by the Agent API manifest,
/// graph validation and the AI builder system prompt, so an external agent
/// (or the in-app AI) builds exactly what the engine/UI understand.
/// GET /api/ui/contract (UiContractService) publishes them bilingual
/// (vi/en) with ports so FE/agent share this single source of truth.
///
/// Enum config fields carry labeled options ({value, label vi/en}): the
/// stored value stays the technical code, the UI shows the friendly label.
/// Descriptions are plain sentences — never raw "a|b|c" code lists.
/// </summary>
public static class NodeCatalog
{
    /// <summary>One enum choice: technical value + friendly bilingual label.</summary>
    public sealed record OptionDef(string Value, string LabelVi, string LabelEn);

    /// <summary>Expression-picker metadata for a config field: how fact
    /// references are written (format) and which operator chips to offer.</summary>
    public sealed record ExpressionDef(string Format, string[] Operators);

    public sealed record ConfigField(
        string Key, string Type, bool Required, string Description,
        object? Default = null, string? Example = null, OptionDef[]? Options = null,
        string? OptionsSource = null, ExpressionDef? Expression = null, bool Secret = false)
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
        /// every other node takes one normal input.</summary>
        public PortDef[] InputPorts => TriggerTypes.Contains(Type)
            ? []
            : [new PortDef("in", "Đầu vào", "Input")];

        /// <summary>Output ports: end/pdfOutput terminate; condition/segment
        /// expose the Đúng/Sai branch ports; everything else one output.</summary>
        public PortDef[] OutputPorts =>
            NoOutputTypes.Contains(Type) ? []
            : BranchKinds.Select(kind => kind switch
            {
                "true" => new PortDef("true", "Đúng", "True"),
                "false" => new PortDef("false", "Sai", "False"),
                "each" => new PortDef("each", "Mỗi mục", "Each item"),
                "done" => new PortDef("done", "Xong vòng lặp", "After loop"),
                _ => new PortDef(kind, "Tiếp theo", "Next")
            }).ToArray();
    }

    private static ConfigField F(string key, string type, bool required, string desc,
        object? def = null, string? example = null, OptionDef[]? options = null,
        string? optionsSource = null, ExpressionDef? expression = null, bool secret = false) =>
        new(key, type, required, desc, def, example, options, optionsSource, expression, secret);

    private static OptionDef O(string value, string labelVi, string labelEn) =>
        new(value, labelVi, labelEn);

    private static readonly string[] Next = ["dependsOn"];
    private static readonly string[] Branches = ["true", "false"];
    private static readonly string[] LoopPorts = ["each", "done"];

    // Expression formats the engine understands (see DynamicWorkflowEngine).
    private static readonly ExpressionDef FactFormula =
        new("fact", [" + ", " - ", " * ", " / ", "(", ")"]);
    private static readonly ExpressionDef DoubleBraceFact = new("{{fact}}", []);
    private static readonly ExpressionDef SingleBraceFact = new("{fact}", []);

    private static OptionDef[] OperatorOptions(bool includeEmptyChecks) =>
    [
        O("eq", "Bằng", "Equals"),
        O("ne", "Khác", "Not equals"),
        O("gt", "Lớn hơn", "Greater than"),
        O("gte", "Lớn hơn hoặc bằng", "Greater than or equal"),
        O("lt", "Nhỏ hơn", "Less than"),
        O("lte", "Nhỏ hơn hoặc bằng", "Less than or equal"),
        O("contains", "Chứa", "Contains"),
        O("in", "Nằm trong danh sách", "In list"),
        .. includeEmptyChecks
            ? new[]
            {
                O("isEmpty", "Trống", "Is empty"),
                O("notEmpty", "Không trống", "Is not empty")
            }
            : []
    ];

    private static readonly OptionDef[] TierOptions =
    [
        O("standard", "Khách thường", "Standard"),
        O("silver", "Hạng Bạc", "Silver"),
        O("gold", "Hạng Vàng", "Gold"),
        O("vip", "Khách VIP", "VIP")
    ];

    private static readonly OptionDef[] DocumentTypeOptions =
    [
        O("invoice", "Hoá đơn", "Invoice"),
        O("quotation", "Báo giá", "Quotation"),
        O("decision-report", "Báo cáo quyết định", "Decision report")
    ];

    public static readonly NodeDef[] All =
    [
        new("trigger", "Bắt đầu / Kích hoạt", "Bắt đầu",
            "Chạy khi dữ liệu thay đổi (CRUD), chạy tay, hoặc campaign bắt đầu.",
            [
                F("triggerKind", "string", true, "Quy trình bắt đầu khi nào?", "crud", "crud",
                    [
                        O("crud", "Khi dữ liệu thay đổi", "When data changes"),
                        O("manual", "Chạy tay", "Run manually"),
                        O("schedule", "Theo lịch / campaign", "On schedule / campaign")
                    ]),
                F("entity", "string", false, "Loại dữ liệu sẽ kích hoạt quy trình.", "products", "products",
                    [
                        O("products", "Sản phẩm", "Products"),
                        O("customers", "Khách hàng", "Customers"),
                        O("orders", "Đơn hàng", "Orders"),
                        O("promotions", "Khuyến mãi", "Promotions")
                    ]),
                F("operation", "string", false, "Thao tác dữ liệu nào sẽ kích hoạt quy trình?", "Create", "Create",
                    [
                        O("Create", "Khi tạo mới", "On create"),
                        O("Update", "Khi cập nhật", "On update"),
                        O("Delete", "Khi xoá", "On delete")
                    ]),
                F("timing", "string", false,
                    "Chạy trước khi lưu để chặn/sửa dữ liệu, hoặc sau khi lưu để thông báo.",
                    "Before", "Before",
                    [
                        O("Before", "Trước khi lưu (chặn/sửa được)", "Before saving (can block/edit)"),
                        O("After", "Sau khi lưu (thông báo)", "After saving (notify)")
                    ])
            ], Next),
        new("webhook-trigger", "Đơn/dữ liệu mới hoặc webhook", "Bắt đầu",
            "Quy trình bắt đầu khi có dữ liệu mới trong mục Dữ liệu (tạo tay hoặc nhập Excel/CSV), " +
            "khi hệ thống khác gửi JSON tới địa chỉ webhook riêng, hoặc cả hai — chọn ở “Nguồn kích hoạt”. " +
            "Xuất bản để kích hoạt.",
            [
                F("triggerSource", "string", false,
                    "Quy trình bắt đầu từ đâu? Đơn/dữ liệu mới trong Dữ liệu, webhook từ hệ thống khác, hoặc cả hai.",
                    "webhook", "both",
                    [
                        O("data", "Khi có đơn mới trong Dữ liệu", "When a new order appears in Data"),
                        O("webhook", "Khi hệ thống khác gửi webhook", "When another system sends a webhook"),
                        O("both", "Cả hai: đơn mới trong Dữ liệu và webhook",
                            "Both: new orders in Data and webhooks")
                    ]),
                F("dataEntity", "string", false,
                    "Loại dữ liệu mới nào sẽ kích hoạt quy trình (khi nguồn kích hoạt gồm Dữ liệu)? " +
                    "Chỉ bản ghi tạo mới mới chạy; nhập lại/cập nhật bản ghi cũ không chạy lại.",
                    "orders", "orders",
                    [
                        O("orders", "Đơn hàng", "Orders"),
                        O("products", "Sản phẩm", "Products"),
                        O("customers", "Khách hàng", "Customers")
                    ]),
                F("secret", "string", false,
                    "Khoá bí mật tuỳ chọn để chỉ hệ thống của bạn mới gọi được webhook này. " +
                    "Bên gửi phải kèm header X-Webhook-Secret với đúng khoá này, ví dụ " +
                    "X-Webhook-Secret: <khoá-bí-mật-của-bạn>. Hãy bấm nút Tạo khoá ngẫu nhiên " +
                    "(khoá dài ít nhất 24 ký tự) và không chia sẻ công khai. " +
                    "Cách an toàn hơn là ký HMAC (X-Muonroi-Signature + X-Muonroi-Timestamp) — " +
                    "xem hướng dẫn trong panel bước này. Để trống nếu không cần khoá. " +
                    "Sau khi lưu, khoá không hiện lại nữa (chỉ thấy dấu ••••).",
                    "", null, secret: true)
            ], Next),
        new("schedule-trigger", "Chạy theo lịch", "Bắt đầu",
            "Tự chạy theo lịch (giờ Việt Nam). Xuất bản để kích hoạt lịch.",
            [
                F("scheduleKind", "string", true, "Lịch chạy lặp lại theo kiểu nào?", "daily", "daily",
                    [
                        O("everyMinutes", "Mỗi X phút", "Every X minutes"),
                        O("hourly", "Mỗi giờ", "Hourly"),
                        O("daily", "Mỗi ngày", "Daily"),
                        O("weekly", "Mỗi tuần", "Weekly")
                    ]),
                F("everyMinutes", "number", false, "Số phút giữa hai lượt chạy (khi chọn Mỗi X phút).", 30, "30"),
                F("time", "string", false, "Giờ chạy trong ngày, dạng HH:mm (khi chạy mỗi ngày/mỗi tuần).", "09:00", "08:00"),
                F("weekday", "string", false, "Ngày trong tuần sẽ chạy (khi chạy mỗi tuần).", "1", "1",
                    [
                        O("0", "Chủ nhật", "Sunday"),
                        O("1", "Thứ hai", "Monday"),
                        O("2", "Thứ ba", "Tuesday"),
                        O("3", "Thứ tư", "Wednesday"),
                        O("4", "Thứ năm", "Thursday"),
                        O("5", "Thứ sáu", "Friday"),
                        O("6", "Thứ bảy", "Saturday")
                    ]),
                F("cron", "string", true,
                    "Lịch dạng cron 5 trường (phút giờ ngày tháng thứ), tự khớp với các lựa chọn trên.",
                    "0 9 * * *", "0 8 * * *"),
                F("timezone", "string", false, "Múi giờ áp dụng cho lịch chạy.", "Asia/Bangkok", "Asia/Bangkok")
            ], Next),
        new("condition", "Điều kiện Đúng/Sai", "Kiểm tra & rẽ nhánh",
            "So sánh một trường dữ liệu; đi nhánh Đúng nếu khớp, nhánh Sai nếu không.",
            [
                F("field", "string", true, "Tên trường dữ liệu cần so sánh.", "total", "total"),
                F("operator", "string", true, "Cách so sánh giá trị của trường với giá trị bạn nhập.", "gte", "gte",
                    OperatorOptions(includeEmptyChecks: true)),
                F("value", "string", false,
                    "Giá trị để so sánh (số hoặc chữ). Có thể chèn dữ liệu khác bằng {{tenTruong}}.",
                    "100", "1000000", expression: DoubleBraceFact)
            ], Branches),
        new("segment", "Chọn nhóm khách", "Kiểm tra & rẽ nhánh",
            "Giống điều kiện, dùng cho campaign (ví dụ chỉ khách VIP).",
            [
                F("field", "string", true, "Trường khách hàng cần xét.", "tier", "tier"),
                F("operator", "string", true, "Cách so sánh giá trị của trường với giá trị bạn nhập.", "eq", "eq",
                    OperatorOptions(includeEmptyChecks: false)),
                F("value", "string", false,
                    "Giá trị để so sánh. Có thể chèn dữ liệu khác bằng {{tenTruong}}.",
                    "vip", "vip", expression: DoubleBraceFact)
            ], Branches),
        new("validation", "Kiểm tra & chặn", "Kiểm tra & rẽ nhánh",
            "Nếu điều kiện đúng thì chặn lưu dữ liệu và báo lỗi cho người dùng.",
            [
                F("field", "string", true, "Trường dữ liệu cần kiểm tra.", "price", "price"),
                F("operator", "string", true, "Cách so sánh giá trị của trường với giá trị bạn nhập.", "lte", "lte",
                    OperatorOptions(includeEmptyChecks: true)),
                F("value", "string", false,
                    "Giá trị để so sánh. Có thể chèn dữ liệu khác bằng {{tenTruong}}.",
                    "0", "0", expression: DoubleBraceFact),
                F("message", "string", false, "Câu báo lỗi người dùng sẽ thấy khi bị chặn.",
                    "Giá phải lớn hơn 0.", "Giá sản phẩm phải lớn hơn 0.")
            ], Next),
        new("decisionTable", "Bảng quyết định", "Kiểm tra & rẽ nhánh",
            "Tra bảng quyết định thật (giảm giá/vận chuyển/thuế...) bằng dữ liệu hiện tại; " +
            "kết quả của bảng ghi vào dữ liệu để các bước sau dùng tiếp.",
            [
                F("tableId", "string", true, "Bảng quyết định sẽ tra cứu.",
                    "discount-pricing", "discount-pricing", optionsSource: "decisionTables"),
                F("inputMapping", "text", false,
                    "Ghép cột của bảng với trường dữ liệu, mỗi dòng một cặp dạng cotBang=truongDuLieu " +
                    "(ví dụ subtotal=total). Để trống nếu tên cột trùng tên trường dữ liệu.",
                    "", "tier=tier\nsubtotal=total"),
                F("hitPolicy", "string", false,
                    "Khi nhiều dòng cùng khớp thì lấy kết quả thế nào? Để trống để dùng chính sách của bảng.",
                    "", "",
                    [
                        O("", "Theo chính sách của bảng", "Use the table policy"),
                        O("First", "Dòng khớp đầu tiên", "First matching row"),
                        O("Unique", "Duy nhất một dòng (nhiều dòng là lỗi)", "Exactly one row (more is an error)"),
                        O("Collect", "Gom mọi dòng khớp", "Collect all matching rows"),
                        O("Priority", "Ưu tiên cao nhất (dòng trên thắng)", "Highest priority (top row wins)"),
                        O("OutputOrder", "Gom theo thứ tự dòng", "Collect in row order"),
                        O("CollectSum", "Cộng dồn các dòng khớp", "Sum matching rows"),
                        O("CollectMin", "Nhỏ nhất trong các dòng khớp", "Minimum of matching rows"),
                        O("CollectMax", "Lớn nhất trong các dòng khớp", "Maximum of matching rows"),
                        O("CollectCount", "Đếm số dòng khớp", "Count matching rows")
                    ])
            ], Next),
        new("code", "Mã JavaScript (sandbox)", "Luồng nâng cao",
            "Chạy biểu thức JavaScript trong hộp cát an toàn (Jint) trên dữ liệu hiện tại; " +
            "kết quả đúng/sai rẽ nhánh Đúng/Sai. Không truy cập được hệ thống bên ngoài.",
            [
                F("expression", "text", true,
                    "Biểu thức JavaScript dùng tên trường dữ liệu, ví dụ total > 100 && tier === 'vip'.",
                    "total > 100", "total >= 500 && couponCount <= 2"),
                F("outputFields", "text", false,
                    "Trường ghi thêm khi kết quả Đúng, mỗi dòng dạng tenTruong=bieuThucJS (ví dụ fee = total * 0.02).",
                    "", "packingFee=total * 0.02")
            ], Branches),
        new("feel", "Điều kiện FEEL", "Luồng nâng cao",
            "Điều kiện dạng FEEL (chuẩn DMN) trên dữ liệu hiện tại; rẽ nhánh Đúng/Sai. " +
            "Ví dụ: total >= 100 and tier = \"vip\".",
            [
                F("expression", "text", true,
                    "Biểu thức FEEL dùng tên trường dữ liệu, ví dụ subtotal >= 500 and tier = \"gold\".",
                    "total >= 100", "subtotal >= 500 and tier = \"gold\""),
                F("outputFields", "text", false,
                    "Trường ghi thêm khi kết quả Đúng, mỗi dòng dạng tenTruong=giaTriFEEL.",
                    "", "discountRate=0.05")
            ], Branches),
        new("liquid", "Mẫu Liquid (văn bản)", "Xử lý dữ liệu",
            "Dựng văn bản từ mẫu Liquid/Scriban và dữ liệu hiện tại, ghi vào một trường " +
            "để bước sau dùng (ví dụ nội dung thông báo).",
            [
                F("template", "text", true,
                    "Mẫu văn bản, chèn dữ liệu bằng {{ tentruong }} (tên trường viết thường toàn bộ, ví dụ finalDiscount thành {{ finaldiscount }}). Ví dụ: Xin chào {{ name }}, đơn của bạn là {{ total }}.",
                    "Xin chào {{ name }}, tổng đơn {{ total }}.",
                    "Khách {{ name }} ({{ tier }}) — tổng {{ total }}"),
                F("outputField", "string", false,
                    "Trường chứa văn bản đã dựng.",
                    "liquidOutput", "messageText")
            ], Next),
        new("cepCheck", "Chống lạm dụng (CEP)", "Kiểm tra & rẽ nhánh",
            "Theo dõi tần suất theo thời gian thực (CEP): khách thử coupon hoặc đặt đơn " +
            "quá nhiều lần trong ít phút sẽ đi nhánh Đúng (cảnh báo) để chặn/duyệt tay.",
            [
                F("cepKind", "string", true, "Theo dõi hành vi nào?",
                    "coupon", "coupon",
                    [
                        O("coupon", "Thử coupon (≥5 lần / 10 phút)", "Coupon attempts (5+ in 10 min)"),
                        O("order", "Đặt đơn (≥8 đơn / 5 phút)", "Orders (8+ in 5 min)")
                    ]),
                F("customerField", "string", false,
                    "Trường chứa mã khách hàng để theo dõi.",
                    "customerId", "customerId")
            ], Branches),
        new("setField", "Đặt / biến đổi trường", "Xử lý dữ liệu",
            "Đặt một trường bằng công thức an toàn (số, tên trường, cộng trừ nhân chia và ngoặc) hoặc chữ trong nháy đơn.",
            [
                F("field", "string", true, "Trường dữ liệu cần đặt giá trị.", "price", "price"),
                F("formula", "string", true,
                    "Công thức tính từ các trường dữ liệu khác, ví dụ price * 1.05.",
                    "price * 1.05", "total * 0.9", expression: FactFormula)
            ], Next),
        new("discount", "Mức giảm campaign", "Xử lý dữ liệu",
            "Mức giảm phần trăm cho campaign và giỏ hàng giả định để ước tính chi phí.",
            [
                F("percent", "number", false, "Mức giảm theo phần trăm.", 15, "10"),
                F("assumedBasket", "number", false, "Giá trị giỏ hàng giả định để ước tính (VNĐ).", 500000, "500000")
            ], Next),
        new("http-request", "Gọi API bên ngoài (HTTP)", "Tích hợp",
            "Gọi REST API thật. Địa chỉ, header và nội dung gửi đi chèn dữ liệu bằng {{tenTruong}}; " +
            "khoá bí mật chọn từ mục Kết nối & khoá (vault) hoặc dùng {{env:TEN_BIEN}}. " +
            "Kết quả vào httpStatus, httpBody và http_<trường>. Địa chỉ nội bộ bị chặn để bảo vệ hệ thống.",
            [
                F("credentialId", "string", false,
                    "Khoá kết nối (header API) đã lưu trong mục Kết nối & khoá; máy chủ tự gắn header " +
                    "khi gọi, khoá không hiện trong quy trình hay lịch sử chạy. Để trống nếu API không cần khoá.",
                    "", "", optionsSource: "httpCredentials"),
                F("method", "string", true, "Cách gọi API: lấy dữ liệu, gửi mới, cập nhật hay xoá.", "GET", "POST",
                    [
                        O("GET", "Lấy dữ liệu (GET)", "Fetch data (GET)"),
                        O("POST", "Gửi dữ liệu mới (POST)", "Send new data (POST)"),
                        O("PUT", "Cập nhật dữ liệu (PUT)", "Update data (PUT)"),
                        O("DELETE", "Xoá dữ liệu (DELETE)", "Delete data (DELETE)")
                    ]),
                F("url", "string", true,
                    "Địa chỉ API công khai (bắt đầu bằng https://). Chèn dữ liệu bằng {{tenTruong}}.",
                    "", "https://hooks.slack.com/services/XXX", expression: DoubleBraceFact),
                F("headers", "string", false,
                    "Mỗi dòng một header dạng Tên: giá trị. Khoá bí mật dùng {{env:TEN_BIEN}}.",
                    "", "Authorization: Bearer {{env:SLACK_TOKEN}}", expression: DoubleBraceFact),
                F("body", "string", false,
                    "Nội dung JSON gửi đi khi gửi mới/cập nhật. Chèn dữ liệu bằng {{tenTruong}}.",
                    "", "{\"text\":\"Đơn mới {{name}}: {{total}}\"}", expression: DoubleBraceFact),
                F("timeoutSeconds", "number", false, "Thời gian chờ tối đa, tính bằng giây (tối đa 30).", 15, "15"),
                F("retry", "number", false, "Số lần thử lại khi lỗi mạng hoặc máy chủ lỗi (0 đến 3).", 1, "1"),
                F("continueOnError", "boolean", false,
                    "Bật để quy trình vẫn chạy tiếp khi gọi API lỗi.", true, "true")
            ], Next),
        new("approval", "Cần duyệt", "Hành động",
            "Tạo yêu cầu duyệt trong hộp thư đi; bản ghi có trạng thái sẽ chuyển sang chờ duyệt.",
            [
                F("message", "string", false,
                    "Nội dung yêu cầu duyệt. Chèn dữ liệu bằng {tenTruong}, ví dụ {name} và {total}.",
                    "Đơn cần duyệt", "Đơn của {name} trị giá {total} cần duyệt",
                    expression: SingleBraceFact)
            ], Next),
        new("createCoupon", "Tạo coupon", "Hành động",
            "Tạo mã giảm giá thật trong hệ thống.",
            [
                F("code", "string", false, "Mã coupon khách sẽ nhập khi mua hàng.", "STUDIO10", "VIP10"),
                F("percent", "number", false, "Mức giảm theo phần trăm.", 10, "10"),
                F("maxDiscount", "number", false, "Số tiền giảm tối đa cho một đơn (VNĐ).", 100000, "100000")
            ], Next),
        new("notification", "Gửi thông báo", "Hành động",
            "Gửi thật qua Gmail (SMTP), Slack, Telegram hoặc Zalo OA khi đã có khoá kết nối " +
            "ở mục Kết nối & khoá (nơi duy nhất lưu khoá); chưa có khoá thì ghi vào hộp thư đi " +
            "và nói rõ chưa gửi thật. " +
            "Chèn dữ liệu bằng {tenTruong}.",
            [
                F("channel", "string", false, "Kênh gửi thông báo.", "email", "email",
                    [
                        O("email", "Gmail (SMTP)", "Gmail (SMTP)"),
                        O("slack", "Slack", "Slack"),
                        O("telegram", "Telegram", "Telegram"),
                        O("zalo", "Zalo OA", "Zalo OA"),
                        O("sms", "Tin nhắn SMS (hộp thư đi)", "SMS (outbox)")
                    ]),
                F("smtpCredentialId", "string", false,
                    "Khoá Gmail (SMTP) sẽ dùng để gửi thật (tạo ở mục Kết nối & khoá). Để trống để tự dùng khoá Gmail (SMTP) đầu tiên của shop; " +
                    "shop chưa có khoá nào thì thông báo ghi vào hộp thư đi và nói rõ chưa gửi thật.",
                    "", "", optionsSource: "smtpCredentials"),
                F("slackCredentialId", "string", false,
                    "Khoá Slack webhook sẽ dùng để gửi thật (tạo ở mục Kết nối & khoá). Để trống để tự dùng khoá Slack đầu tiên của shop; " +
                    "shop chưa có khoá Slack nào thì thông báo ghi vào hộp thư đi và nói rõ chưa gửi thật.",
                    "", "", optionsSource: "slackCredentials"),
                F("to", "string", false,
                    "Địa chỉ email người nhận. Thông báo nội bộ hãy điền email đội vận hành của shop; " +
                    "gửi cho khách thì điền {email}. Để trống sẽ lấy trường email trong dữ liệu (của khách). " +
                    "Chèn dữ liệu bằng {tenTruong}.",
                    "", "doi-van-hanh@cuahang.example", expression: SingleBraceFact),
                F("subject", "string", false,
                    "Tiêu đề email. Chèn dữ liệu bằng {tenTruong}.",
                    "Thông báo từ Muonroi Studio", "Đơn mới từ {name}",
                    expression: SingleBraceFact),
                F("message", "string", false,
                    "Nội dung thông báo. Chèn dữ liệu bằng {tenTruong}, ví dụ {name} và {total}.",
                    "Xin chào {name}!", "Đơn mới từ {name}: {total}",
                    expression: SingleBraceFact)
            ], Next),
        new("generatePdf", "Tạo PDF", "Hành động",
            "Tạo file PDF thật từ dữ liệu hiện tại theo mẫu đã chọn; " +
            "chạy thật sẽ có liên kết tải file, chạy thử chỉ xem trước dung lượng.",
            [
                F("templateId", "string", false,
                    "Mẫu PDF sẽ dùng. Để trống để dùng mẫu mặc định theo loại PDF.",
                    "", "", optionsSource: "pdfTemplates"),
                F("documentType", "string", false, "Loại tài liệu PDF sẽ tạo.", "invoice",
                    "invoice", DocumentTypeOptions)
            ], Next),
        new("loop", "Lặp qua danh sách", "Luồng nâng cao",
            "Lặp qua từng mục của một danh sách (ví dụ danh sách sản phẩm từ API). " +
            "Nối cổng “Mỗi mục” tới các bước xử lý từng mục, cổng “Xong vòng lặp” tới bước tiếp theo. " +
            "Trong vòng lặp dùng dữ liệu mục hiện tại và số thứ tự vòng.",
            [
                F("sourceFact", "string", true,
                    "Trường dữ liệu chứa danh sách sẽ lặp (danh sách JSON, ví dụ kết quả API hoặc dữ liệu mẫu dạng [1,2,3]).",
                    "items", "items"),
                F("itemFact", "string", false,
                    "Tên dữ liệu chứa mục hiện tại trong mỗi vòng lặp.", "item", "item"),
                F("indexFact", "string", false,
                    "Tên dữ liệu chứa số thứ tự vòng lặp (bắt đầu từ 1).", "index", "index"),
                F("collectFact", "string", false,
                    "Trường sẽ gom lại sau mỗi vòng (ví dụ lineTotal). Để trống nếu chỉ cần chạy các bước trong vòng.",
                    "", "lineTotal"),
                F("resultFact", "string", false,
                    "Tên dữ liệu chứa danh sách kết quả đã gom sau vòng lặp.", "loopResults", "loopResults"),
                F("maxIterations", "number", false,
                    "Số vòng lặp tối đa để tránh chạy vô hạn (1 đến 100).", 50, "50"),
                F("onItemError", "string", false,
                    "Khi một mục xử lý bị lỗi thì dừng vòng lặp hay bỏ qua mục đó và chạy tiếp?",
                    "stop", "stop",
                    [
                        O("stop", "Dừng vòng lặp khi có lỗi", "Stop the loop on error"),
                        O("continue", "Bỏ qua mục lỗi, chạy tiếp", "Skip the failed item and continue")
                    ])
            ], LoopPorts),
        new("merge", "Gộp nhánh (chờ hội tụ)", "Luồng nâng cao",
            "Điểm hội tụ: các nhánh song song (một bước nối ra nhiều đường) hoặc hai nhánh Đúng/Sai " +
            "cùng nối vào đây; quy trình chờ các nhánh chạy xong, gộp dữ liệu rồi mới đi tiếp.",
            [
                F("mergePolicy", "string", false,
                    "Khi hai nhánh cùng đặt một trường dữ liệu, lấy giá trị của nhánh nào?",
                    "lastWins", "lastWins",
                    [
                        O("lastWins", "Nhánh chạy sau ghi đè", "Later branch wins"),
                        O("firstWins", "Giữ giá trị nhánh đầu tiên", "First branch wins")
                    ]),
                F("onBranchError", "string", false,
                    "Khi một nhánh bị lỗi, quy trình dừng hay vẫn gộp các nhánh còn lại và đi tiếp?",
                    "continue", "continue",
                    [
                        O("continue", "Vẫn đi tiếp với nhánh còn lại", "Continue with the other branches"),
                        O("fail", "Dừng quy trình khi có nhánh lỗi", "Stop the workflow on branch error")
                    ])
            ], Next),
        new("subWorkflow", "Gọi quy trình con", "Luồng nâng cao",
            "Chạy một quy trình đã xuất bản khác của cùng shop như một bước. " +
            "Ghép dữ liệu đầu vào/đầu ra bằng từng dòng dạng tenMoi=tenCu; để trống là dùng chung toàn bộ dữ liệu. " +
            "Quy trình con không được gọi vòng lại chính nó.",
            [
                F("workflowId", "string", true,
                    "Quy trình đã xuất bản sẽ được gọi. Xuất bản quy trình con trước rồi chọn tại đây.",
                    "", "", optionsSource: "publishedWorkflows"),
                F("inputMapping", "text", false,
                    "Dữ liệu đưa vào quy trình con, mỗi dòng một cặp dạng tenTrongQuyTrinhCon=tenHienTai " +
                    "(ví dụ subtotal=total). Để trống để đưa toàn bộ dữ liệu hiện tại.",
                    "", "subtotal=total"),
                F("outputMapping", "text", false,
                    "Kết quả lấy về từ quy trình con, mỗi dòng một cặp dạng tenHienTai=tenTrongQuyTrinhCon " +
                    "(ví dụ finalTotal=total). Để trống để lấy toàn bộ kết quả của quy trình con.",
                    "", "finalTotal=total"),
                F("onChildError", "string", false,
                    "Khi quy trình con bị lỗi hoặc từ chối dữ liệu, quy trình chính dừng hay chạy tiếp?",
                    "stop", "stop",
                    [
                        O("stop", "Dừng quy trình chính", "Stop the main workflow"),
                        O("continue", "Vẫn chạy tiếp bước sau", "Continue with the next step")
                    ])
            ], Next),
        new("end", "Kết thúc", "Bắt đầu", "Điểm kết thúc quy trình.", [], []),
        // Pricing pipeline nodes (template Tính giá; compiled rules are locked in UI).
        new("cart", "Giỏ hàng", "Tính giá", "Điểm bắt đầu tính giá đơn hàng (rule hệ thống).", [], Next),
        new("stock", "Kiểm tra tồn kho", "Tính giá", "Hết hàng thì từ chối đơn (rule hệ thống).", [], Next),
        new("tier", "Hạng khách", "Tính giá", "Giảm theo hạng khách; có thể giả lập một hạng khác để xem thử.",
            [
                F("tierOverride", "string", false,
                    "Coi khách như hạng này khi tính thử. Để trống để dùng hạng thật của khách.",
                    "", "vip",
                    [O("", "Theo hạng thật của khách", "Customer's actual tier"), .. TierOptions])
            ], Next),
        new("generatedDiscount", "Giảm thân thiết/mùa vụ", "Tính giá",
            "Rule tự sinh trong engine (khoá, không sửa logic).", [], Next),
        new("coupon", "Coupon / Khuyến mãi", "Tính giá", "Áp mã giảm giá cho đơn.",
            [F("code", "string", false, "Mã coupon sẽ áp cho đơn.", "WELCOME10", "WELCOME10")], Next),
        new("customDiscount", "Giảm giá tùy chỉnh", "Tính giá", "Giảm thêm theo phần trăm hoặc số tiền cố định.",
            [
                F("mode", "string", false, "Giảm theo phần trăm hay số tiền cố định?", "percent", "percent",
                    [
                        O("percent", "Giảm theo phần trăm", "Percentage off"),
                        O("fixed", "Giảm số tiền cố định", "Fixed amount off")
                    ]),
                F("value", "number", false, "Mức giảm (phần trăm hoặc số tiền, tuỳ kiểu giảm).", 10, "10"),
                F("minSubtotal", "number", false, "Giá trị đơn tối thiểu để được giảm.", 0, "0"),
                F("requiredTier", "string", false,
                    "Chỉ áp dụng cho hạng khách này. Để trống để áp cho mọi hạng.",
                    "", "vip",
                    [O("", "Mọi hạng khách", "All customer tiers"), .. TierOptions])
            ], Next),
        new("shipping", "Vận chuyển", "Tính giá", "Miễn phí từ ngưỡng đơn hoặc phí cố định.",
            [
                F("mode", "string", false, "Tính phí vận chuyển theo cách nào?", "threshold", "threshold",
                    [
                        O("threshold", "Miễn phí khi đơn đạt ngưỡng", "Free above an order threshold"),
                        O("flat", "Phí cố định mọi đơn", "Flat fee for every order")
                    ]),
                F("freeShippingThreshold", "number", false, "Miễn phí vận chuyển khi đơn từ mức này (VNĐ).", 300000, "300000"),
                F("flatFee", "number", false, "Phí vận chuyển cố định cho mỗi đơn.", 0, "0")
            ], Next),
        new("tax", "Thuế", "Tính giá", "Thuế suất tùy chỉnh theo phần trăm; để trống thì tính theo quốc gia.",
            [F("taxRatePercent", "number", false, "Thuế suất theo phần trăm.", null, "8")], Next),
        new("risk", "Rủi ro", "Tính giá", "Điểm rủi ro từ ngưỡng thì cần duyệt tay.",
            [F("reviewThreshold", "number", false, "Ngưỡng điểm rủi ro cần duyệt tay.", null, "60")], Next),
        new("final", "Tổng kết", "Tính giá", "Chốt tổng tiền và quyết định duyệt/từ chối (rule hệ thống).", [], Next),
        new("pdfOutput", "Xuất PDF", "Hành động", "Hoá đơn, báo giá hoặc báo cáo quyết định của đơn hàng.",
            [
                F("documentType", "string", false, "Loại tài liệu PDF sẽ xuất.", "invoice",
                    "invoice", DocumentTypeOptions)
            ], Next)
    ];

    public static NodeDef? Find(string type) =>
        All.FirstOrDefault(d => string.Equals(d.Type, type, StringComparison.OrdinalIgnoreCase));

    public static readonly string[] TriggerTypes = ["trigger", "webhook-trigger", "schedule-trigger", "cart"];

    /// <summary>Nodes with no output port in the designer.</summary>
    public static readonly string[] NoOutputTypes = ["end", "pdfOutput"];

    // ── English labels/descriptions (contract i18n; Vietnamese stays primary) ──
    private static readonly Dictionary<string, string> GroupEnMap = new()
    {
        ["Bắt đầu"] = "Start",
        ["Kiểm tra & rẽ nhánh"] = "Check & branch",
        ["Xử lý dữ liệu"] = "Process data",
        ["Tích hợp"] = "Integration",
        ["Hành động"] = "Actions",
        ["Luồng nâng cao"] = "Advanced flow",
        ["Tính giá"] = "Pricing"
    };

    private static readonly Dictionary<string, (string Label, string Description)> NodeEn = new()
    {
        ["trigger"] = ("Start / Trigger", "Runs when data changes (CRUD), manually, or when a campaign starts."),
        ["webhook-trigger"] = ("New order/data or webhook", "Starts when new data appears in Data (created manually or imported from Excel/CSV), when another system POSTs JSON to a dedicated webhook URL, or both — chosen in Trigger source. Publish to activate."),
        ["schedule-trigger"] = ("Run on schedule", "Runs automatically on a schedule (Vietnam time). Publish to activate the schedule."),
        ["condition"] = ("True/False condition", "Compares a data field; takes the True branch when it matches, False otherwise."),
        ["segment"] = ("Pick customer segment", "Like a condition, for campaigns (for example VIP customers only)."),
        ["validation"] = ("Validate & block", "When the condition matches, blocks saving and shows an error to the user."),
        ["decisionTable"] = ("Decision table", "Looks up a real decision table (discount, shipping, tax...) with the current data; table outputs are written back for later steps."),
        ["code"] = ("JavaScript code (sandbox)", "Runs a JavaScript expression in the Jint sandbox over the current data; truthy/falsy takes the True/False branch. No external system access."),
        ["feel"] = ("FEEL condition", "DMN FEEL boolean expression over the current data; takes the True/False branch. Example: total >= 100 and tier = \"vip\"."),
        ["liquid"] = ("Liquid template (text)", "Renders text from a Liquid/Scriban template and the current data into a field for later steps (for example a notification body)."),
        ["cepCheck"] = ("Abuse guard (CEP)", "Real-time frequency tracking (CEP): a customer trying coupons or placing orders too often in a few minutes takes the True (alert) branch for blocking/manual review."),
        ["setField"] = ("Set / transform field", "Sets a field with a safe formula (numbers, field names, arithmetic and parentheses) or a quoted string."),
        ["discount"] = ("Campaign discount", "Campaign discount percentage and an assumed basket to estimate cost."),
        ["http-request"] = ("Call external API (HTTP)", "Calls a real REST API. URL, headers and body insert data with {{field}}; secrets via a vault credential or {{env:NAME}}. Results land in httpStatus, httpBody and http_<field>. Internal addresses are blocked."),
        ["approval"] = ("Needs approval", "Creates an approval request in the outbox; records with a status move to pending approval."),
        ["createCoupon"] = ("Create coupon", "Creates a real discount code in the system."),
        ["notification"] = ("Send notification", "Sends for real via email (SMTP), Slack, Telegram or Zalo OA when a vault credential exists; otherwise writes to the outbox. Insert data with {field}."),
        ["generatePdf"] = ("Generate PDF", "Generates a real PDF file from the current data using the chosen template; real runs get a download link, dry runs preview the size."),
        ["loop"] = ("Loop over a list", "Iterates each item of a list fact (for example products from an API). Connect the Each item port to the per-item steps and After loop to the next step; inside the loop use the current item and iteration index facts."),
        ["merge"] = ("Merge branches (join)", "Join point: parallel branches (one step connected to several paths) or the True/False branches converge here; the workflow waits for the branches, merges their data, then continues."),
        ["subWorkflow"] = ("Call sub-workflow", "Runs another published workflow of the same shop as one step. Map input/output data line by line as newName=oldName; empty means share all data. A sub-workflow cannot call itself in a cycle."),
        ["end"] = ("End", "End point of the workflow."),
        ["cart"] = ("Cart", "Pricing start point for an order (system rule)."),
        ["stock"] = ("Check stock", "Rejects the order when out of stock (system rule)."),
        ["tier"] = ("Customer tier", "Discount by customer tier; optionally simulate another tier to preview."),
        ["generatedDiscount"] = ("Loyalty/seasonal discount", "Rule generated inside the engine (locked, logic not editable)."),
        ["coupon"] = ("Coupon / Promotion", "Applies a discount code to the order."),
        ["customDiscount"] = ("Custom discount", "Extra discount as a percentage or a fixed amount."),
        ["shipping"] = ("Shipping", "Free above an order threshold or a flat fee."),
        ["tax"] = ("Tax", "Custom tax rate percentage; empty means by country."),
        ["risk"] = ("Risk", "Risk score at or above the threshold needs manual approval."),
        ["final"] = ("Finalize", "Closes the total and the approve/reject decision (system rule)."),
        ["pdfOutput"] = ("Export PDF", "Invoice, quotation or decision report for the order.")
    };

    // Config field labels (vi/en) + English description, keyed by field key
    // (keys are shared across node types with the same meaning).
    private static readonly Dictionary<string, (string LabelVi, string LabelEn, string DescriptionEn)> ConfigMeta = new()
    {
        ["triggerKind"] = ("Loại kích hoạt", "Trigger kind", "When does the workflow start?"),
        ["triggerSource"] = ("Nguồn kích hoạt", "Trigger source",
            "Where does the workflow start: new data in Data, a webhook from another system, or both?"),
        ["dataEntity"] = ("Loại dữ liệu kích hoạt", "Triggering data type",
            "Which new records trigger the workflow (only newly created records; re-imports/updates do not re-run)."),
        ["entity"] = ("Loại dữ liệu", "Entity", "Which data type triggers the workflow."),
        ["operation"] = ("Thao tác", "Operation", "Which data operation triggers the workflow."),
        ["timing"] = ("Thời điểm", "Timing", "Run before saving to block/edit, or after saving to notify."),
        ["secret"] = ("Khoá bí mật", "Secret key",
            "Optional secret so only your system can call this webhook. The sender must " +
            "include header X-Webhook-Secret with this exact key, for example " +
            "X-Webhook-Secret: <your-secret-key>. Generate a long random key " +
            "(at least 24 characters) and never share it publicly. Signing with HMAC " +
            "(X-Muonroi-Signature + X-Muonroi-Timestamp) is safer — see the step panel. " +
            "Leave empty for no key. After saving, the key is never shown again."),
        ["scheduleKind"] = ("Kiểu lịch", "Schedule kind", "How does the schedule repeat?"),
        ["everyMinutes"] = ("Mỗi bao nhiêu phút", "Every X minutes", "Minutes between runs (when running every X minutes)."),
        ["time"] = ("Giờ chạy", "Run time", "Time of day to run, as HH:mm (daily/weekly)."),
        ["weekday"] = ("Ngày trong tuần", "Weekday", "Day of week to run (weekly)."),
        ["cron"] = ("Cron", "Cron", "5-field cron schedule (minute hour day month weekday), matching the choices above."),
        ["timezone"] = ("Múi giờ", "Timezone", "Timezone the schedule runs in."),
        ["field"] = ("Trường dữ liệu", "Field", "Data field to compare or set."),
        ["operator"] = ("So sánh", "Comparison", "How the field value is compared with the value you enter."),
        ["value"] = ("Giá trị", "Value", "Value to compare against, or the discount amount. Insert other data with {{field}}."),
        ["message"] = ("Nội dung", "Message", "Message shown to the user or sent. Insert data with {field}."),
        ["tableId"] = ("Bảng quyết định", "Decision table", "Decision table to look up."),
        ["inputMapping"] = ("Ghép cột với dữ liệu", "Map columns to data",
            "Map table columns to data fields, one pair per line as column=field " +
            "(for example subtotal=total). Leave empty when column names match field names."),
        ["templateId"] = ("Mẫu PDF", "PDF template",
            "PDF template to use. Leave empty for the default template of the document type."),
        ["formula"] = ("Công thức", "Formula", "Formula computed from other data fields, for example price * 1.05."),
        ["percent"] = ("Giảm (%)", "Discount (%)", "Discount percentage."),
        ["assumedBasket"] = ("Giỏ hàng giả định", "Assumed basket", "Assumed basket value for cost estimation."),
        ["method"] = ("Cách gọi", "Method", "Fetch, send, update or delete data via the API."),
        ["url"] = ("Địa chỉ API (URL)", "API URL", "Public API address (starting with https://). Insert data with {{field}}."),
        ["headers"] = ("Header", "Headers", "One header per line as Name: value. Secrets via {{env:NAME}}."),
        ["body"] = ("Nội dung gửi đi", "Request body", "JSON body to send. Insert data with {{field}}."),
        ["timeoutSeconds"] = ("Chờ tối đa (giây)", "Timeout (seconds)", "Maximum wait in seconds (up to 30)."),
        ["retry"] = ("Thử lại (lần)", "Retries", "Retries on network or server errors (0 to 3)."),
        ["continueOnError"] = ("Tiếp tục khi lỗi", "Continue on error", "Keep the workflow running when the API call fails."),
        ["code"] = ("Mã coupon", "Coupon code", "Coupon code customers enter at checkout."),
        ["maxDiscount"] = ("Giảm tối đa", "Max discount", "Maximum discount amount per order."),
        ["channel"] = ("Kênh gửi", "Channel", "Channel to send the notification on."),
        ["credentialId"] = ("Khoá kết nối (header API)", "Credential (API header)",
            "Saved vault credential; the server attaches its header when calling. " +
            "The secret never appears in the workflow or run history."),
        ["smtpCredentialId"] = ("Khoá Gmail (SMTP)", "Gmail (SMTP) credential",
            "SMTP credential used to send real email. Empty = first SMTP credential of the shop; " +
            "no SMTP credential = outbox."),
        ["slackCredentialId"] = ("Khoá Slack webhook", "Slack credential",
            "Slack webhook credential used to send a real message. Empty = first Slack credential " +
            "of the shop; none = outbox."),
        ["to"] = ("Email người nhận", "Recipient email",
            "Recipient email address. Empty = the record's email field. Insert data with {field}."),
        ["subject"] = ("Tiêu đề email", "Email subject", "Email subject. Insert data with {field}."),
        ["documentType"] = ("Loại PDF", "Document type", "Kind of PDF document to generate."),
        ["tierOverride"] = ("Coi khách như hạng", "Tier override",
            "Treat the customer as this tier for the preview. Leave empty for the customer's actual tier."),
        ["mode"] = ("Kiểu", "Mode", "How the discount or shipping fee is calculated."),
        ["minSubtotal"] = ("Đơn tối thiểu", "Minimum subtotal", "Minimum order value to qualify."),
        ["requiredTier"] = ("Chỉ hạng khách", "Required tier",
            "Only applies to this customer tier. Leave empty for all tiers."),
        ["freeShippingThreshold"] = ("Miễn phí khi đơn từ", "Free-shipping threshold", "Free shipping for orders from this amount."),
        ["flatFee"] = ("Phí cố định", "Flat fee", "Flat shipping fee per order."),
        ["taxRatePercent"] = ("Thuế suất %", "Tax rate %", "Tax rate percentage."),
        ["sourceFact"] = ("Danh sách sẽ lặp", "List to iterate",
            "Data field holding the list to iterate (a JSON list, for example an API result or sample data like [1,2,3])."),
        ["itemFact"] = ("Dữ liệu mục hiện tại", "Current item fact",
            "Fact name holding the current item inside each loop iteration."),
        ["indexFact"] = ("Số thứ tự vòng", "Iteration index fact",
            "Fact name holding the iteration number (starting at 1)."),
        ["collectFact"] = ("Trường gom kết quả", "Collect field",
            "Field collected after each iteration (for example lineTotal). Empty = just run the loop steps."),
        ["resultFact"] = ("Danh sách kết quả", "Result list fact",
            "Fact name holding the collected result list after the loop."),
        ["maxIterations"] = ("Số vòng tối đa", "Max iterations",
            "Safety cap on loop iterations (1 to 100) so a loop never runs forever."),
        ["onItemError"] = ("Khi một mục lỗi", "On item error",
            "Stop the loop or skip the failed item and continue."),
        ["mergePolicy"] = ("Cách gộp dữ liệu", "Merge policy",
            "When two branches set the same field, which branch value wins."),
        ["onBranchError"] = ("Khi một nhánh lỗi", "On branch error",
            "Continue with the other branches or stop the workflow."),
        ["workflowId"] = ("Quy trình con", "Sub-workflow",
            "Published workflow to call. Publish the child workflow first, then pick it here."),
        ["outputMapping"] = ("Ghép kết quả lấy về", "Map outputs back",
            "Results taken back from the sub-workflow, one pair per line as currentName=childName. Empty = take all child results."),
        ["onChildError"] = ("Khi quy trình con lỗi", "On sub-workflow error",
            "Stop the main workflow or continue with the next step."),
        ["reviewThreshold"] = ("Ngưỡng cần duyệt", "Review threshold", "Risk score threshold needing manual approval."),
        ["hitPolicy"] = ("Khi nhiều dòng khớp", "Hit policy",
            "How matching rows combine. Empty uses the table's own policy."),
        ["expression"] = ("Biểu thức", "Expression",
            "Expression over the current data fields."),
        ["outputFields"] = ("Trường ghi thêm", "Output fields",
            "Fields written when the result is True, one per line as field=expression."),
        ["template"] = ("Mẫu văn bản", "Template",
            "Text template; insert data with {{ field }}."),
        ["outputField"] = ("Trường chứa kết quả", "Output field",
            "Field that receives the rendered text."),
        ["cepKind"] = ("Hành vi theo dõi", "Tracked behaviour",
            "Which behaviour frequency to track."),
        ["customerField"] = ("Trường mã khách", "Customer field",
            "Field holding the customer id to track.")
    };
}
