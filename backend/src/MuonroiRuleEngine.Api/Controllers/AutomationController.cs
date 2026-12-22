using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Phase 3 automation APIs:
///  - POST /api/hooks/{workflowKey}: public webhook trigger (unguessable key,
///    optional secret). Signed requests (X-Muonroi-Signature HMAC-SHA256 +
///    X-Muonroi-Timestamp, replay-rejected) are the recommended auth; the
///    legacy X-Webhook-Secret header is still accepted. See
///    docs/WEBHOOK-SECURITY.md. Only published workflows with a
///    webhook-trigger node respond; payload becomes input facts.
///  - GET /api/studio/runs[/{id}]: per-step execution history.
///  - POST /api/studio/runs/manual: "Chạy thật ngay" (ApiKey-protected like
///    campaigns/run when an ApiKey is configured).
/// </summary>
[ApiController]
public sealed partial class AutomationController(
    AppDbContext db, WorkflowRunService runService, TenantScope tenantScope,
    BillingService billing, WebhookReplayCache replayCache, AuditService audit,
    Muonroi.Logging.Abstractions.IMLog<AutomationController> log) : ControllerBase
{
    private const int MaxWebhookPayloadBytes = 256 * 1024;

    [HttpPost("api/hooks/{workflowKey}")]
    public async Task<IActionResult> Webhook(string workflowKey, CancellationToken ct)
    {
        if (Request.ContentLength is > MaxWebhookPayloadBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { error = "Dữ liệu gửi tới webhook quá lớn (tối đa 256 KB)." });

        // Latest published version carrying this key.
        WorkflowDefinition? def = await db.Workflows.AsNoTracking()
            .Where(w => w.WebhookKey == workflowKey && w.Status == "published")
            .OrderByDescending(w => w.Version)
            .FirstOrDefaultAsync(ct);
        if (def is null)
            return NotFound(new { error = "Địa chỉ webhook không tồn tại hoặc quy trình chưa xuất bản." });

        WorkflowGraph? graph;
        try { graph = JsonSerializer.Deserialize<WorkflowGraph>(def.GraphJson, SeedData.JsonOptions); }
        catch { graph = null; }
        WorkflowNode? trigger = graph?.Nodes.FirstOrDefault(n => n.Type == "webhook-trigger");
        if (graph is null || trigger is null)
            return NotFound(new { error = "Quy trình này không nhận webhook." });
        // P5 trigger source: a workflow set to data-only must not run from
        // a webhook call (and vice versa the data path checks its side).
        if (!DataTriggerService.SourceIncludesWebhook(
                DataTriggerService.TriggerSourceOf(trigger)))
            return NotFound(new
            {
                error = "Quy trình này chỉ chạy khi có đơn/dữ liệu mới trong Dữ liệu, " +
                        "không nhận webhook. Muốn nhận cả webhook, hãy mở bước bắt đầu, " +
                        "đổi “Nguồn kích hoạt” thành “Cả hai” rồi xuất bản lại."
            });

        // Body first (capped): the HMAC signature covers the raw bytes, so
        // auth needs them. 256 KB cap keeps unauthenticated reads bounded.
        string body = await ReadBodyCappedAsync(ct);
        if (body.Length > MaxWebhookPayloadBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { error = "Dữ liệu gửi tới webhook quá lớn (tối đa 256 KB)." });

        string? secret = DynamicWorkflowEngine.GetString(trigger, "secret");
        if (!string.IsNullOrEmpty(secret))
        {
            string signature = Request.Headers[WebhookSignature.SignatureHeader].ToString();
            if (!string.IsNullOrWhiteSpace(signature))
            {
                // Signed request: signature + fresh timestamp + no replay.
                // A bad signature never downgrades to the legacy check.
                WebhookSignature.Verdict verdict = WebhookSignature.Verify(
                    secret,
                    Request.Headers[WebhookSignature.TimestampHeader].ToString(),
                    signature, body, DateTimeOffset.UtcNow, replayCache,
                    scope: workflowKey);
                if (verdict != WebhookSignature.Verdict.Ok)
                    return Unauthorized(new
                    {
                        error = verdict switch
                        {
                            WebhookSignature.Verdict.MissingTimestamp =>
                                "Thiếu header X-Muonroi-Timestamp (thời gian gửi, dạng unix giây) đi kèm chữ ký webhook.",
                            WebhookSignature.Verdict.StaleTimestamp =>
                                "X-Muonroi-Timestamp lệch quá 5 phút so với giờ máy chủ. Hãy đồng bộ giờ và ký lại với thời gian mới.",
                            WebhookSignature.Verdict.Replay =>
                                "Chữ ký webhook này đã được dùng rồi (chống gửi lại/replay). Mỗi lần gửi hãy ký lại với X-Muonroi-Timestamp mới.",
                            _ =>
                                "Chữ ký webhook (X-Muonroi-Signature) không khớp. Hãy ký HMAC-SHA256 bằng khoá bí mật trên chuỗi \"<timestamp>.<nội dung JSON gốc>\"."
                        }
                    });
            }
            else if (!WebhookSignature.LegacySecretMatches(
                         secret,
                         Request.Headers[WebhookSignature.LegacySecretHeader].ToString()))
            {
                return Unauthorized(new
                {
                    error = "Thiếu hoặc sai khoá bí mật webhook. Gửi header X-Webhook-Secret, " +
                            "hoặc an toàn hơn: ký HMAC với X-Muonroi-Signature + X-Muonroi-Timestamp."
                });
            }
        }

        Dictionary<string, object?> facts = PayloadToFacts(body);
        // Same threshold semantics as data triggers: originalTotal is the
        // order value before promotion; default it from total.
        if (!facts.ContainsKey("originalTotal") &&
            facts.TryGetValue("total", out object? totalFact) && totalFact is not null)
            facts["originalTotal"] = totalFact;
        facts["triggerSource"] = "webhook";
        // Payload size + source only — never the payload itself (may hold PII/secrets).
        log.Info("Webhook received for workflow {WorkflowName}: {PayloadBytes} bytes from {SourceIp}",
            def.Name, body.Length, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        // P5: webhook runs count toward the monthly run quota like every
        // other source; exhausted quota blocks with audit + log instead
        // of silently running past the plan limit. The gate serializes
        // check + run + history persist against parallel calls.
        WorkflowRun run;
        GenericRunResult result;
        using (await QuotaGate.AcquireAsync(ct))
        {
            BillingService.QuotaCheck quota = await billing.CheckAsync(def.TenantId, "run", ct);
            if (!quota.Allowed)
            {
                await audit.RecordAsync(def.TenantId, "", "quota.blocked",
                    $"Quy trình “{def.Name}” chưa chạy từ webhook: {quota.ErrorVi}",
                    targetType: "WorkflowRun", targetId: def.Id.ToString(), ct: ct);
                log.Warn("Webhook run blocked by quota: workflow {WorkflowName}", def.Name);
                return StatusCode(StatusCodes.Status403Forbidden, new { error = quota.ErrorVi });
            }
            await billing.RecordRunAsync(def.TenantId, ct);
            (run, result) = await runService.ExecuteAndRecordAsync(
                def, graph, def.TenantId, def.Name, "webhook", facts, "automation", "Webhook", ct);
        }
        // Enough for the Studio "Gửi thử" (send test) button: run id, final
        // status, per-step trace summary and masked output facts. The
        // webhook secret is never echoed here, in logs, or in run history.
        var trace = result.Trace.Select(t => new
        {
            nodeId = t.NodeId, label = t.Label, type = t.Type,
            status = t.Status, effectText = t.EffectText, error = t.Error
        }).ToList();
        return Ok(new
        {
            runId = run.Id,
            workflow = def.Name,
            status = run.Status,
            durationMs = run.DurationMs,
            error = run.Error,
            trace,
            steps = trace,
            output = JsonDocument.Parse(run.OutputJson).RootElement
        });
    }

    private async Task<string> ReadBodyCappedAsync(CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var buffer = new char[8192];
        var builder = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            builder.Append(buffer, 0, read);
            if (builder.Length > MaxWebhookPayloadBytes) break;
        }
        return builder.ToString();
    }

    /// <summary>Top-level JSON fields become facts (safe names); nested values
    /// are kept as JSON strings. Non-JSON bodies land in rawBody.</summary>
    public static Dictionary<string, object?> PayloadToFacts(string body)
    {
        var facts = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(body)) return facts;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    string safe = SafeNameRegex().Replace(prop.Name, "_");
                    if (safe.Length == 0) continue;
                    facts[safe] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.Number => prop.Value.TryGetDecimal(out decimal d)
                            ? d : (object?)prop.Value.GetRawText(),
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null => null,
                        _ => prop.Value.GetRawText()
                    };
                }
                return facts;
            }
            facts["payload"] = doc.RootElement.GetRawText();
            return facts;
        }
        catch (JsonException)
        {
            facts["rawBody"] = body.Length > 4000 ? body[..4000] : body;
            return facts;
        }
    }

    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex SafeNameRegex();

    // ── Run history ──────────────────────────────────────────────────────────
    [HttpGet("api/studio/runs")]
    public async Task<IActionResult> Runs(
        [FromQuery] string tenantId = "default", [FromQuery] int? workflowId = null,
        [FromQuery][Range(1, 200)] int take = 50, CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        IQueryable<WorkflowRun> query = db.WorkflowRuns.AsNoTracking()
            .Where(r => r.TenantId == tenantId);
        if (workflowId is { } id) query = query.Where(r => r.WorkflowId == id);
        var runs = await query.OrderByDescending(r => r.StartedAt)
            .Take(Math.Clamp(take, 1, 200)).ToListAsync(ct);
        return Ok(runs.Select(RunSummaryDto));
    }

    [HttpGet("api/studio/runs/{id:guid}")]
    public async Task<IActionResult> RunById(Guid id, CancellationToken ct)
    {
        WorkflowRun? run = await db.WorkflowRuns.AsNoTracking()
            .Include(r => r.Steps)
            .FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return NotFound(new { error = "Không tìm thấy lượt chạy này." });
        IActionResult? rowError = await tenantScope.CheckRowAsync(db, HttpContext, run.TenantId, ct);
        if (rowError is not null) return rowError;
        return Ok(new
        {
            run.Id, run.TenantId, run.WorkflowId, run.WorkflowName, run.WorkflowVersion,
            run.TriggerType, run.Status, run.StartedAt, run.FinishedAt, run.DurationMs,
            run.CreatedBy, run.Error,
            Input = JsonDocument.Parse(run.InputJson).RootElement,
            Output = JsonDocument.Parse(run.OutputJson).RootElement,
            Steps = run.Steps.OrderBy(s => s.StepIndex).Select(s => new
            {
                s.StepIndex, s.NodeId, s.NodeType, s.Label, s.Status, s.DurationMs,
                s.EffectText, s.Error,
                Output = JsonDocument.Parse(s.OutputJson).RootElement
            })
        });
    }

    private static object RunSummaryDto(WorkflowRun r) => new
    {
        r.Id, r.TenantId, r.WorkflowId, r.WorkflowName, r.WorkflowVersion,
        r.TriggerType, r.Status, r.StartedAt, r.FinishedAt, r.DurationMs, r.CreatedBy, r.Error
    };

    // ── Manual real run ──────────────────────────────────────────────────────
    [HttpPost("api/studio/runs/manual")]
    public async Task<IActionResult> ManualRun([FromBody] ManualRunRequest input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        input.TenantId = scope.TenantId!;
        string? error = StudioController.ValidateAutomationGraph(input.Graph);
        if (error is not null) return BadRequest(new { error });
        BillingService.QuotaCheck quota = await billing.CheckAsync(input.TenantId, "run", ct);
        if (!quota.Allowed)
        {
            await audit.RecordAsync(input.TenantId, scope.User?.Email ?? "",
                "quota.blocked", quota.ErrorVi ?? "Vượt hạn mức lượt chạy.",
                actorUserId: scope.User?.Id ?? 0, targetType: "WorkflowRun", ct: ct);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = quota.ErrorVi });
        }
        WorkflowDefinition? def = null;
        if (input.WorkflowId is { } workflowId)
        {
            def = await db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workflowId, ct);
            if (def is not null && def.TenantId != input.TenantId &&
                scope.User is { IsHostAdmin: false })
                def = null; // never attach another tenant's workflow to a run
        }
        var facts = DynamicWorkflowEngine.NormalizeRecord(input.Record);
        await billing.RecordRunAsync(input.TenantId, ct);
        (WorkflowRun run, GenericRunResult result) = await runService.ExecuteAndRecordAsync(
            def, input.Graph, input.TenantId,
            string.IsNullOrWhiteSpace(input.Name) ? "Quy trình của tôi" : input.Name.Trim(),
            "manual", facts, "automation", "Manual", ct);
        return Ok(new
        {
            runId = run.Id,
            status = run.Status,
            rejected = result.Rejected,
            rejectMessage = result.RejectMessage,
            error = run.Error,
            trace = result.Trace,
            record = JsonDocument.Parse(run.OutputJson).RootElement
        });
    }
}

/// <summary>
/// In-Studio AI builder endpoint. Without AI_API_KEY it returns an honest
/// configured:false state (UI then shows admin setup + external-agent path).
/// AI output is an unsaved draft for human review — never auto-published.
/// </summary>
[ApiController]
[Route("api/studio/ai")]
public sealed class AiBuilderController(AiWorkflowBuilder builder) : ControllerBase
{
    public sealed class BuildRequest
    {
        public string Prompt { get; set; } = string.Empty;
    }

    [HttpGet("status")]
    public IActionResult Status() => Ok(new
    {
        configured = builder.IsConfigured,
        envVars = new[] { "AI_API_KEY", "AI_BASE_URL", "AI_MODEL" },
        note = builder.IsConfigured
            ? "AI đã bật: mô tả bằng lời, AI dựng bản nháp để bạn duyệt."
            : "Chưa bật AI trong app. Admin đặt biến môi trường AI_API_KEY trên máy chủ " +
              "(tuỳ chọn AI_BASE_URL, AI_MODEL), hoặc nhờ agent bên ngoài qua Agent API."
    });

    [HttpPost("build-workflow")]
    public async Task<IActionResult> BuildWorkflow(
        [FromBody] BuildRequest input, CancellationToken ct)
    {
        AiWorkflowBuilder.BuildResult result = await builder.BuildAsync(input.Prompt, ct);
        if (!result.Configured)
            return Ok(new
            {
                configured = false,
                success = false,
                error = result.Error,
                envVars = new[] { "AI_API_KEY", "AI_BASE_URL", "AI_MODEL" }
            });
        if (result.Graph is null)
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                configured = true,
                success = false,
                error = result.Error
            });
        return Ok(new
        {
            configured = true,
            success = result.Success,
            name = result.Name,
            description = result.Description,
            explanation = result.Explanation,
            // An AI-invented secret must not become a real one: mask it,
            // the owner sets their own before publishing.
            graph = result.Graph is null ? null : GraphSecretRedactor.Redact(result.Graph),
            errors = result.Errors.Select(e => new { code = e.Code, message = e.Message, nodeId = e.NodeId, field = e.Field }),
            warnings = result.Warnings.Select(e => new { code = e.Code, message = e.Message, nodeId = e.NodeId, field = e.Field }),
            error = result.Error,
            note = "Bản nháp do AI dựng — kiểm tra trên canvas rồi mới Lưu/Xuất bản."
        });
    }
}

/// <summary>
/// In-Studio log viewer ("Nhật ký hệ thống"): the masked in-memory ring
/// buffer MERGED with the durable tenant audit trail (AuditLogs). P4-A:
/// audit rows (API key create/revoke, connection-key save/test, external
/// sends, plan changes, quota/plan blocks, workflow publish) used to be
/// written only to AuditLogs, which this page never read — the page
/// appeared to stop at the seed/sample entries (blind round 5). Login is
/// ALWAYS required (401 anonymous, even when no ApiKey is configured): a
/// tenant session only sees its own tenant's entries (ring buffer +
/// audit), the host admin (or a valid ApiKey) sees everything including
/// untagged system entries.
/// </summary>
[ApiController]
[Route("api/studio/logs")]
public sealed class LogsController(
    MuonroiRuleEngine.Api.Logging.LogRingBuffer buffer,
    AppDbContext db, UserAuthService auth, IConfiguration configuration)
    : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] string? level = null, [FromQuery] string? q = null,
        [FromQuery][Range(1, 500)] int take = 100, CancellationToken ct = default)
    {
        string? apiKey = configuration["ApiKey"];
        bool apiKeyOk = !string.IsNullOrWhiteSpace(apiKey) &&
            string.Equals(Request.Headers["X-Api-Key"], apiKey,
                StringComparison.Ordinal);
        string? tenantId = null;
        bool allTenants = apiKeyOk;
        if (!apiKeyOk)
        {
            UserAuthService.FreshSession fresh =
                await auth.ResolveFreshAsync(db, HttpContext, ct);
            if (!fresh.Ok)
                return StatusCode(fresh.Status, new
                {
                    error = fresh.Status == StatusCodes.Status401Unauthorized
                        ? "Bạn cần đăng nhập để xem nhật ký hệ thống. " +
                          "Hãy đăng nhập ở Muonroi Studio — có sẵn tài khoản demo để thử ngay."
                        : fresh.Error
                });
            UserAuthService.SessionUser user = fresh.User!;
            if (!user.Has(Permissions.SettingsManage))
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = $"Tài khoản của bạn chưa có quyền {Permissions.SettingsManage}. " +
                            "Hãy nhờ quản trị shop (Admin) thực hiện hoặc cấp quyền."
                });
            allTenants = user.IsHostAdmin;
            tenantId = user.TenantId;
        }
        int takeClamped = Math.Clamp(take, 1, 500);
        var ringEntries = buffer.Query(level, q, takeClamped, tenantId, allTenants);

        // Durable audit trail, same tenant scope + level/search filters.
        // Fetch a full page from each source, then merge newest-first so
        // neither source can crowd the other out of the requested page.
        var auditQuery = db.AuditLogs.AsNoTracking().OrderByDescending(a => a.Id)
            .AsQueryable();
        if (!allTenants)
            auditQuery = auditQuery.Where(a => a.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(q))
        {
            string needle = q.Trim();
            string[] labelActions = AuditService.ActionsMatchingLabel(needle);
            auditQuery = auditQuery.Where(a =>
                a.Action.Contains(needle) || a.Details.Contains(needle) ||
                a.ActorEmail.Contains(needle) || a.TenantId.Contains(needle) ||
                labelActions.Contains(a.Action));
        }
        List<AuditLog> auditRows = await auditQuery.Take(takeClamped).ToListAsync(ct);

        var merged = new List<object>();
        var sortable = new List<(DateTime TimeUtc, object Entry)>();
        foreach (var e in ringEntries)
        {
            sortable.Add((e.TimeUtc, new
            {
                timeUtc = e.TimeUtc,
                level = e.Level,
                category = e.Category,
                message = e.Message,
                tenantId = e.TenantId,
                properties = e.Properties,
                source = "system",
                action = (string?)null,
                actionLabelVi = (string?)null,
                actorEmail = (string?)null
            }));
        }
        foreach (AuditLog a in auditRows)
        {
            string auditLevel = AuditService.LevelFor(a.Action, a.Details);
            if (!string.IsNullOrWhiteSpace(level) &&
                !string.Equals(auditLevel, level, StringComparison.OrdinalIgnoreCase))
                continue;
            string label = AuditService.LabelVi(a.Action);
            // Search also matches the Vietnamese label the page displays
            // (the DB filter above only knows code/details/actor/tenant).
            if (!string.IsNullOrWhiteSpace(q) &&
                !label.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !a.Action.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !a.Details.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !a.ActorEmail.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !a.TenantId.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            string details = AuditService.SanitizeDetails(a.Details);
            DateTime timeUtc = DateTime.SpecifyKind(a.CreatedAt, DateTimeKind.Utc);
            string actor = string.IsNullOrWhiteSpace(a.ActorEmail)
                ? "" : $" — {a.ActorEmail}";
            sortable.Add((timeUtc, new
            {
                timeUtc,
                level = auditLevel,
                category = "Kiểm toán",
                message = details.Length > 0
                    ? $"{label}: {details}{actor}"
                    : $"{label}{actor}",
                tenantId = (string?)a.TenantId,
                properties = (IReadOnlyDictionary<string, string>)
                    new Dictionary<string, string>
                    {
                        ["Action"] = a.Action,
                        ["ActorEmail"] = a.ActorEmail
                    },
                source = "audit",
                action = (string?)a.Action,
                actionLabelVi = (string?)label,
                actorEmail = (string?)a.ActorEmail
            }));
        }
        merged.AddRange(sortable
            .OrderByDescending(s => s.TimeUtc)
            .Take(takeClamped)
            .Select(s => s.Entry));
        return Ok(new
        {
            count = merged.Count,
            tenantId = allTenants ? null : tenantId,
            scope = allTenants ? "all-tenants" : "own-tenant",
            note = "Nhật ký gồm hoạt động kiểm toán của shop (khoá API, khoá " +
                   "kết nối, gửi thông báo, đổi gói, chặn hạn mức, lưu nháp/" +
                   "xuất bản quy trình — lưu bền, nhãn tiếng Việt, không lộ " +
                   "khoá bí mật; tìm theo tên quy trình được) " +
                   "và log hệ thống trong bộ nhớ (500 dòng gần nhất, đã che " +
                   "khoá bí mật), " +
                   (allTenants
                       ? "hiển thị mọi shop (quản trị hệ thống). "
                       : "chỉ hiển thị nhật ký của shop bạn. ") +
                   "Khởi động lại máy chủ chỉ xoá phần log bộ nhớ; phần kiểm " +
                   "toán vẫn còn. Tìm kiếm khớp nội dung, mức, nguồn, mã shop, " +
                   "mã truy vết, mã lượt chạy, hành động và người thực hiện " +
                   "đang hiển thị.",
            entries = merged
        });
    }
}

/// <summary>
/// Honest ApiKey probe for the Studio "Nâng cao: khoá API" field. The old
/// probe reused the logs endpoint, which could report a fake key as fine
/// whenever the server had no ApiKey configured (or a session was present).
/// This endpoint answers exactly two booleans — is an ApiKey configured on
/// the server, and does the presented X-Api-Key match it (constant-time) —
/// and nothing else. It is the same yes/no oracle any ApiKey-protected
/// endpoint already provides; no key material or tenant data is returned.
/// </summary>
[ApiController]
[Route("api/studio/api-key")]
public sealed class ApiKeyStatusController(IConfiguration configuration) : ControllerBase
{
    [HttpGet("status")]
    public IActionResult Status()
    {
        string? configured = configuration["ApiKey"];
        bool isConfigured = !string.IsNullOrWhiteSpace(configured);
        string provided = Request.Headers["X-Api-Key"].ToString();
        bool valid = isConfigured && WebhookSignature.LegacySecretMatches(
            configured!, provided);
        return Ok(new
        {
            configured = isConfigured,
            valid,
            note = !isConfigured
                ? "Máy chủ chưa bật ApiKey: khoá nhập vào không được kiểm chứng và không cần thiết — hãy đăng nhập như bình thường."
                : valid
                    ? "Đã kiểm chứng với máy chủ: khoá ApiKey đúng."
                    : "Máy chủ từ chối khoá này: đây không phải ApiKey của máy chủ (lưu ý: không phải AgentApiKey, cũng không phải mật khẩu đăng nhập)."
        });
    }
}
