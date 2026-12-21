using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>Entity schemas for the dynamic CRUD sandbox (drives generated table/form UI).</summary>
public static class DynamicSchemas
{
    public sealed record FieldDef(string Name, string Label, string Type, string[]? Options = null);
    public sealed record EntityDef(string Entity, string Label, FieldDef[] Fields);

    public static readonly EntityDef[] All =
    [
        new("products", "Sản phẩm (Product)",
        [
            new("name", "Tên sản phẩm", "string"), new("sku", "SKU", "string"),
            new("price", "Giá", "number"), new("stock", "Tồn kho", "number"),
            new("category", "Danh mục", "select", ["electronics", "fashion", "general"])
        ]),
        new("customers", "Khách hàng (Customer)",
        [
            new("name", "Tên khách", "string"), new("email", "Email", "string"),
            new("tier", "Hạng", "select", ["standard", "silver", "gold", "vip"]),
            new("totalSpent", "Tổng đã chi", "number"), new("lastOrderDays", "Ngày từ đơn cuối", "number")
        ]),
        new("orders", "Đơn hàng (Order)",
        [
            new("customerName", "Khách hàng", "string"), new("total", "Tổng tiền", "number"),
            new("quantity", "Số lượng", "number"),
            new("status", "Trạng thái", "select", ["new", "paid", "pending-approval", "shipped", "cancelled"])
        ]),
        new("promotions", "Khuyến mãi (Promotion)",
        [
            new("code", "Mã coupon", "string"), new("discountPercent", "Giảm %", "number"),
            new("active", "Đang bật", "bool")
        ])
    ];

    public static EntityDef? Find(string entity) =>
        All.FirstOrDefault(e => string.Equals(e.Entity, entity, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Executes generic Studio workflows (CRUD rules + campaign steps) for real:
/// traversal follows edges, condition nodes branch on Đúng/Sai edges,
/// validation can reject, set-field transforms the record, and side-effect
/// steps write to the outbox / promotion store. In dry-run mode nothing is
/// persisted and effects are reported as "sẽ ..." (will happen).
/// Notification/campaign sending is outbox-only by design (no real email/SMS).
/// </summary>
public sealed class DynamicWorkflowEngine(AppDbContext db, HttpNodeExecutor? httpExecutor = null)
{
    public static readonly string[] GenericTypes =
    [
        "trigger", "webhook-trigger", "schedule-trigger", "http-request",
        "condition", "validation", "setField", "decisionTable", "discount",
        "approval", "createCoupon", "segment", "notification", "generatePdf", "end",
        // pricing node types are also valid graph citizens
        "cart", "stock", "tier", "generatedDiscount", "coupon", "customDiscount",
        "shipping", "tax", "risk", "final", "pdfOutput"
    ];

    public sealed class Context
    {
        public required string TenantId { get; init; }
        public required string Entity { get; init; }
        public required string Operation { get; init; }
        public bool DryRun { get; init; }
    }

    /// <summary>Run one graph against a record. Returns rejection/transform/trace.
    /// Every node ends up in the trace: ran, error, or skipped (branch not taken
    /// or the run stopped before it) — this feeds the per-step run history.</summary>
    public async Task<GenericRunResult> RunGraphAsync(
        WorkflowGraph graph, Dictionary<string, object?> record, Context ctx, CancellationToken ct)
    {
        var result = new GenericRunResult { Record = record };
        var nodes = graph.Nodes ?? [];
        var byId = nodes.GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var outgoing = byId.Keys.ToDictionary(id => id, _ => new List<WorkflowEdge>(),
            StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowEdge e in graph.Edges ?? [])
            if (outgoing.ContainsKey(e.From) && byId.ContainsKey(e.To)) outgoing[e.From].Add(e);

        WorkflowNode? current = nodes.FirstOrDefault(n =>
                                    n.Type is "webhook-trigger" or "schedule-trigger" or "trigger")
                                ?? nodes.OrderBy(n => n.Order).FirstOrDefault();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int guard = 0;
        while (current is not null && guard++ < 100)
        {
            var stopwatch = Stopwatch.StartNew();
            if (!visited.Add(current.Id))
            {
                result.Trace.Add(new(current.Id, current.Type, current.Label,
                    "Phát hiện vòng lặp — dừng quy trình.", false, "error", 0,
                    "Quy trình có vòng lặp.", Snapshot(record)));
                result.Failed = true;
                result.ErrorMessage = "Quy trình có vòng lặp.";
                break;
            }
            string? branch = null; // "true" | "false" for condition nodes
            bool ok = true;
            string status = "ran";
            string? stepError = null;
            bool stopRun = false;
            string effect;

            switch (current.Type)
            {
                case "trigger":
                    effect = $"Kích hoạt: {DescribeTrigger(current)}.";
                    break;
                case "webhook-trigger":
                    effect = ctx.DryRun
                        ? "Khi hệ thống khác gửi dữ liệu tới địa chỉ webhook (đang chạy thử với dữ liệu mẫu)."
                        : "Đã nhận dữ liệu từ webhook.";
                    break;
                case "schedule-trigger":
                    effect = $"Chạy theo lịch: {DescribeSchedule(current)} (giờ Việt Nam).";
                    break;
                case "http-request":
                {
                    var httpConfig = new HttpNodeExecutor.NodeConfig(
                        GetString(current, "method") ?? "GET",
                        GetString(current, "url") ?? "",
                        GetString(current, "headers"),
                        GetString(current, "body"),
                        (int)(GetDecimal(current, "timeoutSeconds") ?? 15),
                        (int)(GetDecimal(current, "retry") ?? 0),
                        GetBool(current, "continueOnError"));
                    if (ctx.DryRun)
                    {
                        effect = $"Sẽ gọi API {httpConfig.Method} " +
                                 $"{HttpNodeExecutor.Substitute(httpConfig.Url, record, maskEnv: true)} " +
                                 "(chạy thử nên chưa gọi thật; bấm “Chạy thật ngay” để gọi).";
                        break;
                    }
                    if (httpExecutor is null)
                    {
                        effect = "Bước gọi API chưa sẵn sàng trên máy chủ này.";
                        ok = false; status = "error"; stepError = effect;
                        result.HasErrors = true;
                        if (!httpConfig.ContinueOnError) { result.Failed = true; result.ErrorMessage = effect; stopRun = true; }
                        break;
                    }
                    HttpNodeExecutor.Result http = await httpExecutor.ExecuteAsync(httpConfig, record, ct);
                    if (http.StatusCode is { } code) record["httpStatus"] = code;
                    record["httpBody"] = http.Body;
                    HttpNodeExecutor.FlattenJsonResponse(http.Body, record);
                    if (http.Success)
                    {
                        effect = $"Đã gọi API {httpConfig.Method} {http.DisplayUrl} → HTTP {http.StatusCode}" +
                                 (http.Attempts > 1 ? $" (sau {http.Attempts} lần thử)" : "") + ".";
                        result.Actions.Add(effect);
                    }
                    else
                    {
                        effect = $"Gọi API {httpConfig.Method} {http.DisplayUrl} thất bại: {http.Error}";
                        ok = false; status = "error"; stepError = http.Error;
                        result.HasErrors = true;
                        if (httpConfig.ContinueOnError)
                            effect += " Quy trình vẫn chạy tiếp vì bạn bật “tiếp tục khi lỗi”.";
                        else { result.Failed = true; result.ErrorMessage = http.Error; stopRun = true; }
                    }
                    break;
                }
                case "condition":
                case "segment":
                {
                    bool matched = EvaluateCondition(current, record);
                    branch = matched ? "true" : "false";
                    effect = $"Điều kiện {DescribeCondition(current)} → {(matched ? "ĐÚNG" : "SAI")}.";
                    ok = matched;
                    break;
                }
                case "validation":
                {
                    bool bad = EvaluateCondition(current, record);
                    string message = GetString(current, "message") ?? "Dữ liệu không hợp lệ theo quy tắc.";
                    if (bad)
                    {
                        result.Rejected = true;
                        result.RejectMessage = message;
                        effect = $"Từ chối: {message}";
                        stopwatch.Stop();
                        result.Trace.Add(new(current.Id, current.Type, current.Label, effect, false,
                            "error", stopwatch.Elapsed.TotalMilliseconds, message, Snapshot(record)));
                        AppendSkipped(result, nodes, visited);
                        return result;
                    }
                    effect = "Kiểm tra hợp lệ — đạt.";
                    break;
                }
                case "setField":
                {
                    string field = GetString(current, "field") ?? "";
                    string formula = GetString(current, "formula") ?? "";
                    if (field.Length > 0 && formula.Length > 0)
                    {
                        object? value = EvaluateFormula(formula, record);
                        record[field] = value;
                        effect = $"Đặt {field} = {FormatValue(value)} (công thức: {formula}).";
                        result.Actions.Add(effect);
                    }
                    else effect = "Chưa cấu hình trường/công thức.";
                    break;
                }
                case "discount":
                {
                    decimal pct = GetDecimal(current, "percent") ?? 0m;
                    record["discountPercent"] = pct;
                    effect = $"Áp dụng giảm {pct:0.##}% cho bản ghi/campaign.";
                    result.Actions.Add(effect);
                    break;
                }
                case "approval":
                {
                    string subject = GetString(current, "message") ?? "Yêu cầu duyệt";
                    if (record.ContainsKey("status")) record["status"] = "pending-approval";
                    effect = ctx.DryRun
                        ? $"Sẽ tạo yêu cầu duyệt: {subject}."
                        : $"Đã tạo yêu cầu duyệt: {subject}.";
                    if (!ctx.DryRun) await AddOutboxAsync(ctx, "approval", "approver", subject,
                        $"Entity {ctx.Entity} ({ctx.Operation}): {JsonSerializer.Serialize(record)}", ct);
                    result.Actions.Add(effect);
                    break;
                }
                case "createCoupon":
                {
                    string code = (GetString(current, "code") ?? "STUDIO10").Trim().ToUpperInvariant();
                    decimal pct = (GetDecimal(current, "percent") ?? 10m) / 100m;
                    if (ctx.DryRun)
                    {
                        effect = $"Sẽ tạo coupon {code} giảm {pct:P0}.";
                    }
                    else
                    {
                        bool exists = await db.Promotions.AnyAsync(
                            p => p.TenantId == ctx.TenantId && p.Code == code && p.IsActive, ct);
                        if (!exists)
                        {
                            int version = (await db.Promotions
                                .Where(p => p.TenantId == ctx.TenantId && p.Code == code)
                                .MaxAsync(p => (int?)p.Version, ct) ?? 0) + 1;
                            db.Promotions.Add(new PromotionRule
                            {
                                TenantId = ctx.TenantId, Code = code,
                                Description = "Tạo từ Workflow Studio",
                                DiscountType = "Percent", Value = pct,
                                MaxDiscountAmount = GetDecimal(current, "maxDiscount"),
                                Version = version
                            });
                            await db.SaveChangesAsync(ct);
                        }
                        effect = exists ? $"Coupon {code} đã tồn tại — giữ nguyên."
                                        : $"Đã tạo coupon {code} giảm {pct:P0}.";
                    }
                    result.Actions.Add(effect);
                    break;
                }
                case "notification":
                {
                    string channel = GetString(current, "channel") ?? "email";
                    string template = GetString(current, "message") ?? "Thông báo từ {name}";
                    string body = RenderTemplate(template, record);
                    string recipient = record.TryGetValue("email", out object? em) && em is not null
                        ? em.ToString()! : (record.TryGetValue("name", out object? nm) ? nm?.ToString() ?? "" : "");
                    string toPart = string.IsNullOrWhiteSpace(recipient) ? "" : $" tới {recipient}";
                    effect = ctx.DryRun
                        ? $"Sẽ gửi {channel}{toPart}: {body} (outbox, không gửi thật)."
                        : $"Đã ghi outbox {channel}{toPart}: {body} (không gửi thật).";
                    if (!ctx.DryRun)
                        await AddOutboxAsync(ctx, "notification", recipient, $"[{channel}] Thông báo", body, ct);
                    result.Actions.Add(effect);
                    break;
                }
                case "generatePdf":
                {
                    string docType = GetString(current, "documentType") ?? "invoice";
                    effect = ctx.DryRun
                        ? $"Sẽ xếp hàng tạo PDF ({docType}) vào outbox."
                        : $"Đã xếp hàng tạo PDF ({docType}) vào outbox — tải từ PDF Studio.";
                    if (!ctx.DryRun)
                        await AddOutboxAsync(ctx, "pdf", ctx.Entity, $"PDF {docType}",
                            JsonSerializer.Serialize(record), ct);
                    result.Actions.Add(effect);
                    break;
                }
                case "decisionTable":
                    effect = $"Bảng quyết định '{GetString(current, "tableId") ?? "discount-pricing"}' " +
                             "(chạy đầy đủ trong template Pricing).";
                    break;
                case "end":
                    effect = "Kết thúc quy trình.";
                    break;
                default:
                    effect = $"Bước '{current.Label}' đã chạy.";
                    break;
            }

            stopwatch.Stop();
            result.Trace.Add(new(current.Id, current.Type, current.Label, effect, ok,
                status, Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2), stepError, Snapshot(record)));
            if (current.Type == "end" || stopRun) break;

            var nextEdges = outgoing[current.Id];
            WorkflowEdge? next = branch is null
                ? nextEdges.FirstOrDefault()
                : nextEdges.FirstOrDefault(e => string.Equals(e.Kind, branch, StringComparison.OrdinalIgnoreCase))
                  ?? nextEdges.FirstOrDefault(e => e.Kind is "dependsOn" or "next" or "");
            current = next is null ? null : byId[next.To];
        }
        AppendSkipped(result, nodes, visited);
        return result;
    }

    private static void AppendSkipped(
        GenericRunResult result, List<WorkflowNode> nodes, HashSet<string> visited)
    {
        foreach (WorkflowNode node in nodes.Where(n => !visited.Contains(n.Id))
                     .OrderBy(n => n.Order))
            result.Trace.Add(new(node.Id, node.Type, node.Label,
                "Bỏ qua — quy trình không đi qua nhánh này, hoặc đã dừng trước đó.",
                true, "skipped", 0, null, null));
    }

    /// <summary>Fact snapshot after a step, long values truncated for history storage.</summary>
    public static Dictionary<string, object?> Snapshot(IReadOnlyDictionary<string, object?> record) =>
        record.ToDictionary(kv => kv.Key, kv => kv.Value switch
        {
            string str when str.Length > 500 => (object?)(str[..500] + "…"),
            JsonElement je => je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText(),
            var v => v
        }, StringComparer.OrdinalIgnoreCase);

    public static string DescribeSchedule(WorkflowNode node) =>
        CronSchedule.DescribeChoices(
            GetString(node, "scheduleKind"),
            (int?)(GetDecimal(node, "everyMinutes")),
            GetString(node, "time"),
            (int?)(GetDecimal(node, "weekday")));

    /// <summary>Published CRUD workflows matching entity/operation/timing, latest version per name.</summary>
    public async Task<List<(WorkflowDefinition Definition, WorkflowGraph Graph)>> PublishedCrudWorkflowsAsync(
        string tenantId, string entity, string operation, string timing, CancellationToken ct)
    {
        var definitions = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == tenantId && w.Status == "published")
            .OrderByDescending(w => w.Version).ToListAsync(ct);
        var latest = definitions.GroupBy(w => w.Name).Select(g => g.First());
        var matches = new List<(WorkflowDefinition, WorkflowGraph)>();
        foreach (WorkflowDefinition def in latest)
        {
            WorkflowGraph? graph;
            try { graph = JsonSerializer.Deserialize<WorkflowGraph>(def.GraphJson, SeedData.JsonOptions); }
            catch { continue; }
            if (graph is null) continue;
            if (!string.Equals(graph.Metadata.GetValueOrDefault("templateType"), "crud",
                    StringComparison.OrdinalIgnoreCase)) continue;
            WorkflowNode? trigger = graph.Nodes.FirstOrDefault(n => n.Type == "trigger");
            if (trigger is null) continue;
            if (!string.Equals(GetString(trigger, "entity"), entity, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(GetString(trigger, "operation"), operation, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(GetString(trigger, "timing") ?? "Before", timing, StringComparison.OrdinalIgnoreCase)) continue;
            matches.Add((def, graph));
        }
        return matches;
    }

    // ── Condition / formula evaluation (safe, no arbitrary code) ────────────
    public static bool EvaluateCondition(WorkflowNode node, IReadOnlyDictionary<string, object?> record)
    {
        string field = GetString(node, "field") ?? "";
        string op = GetString(node, "operator") ?? "eq";
        string rawValue = GetString(node, "value") ?? "";
        record.TryGetValue(field, out object? actual);

        if (op is "isEmpty") return actual is null || actual.ToString()!.Length == 0;
        if (op is "notEmpty") return actual is not null && actual.ToString()!.Length > 0;

        decimal? actualNum = ToDecimal(actual);
        decimal? valueNum = decimal.TryParse(rawValue, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal v)
            ? v : null;
        if (actualNum is { } a && valueNum is { } b)
        {
            return op switch
            {
                "eq" => a == b, "ne" => a != b, "gt" => a > b, "gte" => a >= b,
                "lt" => a < b, "lte" => a <= b, _ => false
            };
        }
        string actualStr = actual?.ToString() ?? "";
        return op switch
        {
            "eq" => string.Equals(actualStr, rawValue, StringComparison.OrdinalIgnoreCase),
            "ne" => !string.Equals(actualStr, rawValue, StringComparison.OrdinalIgnoreCase),
            "contains" => actualStr.Contains(rawValue, StringComparison.OrdinalIgnoreCase),
            "in" => rawValue.Split(',', StringSplitOptions.TrimEntries)
                .Contains(actualStr, StringComparer.OrdinalIgnoreCase),
            _ => false
        };
    }

    public static string DescribeCondition(WorkflowNode node)
    {
        string opLabel = (GetString(node, "operator") ?? "eq") switch
        {
            "eq" => "=", "ne" => "≠", "gt" => ">", "gte" => "≥", "lt" => "<", "lte" => "≤",
            "contains" => "chứa", "in" => "thuộc", "isEmpty" => "trống", "notEmpty" => "không trống",
            var o => o
        };
        return $"{GetString(node, "field")} {opLabel} {GetString(node, "value")}";
    }

    private static string DescribeTrigger(WorkflowNode node)
    {
        string kind = GetString(node, "triggerKind") ?? "crud";
        return kind switch
        {
            "schedule" => $"lịch chạy/campaign bắt đầu ({GetString(node, "schedule") ?? "thủ công"})",
            "manual" => "chạy thủ công",
            "webhook" => "webhook (payload mô phỏng)",
            _ => $"{GetString(node, "operation") ?? "Create"} {GetString(node, "entity") ?? ""} " +
                 $"({((GetString(node, "timing") ?? "Before") == "Before" ? "trước khi lưu" : "sau khi lưu")})"
        };
    }

    /// <summary>Safe arithmetic formula: numbers, field names, + - * / and parentheses.</summary>
    public static object? EvaluateFormula(string formula, IReadOnlyDictionary<string, object?> record)
    {
        formula = formula.Trim();
        if (formula.StartsWith('\'') && formula.EndsWith('\'') && formula.Length >= 2)
            return formula[1..^1];
        if (!formula.Any(c => c is '+' or '-' or '*' or '/' or '(') &&
            record.TryGetValue(formula, out object? direct))
            return direct;
        int pos = 0;
        decimal value = ParseExpression(formula, record, ref pos);
        return decimal.Round(value, 2);
    }

    private static decimal ParseExpression(string s, IReadOnlyDictionary<string, object?> record, ref int pos)
    {
        decimal left = ParseTerm(s, record, ref pos);
        while (true)
        {
            SkipSpaces(s, ref pos);
            if (pos < s.Length && s[pos] is '+' or '-')
            {
                char op = s[pos++];
                decimal right = ParseTerm(s, record, ref pos);
                left = op == '+' ? left + right : left - right;
            }
            else return left;
        }
    }

    private static decimal ParseTerm(string s, IReadOnlyDictionary<string, object?> record, ref int pos)
    {
        decimal left = ParseFactor(s, record, ref pos);
        while (true)
        {
            SkipSpaces(s, ref pos);
            if (pos < s.Length && s[pos] is '*' or '/')
            {
                char op = s[pos++];
                decimal right = ParseFactor(s, record, ref pos);
                left = op == '*' ? left * right : right == 0 ? 0 : left / right;
            }
            else return left;
        }
    }

    private static decimal ParseFactor(string s, IReadOnlyDictionary<string, object?> record, ref int pos)
    {
        SkipSpaces(s, ref pos);
        if (pos >= s.Length) return 0m;
        if (s[pos] == '(')
        {
            pos++;
            decimal v = ParseExpression(s, record, ref pos);
            SkipSpaces(s, ref pos);
            if (pos < s.Length && s[pos] == ')') pos++;
            return v;
        }
        if (s[pos] == '-') { pos++; return -ParseFactor(s, record, ref pos); }
        int start = pos;
        while (pos < s.Length && (char.IsLetterOrDigit(s[pos]) || s[pos] is '.' or '_')) pos++;
        string token = s[start..pos];
        if (decimal.TryParse(token, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal num))
            return num;
        return record.TryGetValue(token, out object? fv) ? ToDecimal(fv) ?? 0m : 0m;
    }

    private static void SkipSpaces(string s, ref int pos)
    {
        while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
    }

    public static decimal? ToDecimal(object? value) => value switch
    {
        null => null,
        decimal d => d,
        int i => i,
        long l => l,
        double db => (decimal)db,
        JsonElement je when je.ValueKind == JsonValueKind.Number => je.GetDecimal(),
        string s when decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal d) => d,
        _ => null
    };

    public static Dictionary<string, object?> NormalizeRecord(
        IReadOnlyDictionary<string, JsonElement> input)
    {
        var record = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, JsonElement v) in input)
        {
            record[key] = v.ValueKind switch
            {
                JsonValueKind.Number => v.GetDecimal(),
                JsonValueKind.String => v.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => v.GetRawText()
            };
        }
        return record;
    }

    public static Dictionary<string, object?> ParseRecordJson(string json)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, SeedData.JsonOptions)
                   ?? new();
        return NormalizeRecord(dict);
    }

    private async Task AddOutboxAsync(Context ctx, string kind, string recipient,
        string subject, string body, CancellationToken ct)
    {
        db.Outbox.Add(new OutboxEntry
        {
            TenantId = ctx.TenantId, Kind = kind, Recipient = recipient,
            Subject = subject, Body = body
        });
        await db.SaveChangesAsync(ct);
    }

    private static string RenderTemplate(string template, IReadOnlyDictionary<string, object?> record)
    {
        string result = template;
        foreach ((string key, object? value) in record)
            result = result.Replace("{" + key + "}", value?.ToString() ?? "",
                StringComparison.OrdinalIgnoreCase);
        return result;
    }

    private static string FormatValue(object? value) => value switch
    {
        null => "(trống)",
        decimal d => d.ToString("N2", CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };

    public static string? GetString(WorkflowNode node, string key) =>
        node.Config.TryGetValue(key, out JsonElement v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString()
              : v.ValueKind == JsonValueKind.Number ? v.GetRawText()
              : v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean().ToString()
              : null
            : null;

    public static bool GetBool(WorkflowNode node, string key) =>
        node.Config.TryGetValue(key, out JsonElement v) &&
        (v.ValueKind == JsonValueKind.True ||
         (v.ValueKind == JsonValueKind.String &&
          bool.TryParse(v.GetString(), out bool b) && b));

    public static decimal? GetDecimal(WorkflowNode node, string key) =>
        node.Config.TryGetValue(key, out JsonElement v)
            ? v.ValueKind == JsonValueKind.Number ? v.GetDecimal()
              : v.ValueKind == JsonValueKind.String &&
                decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal d)
                ? d : null
            : null;
}
