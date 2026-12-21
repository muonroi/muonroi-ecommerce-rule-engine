using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;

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
/// Notifications send for real when the tenant has a vault credential
/// (SMTP email / Slack webhook via Muonroi Integration connectors);
/// without one they fall back to the outbox with an explicit effect text.
/// Credential secrets are decrypted in-memory at send time only and never
/// written to the record, trace, outbox or logs.
/// </summary>
public sealed class DynamicWorkflowEngine(AppDbContext db, HttpNodeExecutor? httpExecutor = null,
    IDecisionTableExecutor? tableExecutor = null, StudioPdfRenderer? pdfRenderer = null,
    CredentialVaultService? vault = null, INotificationSender? notificationSender = null)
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
                    // Vault credential (optional): resolve name for the
                    // effect text; the secret header is attached server-side
                    // at send time and never enters the record/trace.
                    string credentialIdText = (GetString(current, "credentialId") ?? "").Trim();
                    TenantCredential? httpCredential = null;
                    Dictionary<string, string>? httpCredentialValues = null;
                    string? credentialError = null;
                    if (credentialIdText.Length > 0)
                    {
                        if (vault is null || !int.TryParse(credentialIdText, out int credentialId))
                        {
                            credentialError = "Khoá kết nối đã chọn không còn tồn tại. " +
                                "Hãy mở bước gọi API và chọn lại khoá trong mục Kết nối & khoá.";
                        }
                        else
                        {
                            var resolved = await vault.ResolveAsync(ctx.TenantId, credentialId,
                                CredentialVaultService.TypeHttpHeader, ct);
                            if (resolved is null)
                                credentialError = "Không dùng được khoá kết nối đã chọn (khoá đã bị xoá, " +
                                    "thuộc shop khác, hoặc không giải mã được). Hãy chọn lại khoá " +
                                    "trong bước gọi API, hoặc tạo khoá mới ở mục Kết nối & khoá.";
                            else
                                (httpCredential, httpCredentialValues) = resolved.Value;
                        }
                    }
                    var httpConfig = new HttpNodeExecutor.NodeConfig(
                        GetString(current, "method") ?? "GET",
                        GetString(current, "url") ?? "",
                        GetString(current, "headers"),
                        GetString(current, "body"),
                        (int)(GetDecimal(current, "timeoutSeconds") ?? 15),
                        (int)(GetDecimal(current, "retry") ?? 0),
                        GetBool(current, "continueOnError"),
                        httpCredentialValues is null ? null
                            : (httpCredentialValues.GetValueOrDefault("headerName") ?? "Authorization",
                               httpCredentialValues.GetValueOrDefault("headerValue") ?? ""));
                    string credentialNote = httpCredential is null ? ""
                        : $" kèm khoá kết nối “{httpCredential.Name}” (••••{httpCredential.Last4})";
                    if (ctx.DryRun)
                    {
                        effect = credentialError is not null
                            ? $"Sẽ gọi API {httpConfig.Method} " +
                              $"{HttpNodeExecutor.Substitute(httpConfig.Url, record, maskEnv: true)} " +
                              $"nhưng {credentialError}"
                            : $"Sẽ gọi API {httpConfig.Method} " +
                              $"{HttpNodeExecutor.Substitute(httpConfig.Url, record, maskEnv: true)}" +
                              $"{credentialNote} (chạy thử nên chưa gọi thật; bấm “Chạy thật ngay” để gọi).";
                        if (credentialError is not null)
                        {
                            ok = false; status = "error"; stepError = credentialError;
                            result.HasErrors = true;
                        }
                        break;
                    }
                    if (credentialError is not null)
                    {
                        effect = credentialError;
                        ok = false; status = "error"; stepError = credentialError;
                        result.HasErrors = true;
                        if (httpConfig.ContinueOnError)
                            effect += " Quy trình vẫn chạy tiếp vì bạn bật “tiếp tục khi lỗi”.";
                        else { result.Failed = true; result.ErrorMessage = credentialError; stopRun = true; }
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
                        effect = $"Đã gọi API {httpConfig.Method} {http.DisplayUrl}{credentialNote} → HTTP {http.StatusCode}" +
                                 (http.Attempts > 1 ? $" (sau {http.Attempts} lần thử)" : "") + ".";
                        result.Actions.Add(effect);
                    }
                    else
                    {
                        effect = $"Gọi API {httpConfig.Method} {http.DisplayUrl}{credentialNote} thất bại: {http.Error}";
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
                    effect = $"Điều kiện {DescribeCondition(current, record)} → {(matched ? "ĐÚNG" : "SAI")}.";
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
                    // {fact} placeholders render like notification messages.
                    string subject = RenderTemplate(
                        GetString(current, "message") ?? "Yêu cầu duyệt", record);
                    if (record.ContainsKey("status")) record["status"] = "pending-approval";
                    effect = ctx.DryRun
                        ? $"Sẽ tạo yêu cầu duyệt: {subject}."
                        : $"Đã tạo yêu cầu duyệt: {subject}.";
                    if (!ctx.DryRun) await AddOutboxAsync(ctx, "approval", "approver", subject,
                        $"Entity {ctx.Entity} ({ctx.Operation}): {WorkflowRunService.MaskedJson(record)}", ct);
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
                    (effect, ok, stepError) = await RunNotificationAsync(current, record, ctx, ct);
                    if (!ok)
                    {
                        status = "error";
                        result.HasErrors = true;
                        // A failed send does not stop the workflow; the step
                        // is marked error so history shows it clearly.
                    }
                    result.Actions.Add(effect);
                    break;
                }
                case "generatePdf":
                {
                    (effect, ok, stepError) = await RunGeneratePdfAsync(current, record, ctx, ct);
                    if (!ok)
                    {
                        status = "error";
                        result.HasErrors = true;
                        result.Failed = true;
                        result.ErrorMessage = stepError;
                        stopRun = true;
                    }
                    else result.Actions.Add(effect);
                    break;
                }
                case "decisionTable":
                {
                    (effect, ok, stepError) = await RunDecisionTableAsync(current, record, ctx, ct);
                    if (!ok)
                    {
                        status = "error";
                        result.HasErrors = true;
                        result.Failed = true;
                        result.ErrorMessage = stepError;
                        stopRun = true;
                    }
                    else result.Actions.Add(effect);
                    break;
                }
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

    /// <summary>
    /// Real FEEL decision-table lookup (also in dry-run: read-only).
    /// Inputs come from inputMapping lines "column=fact" (empty mapping =
    /// same-named facts); outputs are written back to the record by output
    /// column name, plus decisionTableMatched / decisionTableRow.
    /// Tenant table wins, "default" tenant is the fallback.
    /// </summary>
    private async Task<(string Effect, bool Ok, string? Error)> RunDecisionTableAsync(
        WorkflowNode node, Dictionary<string, object?> record, Context ctx, CancellationToken ct)
    {
        string tableId = (GetString(node, "tableId") ?? "").Trim();
        if (tableId.Length == 0)
        {
            string msg = "Bước bảng quyết định chưa chọn bảng. Hãy bấm vào bước và chọn bảng quyết định.";
            return (msg, false, msg);
        }
        if (tableExecutor is null)
        {
            string msg = "Bảng quyết định chưa sẵn sàng trên máy chủ này.";
            return (msg, false, msg);
        }
        DecisionTableRecord? tableRecord =
            await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == ctx.TenantId && t.TableId == tableId, ct)
            ?? await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == "default" && t.TableId == tableId, ct);
        if (tableRecord is null)
        {
            string msg = $"Không tìm thấy bảng quyết định '{tableId}'. " +
                         "Hãy kiểm tra lại bảng đã chọn trong bước này.";
            return (msg, false, msg);
        }
        try
        {
            DecisionTable table = JsonSerializer.Deserialize<DecisionTable>(
                    tableRecord.TableJson, SeedData.JsonOptions)
                ?? throw new InvalidOperationException("Bảng quyết định bị hỏng dữ liệu.");
            var mapping = ParseInputMapping(GetString(node, "inputMapping"));
            var inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (DecisionTableColumn column in table.InputColumns)
            {
                string factName = mapping.GetValueOrDefault(column.Name, column.Name);
                record.TryGetValue(factName, out object? value);
                inputs[column.Name] = NormalizeFactValue(value);
            }
            DecisionTableExecutionResult exec =
                await tableExecutor.ExecuteAsync(table, inputs, ct);
            record["decisionTableMatched"] = exec.Matched;
            record["decisionTableRow"] = exec.MatchedRowIds.FirstOrDefault();
            if (!exec.Matched || exec.Outputs.Count == 0)
                return ($"Bảng quyết định '{tableRecord.Name}' không khớp dòng nào " +
                        "với dữ liệu hiện tại.", true, null);
            var written = new List<string>();
            foreach (var rowOutput in exec.Outputs)
                foreach ((string key, object? value) in rowOutput.Outputs)
                {
                    object? normalized = NormalizeFactValue(value);
                    record[key] = normalized;
                    string text = $"{key} = {FormatValue(normalized)}";
                    if (!written.Contains(text)) written.Add(text);
                }
            string row = exec.MatchedRowIds.FirstOrDefault() ?? "-";
            return ($"Bảng quyết định '{tableRecord.Name}' khớp dòng '{row}': " +
                    $"{string.Join(", ", written)}.", true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string msg = $"Bảng quyết định '{tableRecord.Name}' chạy lỗi: {ex.Message}";
            return (msg, false, msg);
        }
    }

    /// <summary>
    /// Notification step: real email (SMTP) / Slack send when the tenant has
    /// a vault credential — the one selected on the node, else the first of
    /// that type (this is what makes campaigns send real email once SMTP is
    /// configured). Without a credential the message goes to the outbox with
    /// an explicit "chưa gửi thật" effect. Dry-run never sends. A send
    /// failure marks the step error but does not stop the workflow.
    /// Facts written: notificationChannel, notificationSent (real send ok),
    /// notificationOutbox (fell back to outbox).
    /// </summary>
    private async Task<(string Effect, bool Ok, string? Error)> RunNotificationAsync(
        WorkflowNode node, Dictionary<string, object?> record, Context ctx, CancellationToken ct)
    {
        string channel = (GetString(node, "channel") ?? "email").Trim().ToLowerInvariant();
        string body = RenderTemplate(GetString(node, "message") ?? "Thông báo từ {name}", record);
        string subject = RenderTemplate(
            GetString(node, "subject") ?? "Thông báo từ Muonroi Studio", record);
        string recipient = RenderTemplate(GetString(node, "to") ?? "", record).Trim();
        if (recipient.Length == 0)
            recipient = record.TryGetValue("email", out object? em) && em is not null
                ? em.ToString()! : (record.TryGetValue("name", out object? nm) ? nm?.ToString() ?? "" : "");
        string channelLabel = channel switch
        {
            "email" => "email", "slack" => "Slack", "sms" => "SMS", "zalo" => "Zalo",
            _ => channel
        };
        record["notificationChannel"] = channel;
        record["notificationSent"] = false;
        record["notificationOutbox"] = false;

        if (channel is not ("email" or "slack"))
        {
            string toPart = string.IsNullOrWhiteSpace(recipient) ? "" : $" tới {recipient}";
            if (!ctx.DryRun)
            {
                await AddOutboxAsync(ctx, "notification", recipient, $"[{channel}] Thông báo", body, ct);
                record["notificationOutbox"] = true;
            }
            return (ctx.DryRun
                ? $"Sẽ ghi hộp thư đi {channelLabel}{toPart}: {body} (kênh này chưa gửi thật)."
                : $"Đã ghi hộp thư đi {channelLabel}{toPart}: {body} (kênh này chưa gửi thật).",
                true, null);
        }

        string credentialType = channel == "email"
            ? CredentialVaultService.TypeSmtp : CredentialVaultService.TypeSlackWebhook;
        string selectedId = (GetString(node,
            channel == "email" ? "smtpCredentialId" : "slackCredentialId") ?? "").Trim();
        TenantCredential? credential = null;
        Dictionary<string, string>? values = null;
        string? credentialProblem = null;
        if (vault is not null)
        {
            if (selectedId.Length > 0)
            {
                if (int.TryParse(selectedId, out int id))
                {
                    var resolved = await vault.ResolveAsync(ctx.TenantId, id, credentialType, ct);
                    if (resolved is not null) (credential, values) = resolved.Value;
                }
                if (credential is null)
                    credentialProblem = "khoá kết nối đã chọn không dùng được (đã xoá, thuộc shop khác " +
                                        "hoặc không giải mã được)";
            }
            else
            {
                credential = await vault.FirstOfTypeAsync(ctx.TenantId, credentialType, ct);
                if (credential is not null)
                {
                    values = vault.TryGetValues(credential);
                    if (values is null)
                    {
                        credentialProblem = $"khoá “{credential.Name}” không giải mã được " +
                                            "(Vault__Key của máy chủ có thể đã thay đổi)";
                        credential = null;
                    }
                }
            }
        }

        if (credential is null || values is null || notificationSender is null)
        {
            string reason = credentialProblem is not null
                ? $"vì {credentialProblem}"
                : channel == "email"
                    ? "vì shop chưa có khoá email SMTP (thêm ở mục Kết nối & khoá để gửi thật)"
                    : "vì shop chưa có khoá Slack webhook (thêm ở mục Kết nối & khoá để gửi thật)";
            string toPart = channel == "email" && !string.IsNullOrWhiteSpace(recipient)
                ? $" tới {recipient}" : "";
            if (!ctx.DryRun)
            {
                await AddOutboxAsync(ctx, "notification", recipient, $"[{channel}] Thông báo", body, ct);
                record["notificationOutbox"] = true;
            }
            return (ctx.DryRun
                ? $"Sẽ ghi hộp thư đi {channelLabel}{toPart}: {body} (chưa gửi thật {reason})."
                : $"Đã ghi hộp thư đi {channelLabel}{toPart}: {body} (chưa gửi thật {reason}).",
                credentialProblem is null, credentialProblem);
        }

        if (channel == "email" && !recipient.Contains('@'))
        {
            string msg = "Chưa gửi được email vì chưa có địa chỉ người nhận hợp lệ " +
                         "(trường email của dữ liệu đang trống).";
            if (!ctx.DryRun)
            {
                await AddOutboxAsync(ctx, "notification", recipient, "[email] Thông báo", body, ct);
                record["notificationOutbox"] = true;
            }
            return (msg + " Nội dung đã ghi vào hộp thư đi.", false, msg);
        }

        string via = $"qua khoá “{credential.Name}” (••••{credential.Last4})";
        if (ctx.DryRun)
            return (channel == "email"
                ? $"Sẽ gửi email thật {via} tới {recipient}: {subject} — {body} (chạy thử nên chưa gửi)."
                : $"Sẽ gửi Slack thật {via}: {body} (chạy thử nên chưa gửi).", true, null);

        NotificationSendResult sent = channel == "email"
            ? await notificationSender.SendEmailAsync(
                ctx.TenantId, credential, values, recipient, subject, body, ct)
            : await notificationSender.SendSlackAsync(
                ctx.TenantId, credential, values, body, ct);
        if (sent.Success)
        {
            record["notificationSent"] = true;
            await AddOutboxAsync(ctx, "notification", recipient,
                channel == "email" ? $"[email đã gửi thật] {subject}" : "[Slack đã gửi thật]",
                body, ct);
            return (channel == "email"
                ? $"Đã gửi email thật {via} tới {recipient}: {subject} — {body}"
                : $"Đã gửi Slack thật {via}: {body}", true, null);
        }
        await AddOutboxAsync(ctx, "notification", recipient, $"[{channel}] Thông báo (gửi lỗi)", body, ct);
        record["notificationOutbox"] = true;
        return (sent.Error ?? "Gửi thông báo thất bại.", false, sent.Error);
    }

    /// <summary>Parse "column=fact" lines (newline or ';' separated).</summary>
    public static Dictionary<string, string> ParseInputMapping(string? mapping)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(mapping)) return result;
        foreach (string line in mapping.Split(['\n', ';'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string column = line[..eq].Trim();
            string fact = line[(eq + 1)..].Trim();
            if (column.Length > 0 && fact.Length > 0) result[column] = fact;
        }
        return result;
    }

    /// <summary>Normalize fact/output values for FEEL and the record:
    /// JsonElement unwrapped, floating point becomes decimal (0.05 stays 0.05).</summary>
    public static object? NormalizeFactValue(object? value) => value switch
    {
        null => null,
        JsonElement je => je.ValueKind switch
        {
            JsonValueKind.Number => je.GetDecimal(),
            JsonValueKind.String => je.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => je.GetRawText()
        },
        double d => Convert.ToDecimal(d, CultureInfo.InvariantCulture),
        float f => Convert.ToDecimal(f, CultureInfo.InvariantCulture),
        int i => (decimal)i,
        long l => (decimal)l,
        _ => value
    };

    /// <summary>
    /// Real PDF generation from current facts. Template chosen by templateId
    /// (numeric id or name, tenant first then "default" fallback); empty or
    /// unknown falls back to the default template for documentType.
    /// Dry-run renders for real (to report size) but stores nothing.
    /// Real runs store the file and expose pdfFileId/pdfDownloadUrl/pdfBytes.
    /// </summary>
    private async Task<(string Effect, bool Ok, string? Error)> RunGeneratePdfAsync(
        WorkflowNode node, Dictionary<string, object?> record, Context ctx, CancellationToken ct)
    {
        string docType = (GetString(node, "documentType") ?? "invoice").Trim();
        if (docType.Length == 0) docType = "invoice";
        string templateId = (GetString(node, "templateId") ?? "").Trim();
        if (pdfRenderer is null)
        {
            string msg = "Tạo PDF chưa sẵn sàng trên máy chủ này.";
            return (msg, false, msg);
        }
        try
        {
            PdfTemplate template;
            string templateName;
            bool usedFallback = false;
            PdfTemplateDefinition? def = null;
            if (templateId.Length > 0)
            {
                bool numeric = int.TryParse(templateId, out int templateNumericId);
                var candidates = await db.PdfTemplates.AsNoTracking()
                    .Where(t => (t.TenantId == ctx.TenantId || t.TenantId == "default") &&
                                (numeric ? t.Id == templateNumericId : t.Name == templateId))
                    .OrderByDescending(t => t.Version).ToListAsync(ct);
                def = candidates.FirstOrDefault(t => t.TenantId == ctx.TenantId)
                      ?? candidates.FirstOrDefault();
            }
            if (def is not null)
            {
                template = JsonSerializer.Deserialize<PdfTemplate>(
                        def.TemplateJson, SeedData.JsonOptions)
                    ?? StudioDefaults.DefaultPdfTemplate(docType);
                templateName = def.Name;
                if (string.IsNullOrWhiteSpace(template.DocumentType))
                    template.DocumentType = docType;
            }
            else
            {
                template = StudioDefaults.DefaultPdfTemplate(docType);
                templateName = template.Name;
                usedFallback = templateId.Length > 0;
            }

            Shop? shop = await db.Shops.AsNoTracking()
                .FirstOrDefaultAsync(s => s.TenantId == ctx.TenantId, ct)
                ?? await db.Shops.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.TenantId == "default", ct);
            var shopSettings = shop is null
                ? new ShopSettings(ctx.TenantId, "Muonroi Store", "#0c6b6b", "USD",
                    1000m, 0.40m, 60)
                : new ShopSettings(shop.TenantId, shop.ShopName, shop.BrandColor,
                    shop.Currency, shop.HighValueThreshold, shop.MaxDiscountRate,
                    shop.ReviewRiskScoreThreshold);

            (byte[] bytes, _) = await pdfRenderer.RenderFromFactsAsync(
                template, record, shopSettings, ct);
            string sizeKb = (bytes.Length / 1024.0).ToString("0.#", CultureInfo.InvariantCulture);
            string fallbackNote = usedFallback
                ? " (không tìm thấy mẫu đã chọn nên dùng mẫu mặc định)" : "";
            record["pdfBytes"] = bytes.Length;
            record["pdfTemplateName"] = templateName;
            if (ctx.DryRun)
                return ($"Sẽ tạo PDF {PdfTypeLabel(docType)} theo mẫu '{templateName}'" +
                        $"{fallbackNote}, dung lượng khoảng {sizeKb} KB. " +
                        "Chạy thử nên chưa lưu file.", true, null);

            var file = new GeneratedPdfFile
            {
                TenantId = ctx.TenantId,
                FileName = $"{SanitizeFilePart(docType)}-{DateTime.UtcNow:yyyyMMddHHmmss}.pdf",
                TemplateName = templateName,
                DocumentType = docType,
                Bytes = bytes
            };
            db.GeneratedPdfFiles.Add(file);
            await db.SaveChangesAsync(ct);
            string downloadUrl = $"/api/studio/pdf-files/{file.Id}";
            record["pdfFileId"] = file.Id.ToString();
            record["pdfDownloadUrl"] = downloadUrl;
            record["pdfBytes"] = bytes.Length;
            await AddOutboxAsync(ctx, "pdf", ctx.Entity,
                $"PDF {PdfTypeLabel(docType)} — {templateName}",
                $"Đã tạo PDF theo mẫu '{templateName}' ({sizeKb} KB). Tải tại: {downloadUrl}", ct);
            return ($"Đã tạo PDF {PdfTypeLabel(docType)} theo mẫu '{templateName}'" +
                    $"{fallbackNote} ({sizeKb} KB). Tải tại: {downloadUrl}", true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string msg = $"Tạo PDF lỗi: {ex.Message}";
            return (msg, false, msg);
        }
    }

    private static string PdfTypeLabel(string docType) => docType switch
    {
        "quotation" => "báo giá",
        "decision-report" => "báo cáo quyết định",
        _ => "hoá đơn"
    };

    private static string SanitizeFilePart(string value)
    {
        string cleaned = new(value.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        return cleaned.Length > 0 ? cleaned : "document";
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
        // {{fact}} in the comparison value resolves against current facts,
        // so a condition can compare two fields (total >= {{minTotal}}).
        string rawValue = ResolveDoubleBrace(GetString(node, "value") ?? "", record);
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

    public static string DescribeCondition(WorkflowNode node,
        IReadOnlyDictionary<string, object?>? record = null)
    {
        string opLabel = (GetString(node, "operator") ?? "eq") switch
        {
            "eq" => "=", "ne" => "≠", "gt" => ">", "gte" => "≥", "lt" => "<", "lte" => "≤",
            "contains" => "chứa", "in" => "thuộc", "isEmpty" => "trống", "notEmpty" => "không trống",
            var o => o
        };
        string value = GetString(node, "value") ?? "";
        if (record is not null) value = ResolveDoubleBrace(value, record);
        return $"{GetString(node, "field")} {opLabel} {value}";
    }

    /// <summary>Replace {{fact}} placeholders with current fact values.</summary>
    public static string ResolveDoubleBrace(string template,
        IReadOnlyDictionary<string, object?> record)
    {
        string result = template;
        foreach ((string key, object? value) in record)
            result = result.Replace("{{" + key + "}}", FormatFactForTemplate(value),
                StringComparison.OrdinalIgnoreCase);
        return result;
    }

    private static string FormatFactForTemplate(object? value) => value switch
    {
        null => "",
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        double db => db.ToString(CultureInfo.InvariantCulture),
        JsonElement je => je.ValueKind == JsonValueKind.String
            ? je.GetString() ?? "" : je.GetRawText(),
        _ => value.ToString() ?? ""
    };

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

    /// <summary>Render {fact} (and {{fact}}) placeholders in messages.</summary>
    public static string RenderTemplate(string template,
        IReadOnlyDictionary<string, object?> record)
    {
        string result = ResolveDoubleBrace(template, record);
        foreach ((string key, object? value) in record)
            result = result.Replace("{" + key + "}", FormatFactForTemplate(value),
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
