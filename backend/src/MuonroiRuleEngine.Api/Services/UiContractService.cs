using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Phase 0 shared UI contract (docs/UI-ENGINE-UPGRADE-PLAN.md): the backend
/// declares every Studio node once in <see cref="NodeCatalog"/> and this
/// service publishes it bilingual (vi/en) with ports, config metadata, the
/// graph JSON Schema, fact/validation rules and error codes, so the Studio
/// palette/forms, the Agent API manifest and (later) @muonroi/ui-engine-*
/// all read the same source of truth instead of hand-mirroring NODE_DEFS.
///
/// The payload is static per process (generatedAt is stamped once at first
/// build) so the ETag is stable and If-None-Match can return 304.
/// </summary>
public sealed class UiContractService
{
    public const string ContractVersion = "1.0";
    public const string ContractUrl = "/api/ui/contract";
    public const string AppId = "muonroi-ecommerce-rule-engine";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Omit nulls: @muonroi/ui-engine-contract treats a present-but-null
        // optionsSource/expression as invalid, which made loadContract throw
        // and Studio silently fall back to its built-in contract (losing
        // secret masking, expression metadata, dynamic options…).
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        // generatedAt must end with "Z" (ISO-8601 UTC), not "+00:00" —
        // same converters Program.cs registers for the MVC JSON options;
        // this payload is serialized by hand so it needs them too.
        Converters = { new UtcDateTimeJsonConverter(), new UtcDateTimeOffsetJsonConverter() }
    };

    private readonly Lazy<(byte[] Payload, string ETag)> _cached = new(BuildPayload);

    /// <summary>Serialized contract JSON + strong ETag (quoted SHA-256 hex).</summary>
    public (byte[] Payload, string ETag) GetContract() => _cached.Value;

    private static (byte[], string) BuildPayload()
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(Build(), JsonOptions);
        string etag = "\"" + Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant() + "\"";
        return (payload, etag);
    }

    private static object I18n(string vi, string en) => new { vi, en };

    /// <summary>The contract object (also handy for tests/snapshot checks).</summary>
    public static object Build() => new
    {
        contractVersion = ContractVersion,
        appId = AppId,
        // Stamped per build; the service caches the payload per process, so
        // this (and therefore the ETag) does not churn between requests.
        generatedAt = DateTimeOffset.UtcNow,
        nodes = NodeCatalog.All.Select(d => new
        {
            type = d.Type,
            label = I18n(d.LabelVi, d.LabelEn),
            group = I18n(d.GroupVi, d.GroupEn),
            description = I18n(d.DescriptionVi, d.DescriptionEn),
            branchKinds = d.BranchKinds,
            ports = new
            {
                inputs = d.InputPorts.Select(p => new
                {
                    kind = p.Kind,
                    label = I18n(p.LabelVi, p.LabelEn)
                }),
                outputs = d.OutputPorts.Select(p => new
                {
                    kind = p.Kind,
                    label = I18n(p.LabelVi, p.LabelEn)
                })
            },
            config = d.Config.Select(f => new
            {
                key = f.Key,
                type = f.Type,
                required = f.Required,
                @default = f.Default,
                // Labeled enum options: value is the stored technical code,
                // label is what the UI shows (never the raw code).
                options = (f.Options ?? []).Select(o => new
                {
                    value = o.Value,
                    label = I18n(o.LabelVi, o.LabelEn)
                }),
                // Dynamic dropdown source resolved via GET /api/ui/options
                // (decisionTables | pdfTemplates), null for static options.
                optionsSource = f.OptionsSource,
                // Expression-picker metadata: fact reference format +
                // operator chips (null when the field is not an expression).
                expression = f.Expression is null ? null : new
                {
                    format = f.Expression.Format,
                    operators = f.Expression.Operators
                },
                secret = f.Secret,
                label = I18n(f.LabelVi, f.LabelEn),
                description = I18n(f.Description, f.DescriptionEn),
                example = f.Example
            })
        }),
        graphSchema = GraphSchema(),
        // @muonroi/ui-engine-contract UiContract requires factRules and
        // validationRules as string[] (loadContract validates the payload);
        // the structured bilingual versions ride along as *Details extras.
        factRules = FactRuleStrings,
        validationRules = ValidationRuleStrings,
        factRuleDetails = new object[]
        {
            new
            {
                code = "fact-naming",
                message = I18n(
                    "Tên fact chỉ gồm chữ/số/gạch dưới (vd total, customerName). " +
                    "Webhook JSON cấp 1 thành facts; lồng nhau thành chuỗi JSON.",
                    "Fact names use letters/digits/underscore only (e.g. total, customerName). " +
                    "Top-level webhook JSON fields become facts; nested values become JSON strings.")
            },
            new
            {
                code = "fact-templates",
                message = I18n(
                    "HTTP url/body/headers chèn {{tenFact}}; bí mật dùng {{env:TEN_BIEN}} " +
                    "(đọc từ biến môi trường máy chủ, không lưu vào workflow/lịch sử). " +
                    "Notification chèn {tenFact}. Người dùng cuối không cần biết cú pháp này.",
                    "HTTP url/body/headers insert {{factName}}; secrets use {{env:NAME}} " +
                    "(read from server environment, never stored in the workflow/history). " +
                    "Notifications insert {factName}. End users never need this syntax.")
            },
            new
            {
                code = "http-outputs",
                message = I18n(
                    "Sau node http-request: httpStatus, httpBody, và http_<trường> nếu API trả JSON.",
                    "After an http-request node: httpStatus, httpBody, and http_<field> when the API returns JSON.")
            },
            new
            {
                code = "decision-table-outputs",
                message = I18n(
                    "Sau node decisionTable: mỗi cột kết quả của bảng thành một fact cùng tên, " +
                    "kèm decisionTableMatched (có khớp dòng nào không) và decisionTableRow (dòng khớp đầu tiên).",
                    "After a decisionTable node: each table output column becomes a fact of the same name, " +
                    "plus decisionTableMatched and decisionTableRow (first matched row).")
            },
            new
            {
                code = "notification-outputs",
                message = I18n(
                    "Sau node notification: notificationChannel, notificationSent (đã gửi thật qua " +
                    "SMTP/Slack hay chưa) và notificationOutbox (có ghi hộp thư đi hay không). " +
                    "Khoá kết nối chọn từ vault; bí mật không bao giờ vào facts/lịch sử.",
                    "After a notification node: notificationChannel, notificationSent (real SMTP/Slack " +
                    "send succeeded) and notificationOutbox. Credentials come from the vault; " +
                    "secrets never enter facts/history.")
            },
            new
            {
                code = "pdf-outputs",
                message = I18n(
                    "Sau node generatePdf chạy thật: pdfFileId, pdfDownloadUrl (liên kết tải file) và pdfBytes. " +
                    "Chạy thử chỉ báo dung lượng dự kiến, không lưu file.",
                    "After a real generatePdf run: pdfFileId, pdfDownloadUrl and pdfBytes. " +
                    "Dry runs only report the expected size and store nothing.")
            }
        },
        // Mirrors WorkflowValidator issue codes/messages (errors block
        // save/publish/run; warnings only guide). Keep in sync when adding
        // a validator rule — the codes are the stable part for FE/agent.
        validationRuleDetails = new object[]
        {
            Rule("empty-graph", "error",
                "Quy trình chưa có bước nào. Hãy kéo thả ít nhất một bước vào canvas.",
                "The workflow has no steps yet. Drag at least one step onto the canvas."),
            Rule("unknown-type", "error",
                "Bước có loại không hỗ trợ (không có trong danh mục node của contract).",
                "A step has an unsupported type (not in the contract node catalog)."),
            Rule("missing-config", "error",
                "Bước chưa điền trường bắt buộc. Hãy bấm vào bước và bổ sung.",
                "A step is missing a required config field. Click the step and fill it in."),
            Rule("duplicate-id", "error",
                "Có hai bước trùng mã id.",
                "Two steps share the same id."),
            Rule("http-url-invalid", "error",
                "Bước gọi API có URL không hợp lệ — cần bắt đầu bằng http:// hoặc https://.",
                "An HTTP step has an invalid URL — it must start with http:// or https://."),
            Rule("http-url-blocked", "error",
                "Bước gọi API trỏ tới địa chỉ nội bộ nên bị chặn (bảo vệ SSRF). Hãy dùng URL công khai.",
                "An HTTP step points at an internal address and is blocked (SSRF guard). Use a public URL."),
            Rule("schedule-invalid", "error",
                "Bước chạy theo lịch có cron chưa đúng (5 trường, khớp scheduleKind/time/weekday).",
                "A schedule step has an invalid cron (5 fields, matching scheduleKind/time/weekday)."),
            Rule("cycle", "error",
                "Quy trình có vòng lặp — hãy xoá một đường nối để phá vòng.",
                "The workflow has a loop — remove one connection to break it."),
            Rule("no-trigger", "warning",
                "Quy trình chưa có bước bắt đầu (webhook / lịch / dữ liệu thay đổi / chạy tay).",
                "The workflow has no start step (webhook / schedule / data change / manual)."),
            Rule("disconnected", "warning",
                "Bước chưa được nối vào quy trình nên chưa có tác dụng.",
                "A step is not connected into the workflow, so it has no effect yet."),
            Rule("branch-incomplete", "warning",
                "Bước điều kiện chưa nối đủ hai nhánh Đúng và Sai.",
                "A condition step does not have both True and False branches connected."),
            Rule("loop-body-missing", "error",
                "Bước lặp chưa nối cổng Mỗi mục tới bước xử lý từng mục.",
                "A loop step has no Each item connection to its per-item steps."),
            Rule("loop-done-missing", "warning",
                "Bước lặp chưa nối cổng Xong vòng lặp.",
                "A loop step has no After loop connection."),
            Rule("loop-max-invalid", "error",
                "Số vòng lặp tối đa phải từ 1 đến 100.",
                "Max loop iterations must be between 1 and 100."),
            Rule("merge-single-input", "warning",
                "Bước gộp nhánh cần ít nhất hai đường nối vào.",
                "A merge step needs at least two incoming connections.")
        },
        errorCodes = new object[]
        {
            new
            {
                code = "missing-api-key",
                message = I18n(
                    "Khoá ApiKey chưa đúng hoặc chưa được gửi (header X-Api-Key).",
                    "The ApiKey is missing or wrong (header X-Api-Key)."),
                guidance = I18n(
                    "Mở mục “Nâng cao: khoá API” trong Studio, dán giá trị ApiKey trong " +
                    "biến môi trường trên máy chủ (không phải AgentApiKey), rồi thử lại.",
                    "Open “Advanced: API key” in Studio, paste the ApiKey value from " +
                    "the ApiKey environment variable on the server (not AgentApiKey), then retry.")
            },
            new
            {
                code = "missing-agent-api-key",
                message = I18n(
                    "Thiếu hoặc sai X-Api-Key cho Agent API, hoặc Agent API chưa được bật.",
                    "Missing/wrong X-Api-Key for the Agent API, or the Agent API is not enabled."),
                guidance = I18n(
                    "Admin đặt biến môi trường AgentApiKey trên máy chủ; agent gửi " +
                    "header X-Api-Key khớp với khoá đó. Chưa đặt khoá thì Agent API trả 503.",
                    "The admin sets the AgentApiKey environment variable on the server; " +
                    "the agent sends a matching X-Api-Key header. Without a key the Agent API returns 503.")
            },
            new
            {
                code = "validation-failed",
                message = I18n(
                    "Graph chưa hợp lệ — sửa các lỗi validation rồi gửi lại.",
                    "The graph is invalid — fix the validation errors and resend."),
                guidance = I18n(
                    "Đọc danh sách errors (code/message/nodeId/field), sửa đúng bước được chỉ ra; " +
                    "warnings không chặn lưu nhưng nên xử lý.",
                    "Read the errors list (code/message/nodeId/field) and fix the named step; " +
                    "warnings do not block saving but should be addressed.")
            },
            new
            {
                code = "not-found",
                message = I18n(
                    "Không tìm thấy đối tượng được yêu cầu (workflow/lượt chạy/mẫu).",
                    "The requested object was not found (workflow/run/template)."),
                guidance = I18n(
                    "Kiểm tra lại id; đối tượng có thể đã bị xoá hoặc thuộc tenant khác.",
                    "Check the id; the object may have been deleted or belong to another tenant.")
            }
        }
    };

    private static readonly string[] FactRuleStrings =
    [
        "fact-naming: Fact names use letters/digits/underscore only (e.g. total, customerName). " +
            "Top-level webhook JSON fields become facts; nested values become JSON strings.",
        "fact-templates: HTTP url/body/headers insert {{factName}}; secrets use {{env:NAME}} " +
            "(read from server environment, never stored in the workflow/history). " +
            "Notifications insert {factName}. End users never need this syntax.",
        "http-outputs: After an http-request node: httpStatus, httpBody, and http_<field> " +
            "when the API returns JSON.",
        "decision-table-outputs: After a decisionTable node: each table output column " +
            "becomes a fact of the same name, plus decisionTableMatched and decisionTableRow.",
        "pdf-outputs: After a real generatePdf run: pdfFileId, pdfDownloadUrl and pdfBytes. " +
            "Dry runs only report the expected size and store nothing.",
        "notification-outputs: After a notification node: notificationChannel, notificationSent " +
            "(real SMTP/Slack send succeeded) and notificationOutbox. Credentials come from the " +
            "vault; secrets never enter facts/history.",
        "loop-outputs: A loop node iterates a list fact via its each port; inside the body " +
            "item/index facts hold the current item (object items flatten to item_<field>). " +
            "After the done port: loopCount and the resultFact JSON list of collected values. " +
            "Iterations are capped (maxIterations, hard cap 100).",
        "merge-join: A step with several outgoing paths forks parallel branches only when " +
            "at least two branches converge at a merge node; branch facts merge at the join " +
            "per mergePolicy/onBranchError. True/False branches may also join at a merge node.",
        "sub-workflow: A subWorkflow node calls a published workflow of the same tenant " +
            "(optionsSource publishedWorkflows). inputMapping lines childFact=parentFact, " +
            "outputMapping lines parentFact=childFact; empty mapping shares all facts. " +
            "Cycles are blocked and nesting is capped at depth 3."
    ];

    private static readonly string[] ValidationRuleStrings =
    [
        "empty-graph (error): The workflow has no steps yet. Drag at least one step onto the canvas.",
        "unknown-type (error): A step has an unsupported type (not in the contract node catalog).",
        "missing-config (error): A step is missing a required config field. Click the step and fill it in.",
        "duplicate-id (error): Two steps share the same id.",
        "http-url-invalid (error): An HTTP step has an invalid URL - it must start with http:// or https://.",
        "http-url-blocked (error): An HTTP step points at an internal address and is blocked (SSRF guard). Use a public URL.",
        "schedule-invalid (error): A schedule step has an invalid cron (5 fields, matching scheduleKind/time/weekday).",
        "cycle (error): The workflow has a loop - remove one connection to break it.",
        "no-trigger (warning): The workflow has no start step (webhook / schedule / data change / manual).",
        "disconnected (warning): A step is not connected into the workflow, so it has no effect yet.",
        "branch-incomplete (warning): A condition step does not have both True and False branches connected."
    ];

    private static object Rule(string code, string severity, string vi, string en) => new
    {
        code,
        severity,
        message = I18n(vi, en)
    };

    /// <summary>JSON Schema (draft 2020-12) for the workflow graph document
    /// Studio/agent exchange: {workflow, metadata, nodes[], edges[]}.</summary>
    private static object GraphSchema() => new Dictionary<string, object?>
    {
        // "$schema" needs the verbatim name, hence the dictionary shell;
        // nested property names below are already camelCase.
        ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
        ["title"] = "Muonroi workflow graph",
        ["type"] = "object",
        ["required"] = new[] { "nodes", "edges" },
        ["properties"] = new
        {
            workflow = new { type = "string", description = "Workflow key/name slug" },
            metadata = new
            {
                type = "object",
                properties = new
                {
                    templateType = new
                    {
                        type = "string",
                        @enum = new[] { "automation", "schedule", "crud", "campaign", "pricing", "blank" }
                    }
                },
                additionalProperties = true
            },
            nodes = new
            {
                type = "array",
                minItems = 1,
                items = new
                {
                    type = "object",
                    required = new[] { "id", "type" },
                    properties = new
                    {
                        id = new { type = "string", minLength = 1 },
                        type = new
                        {
                            type = "string",
                            @enum = NodeCatalog.All.Select(d => d.Type).ToArray()
                        },
                        label = new { type = "string" },
                        order = new { type = "number" },
                        x = new { type = "number" },
                        y = new { type = "number" },
                        config = new
                        {
                            type = "object",
                            description = "Per-type config fields; see nodes[].config in this contract",
                            additionalProperties = true
                        },
                        metadata = new { type = "object", additionalProperties = true }
                    },
                    additionalProperties = true
                }
            },
            edges = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    required = new[] { "from", "to" },
                    properties = new
                    {
                        from = new { type = "string", minLength = 1 },
                        to = new { type = "string", minLength = 1 },
                        kind = new
                        {
                            type = "string",
                            @enum = new[] { "dependsOn", "true", "false" },
                            @default = "dependsOn",
                            description = "true/false only after condition/segment branch ports"
                        }
                    },
                    additionalProperties = true
                }
            }
        },
        ["additionalProperties"] = true
    };
}
