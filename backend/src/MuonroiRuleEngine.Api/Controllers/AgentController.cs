using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Agent API (phase 3): an external AI agent builds workflows for a
/// non-technical user, authenticated by API key — the user never needs to
/// know Liquid/templating syntax. Auth: header X-Api-Key must match env
/// AgentApiKey (fallback: existing ApiKey env). If neither is configured the
/// endpoints return 503 — never open. Agent-created workflows are DRAFTS for
/// human review/publish in Studio unless publish:true is explicitly sent.
/// Audit: createdBy='agent' + optional X-Agent-Name header.
/// </summary>
[ApiController]
[Route("api/agent")]
public sealed class AgentController(
    AppDbContext db,
    IConfiguration configuration,
    WorkflowSaveService saveService,
    WorkflowRunService runService,
    DynamicWorkflowEngine engine,
    HttpNodeExecutor httpExecutor,
    BillingService billing,
    AuditService audit,
    RuleStaticAnalysisService ruleAnalysis,
    UserAuthService userAuth,
    Muonroi.Logging.Abstractions.IMLog<AgentController> log) : ControllerBase
{
    private static readonly ConcurrentDictionary<string, List<DateTime>> RateWindow = new();
    private const int RateLimitPerMinute = 60;

    private string AgentName =>
        Request.Headers["X-Agent-Name"].ToString() is { Length: > 0 } name
            ? name[..Math.Min(name.Length, 80)] : "agent";

    /// <summary>Returns an error result when auth/rate-limit fails, else null.</summary>
    private IActionResult? Guard()
    {
        // MSEC101 (wave15): a presented demo session that is revoked /
        // expired / forged fails closed even next to a valid AgentApiKey —
        // the key must not resurrect a dead session (post-revoke replay).
        // Requests with no session Bearer (the normal agent shape) are
        // unaffected; a live session + key also passes.
        if (userAuth.PresentedSessionIsDead(HttpContext))
            return Unauthorized(new
            {
                error = "Phiên đăng nhập kèm theo đã hết hạn hoặc đã bị thu hồi. " +
                        "Hãy đăng nhập lại, hoặc gọi Agent API chỉ bằng X-Api-Key."
            });
        string? expected = configuration["AgentApiKey"] ?? configuration["ApiKey"];
        if (string.IsNullOrWhiteSpace(expected))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "Agent API chưa được bật. Admin cần đặt biến môi trường AgentApiKey " +
                        "trên máy chủ, rồi agent gửi header X-Api-Key khớp với khoá đó."
            });
        string provided = Request.Headers["X-Api-Key"].ToString();
        bool match = provided.Length == expected.Length &&
            CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));
        if (!match)
            return Unauthorized(new { error = "Thiếu hoặc sai X-Api-Key cho Agent API." });

        string ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        List<DateTime> hits = RateWindow.GetOrAdd(ip, _ => []);
        lock (hits)
        {
            DateTime cutoff = DateTime.UtcNow.AddMinutes(-1);
            hits.RemoveAll(t => t < cutoff);
            if (hits.Count >= RateLimitPerMinute)
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    new { error = "Agent gọi quá nhanh (tối đa 60 lần/phút). Hãy chờ một chút." });
            hits.Add(DateTime.UtcNow);
        }
        return null;
    }

    // ── Discovery manifest ───────────────────────────────────────────────────
    [HttpGet("manifest")]
    public IActionResult Manifest()
    {
        if (Guard() is { } error) return error;
        string baseUrl = $"{Request.Scheme}://{Request.Host}";
        return Ok(new
        {
            name = "Muonroi Studio Agent API",
            purpose = "AI agent tạo workflow kéo-thả cho người dùng không biết lập trình. " +
                      "Workflow agent tạo mặc định là bản nháp để người dùng duyệt và xuất bản trong Studio.",
            auth = new
            {
                header = "X-Api-Key",
                note = "Khoá do admin đặt trong biến môi trường AgentApiKey. " +
                       "Gửi thêm X-Agent-Name để ghi nhật ký ai đã tạo."
            },
            baseUrl,
            // Same NodeCatalog source as the shared UI contract (Phase 0);
            // nodes below stay in the manifest's existing shape for compat.
            contractVersion = UiContractService.ContractVersion,
            contractUrl = baseUrl + UiContractService.ContractUrl,
            endpoints = new object[]
            {
                new { method = "GET", path = "/api/agent/manifest", description = "Tài liệu khám phá này" },
                new { method = "POST", path = "/api/agent/workflows/validate",
                      description = "Kiểm tra graph trước khi tạo: {graph} -> {valid, errors, warnings}" },
                new { method = "POST", path = "/api/agent/workflows",
                      description = "Tạo workflow: {name, description, graph, publish:false}. Mặc định nháp." },
                new { method = "GET", path = "/api/agent/workflows", description = "Danh sách workflow mới nhất" },
                new { method = "GET", path = "/api/agent/workflows/{id}", description = "Chi tiết một workflow" },
                new { method = "POST", path = "/api/agent/workflows/{id}/simulate",
                      description = "Chạy thử khô với {facts:{...}} — không gọi HTTP thật, không lưu" },
                new { method = "POST", path = "/api/agent/workflows/{id}/run",
                      description = "Chạy thật với {facts:{...}}, ghi lịch sử từng bước" },
                new { method = "GET", path = "/api/agent/runs/{id}",
                      description = "Chi tiết một lượt chạy (từng bước ran/skipped/error)" }
            },
            graphSchema = new
            {
                description = "Graph JSON: {workflow, metadata:{templateType}, nodes[], edges[]}. " +
                              "Mỗi node: {id, type, label, order, x, y, config:{...}}. " +
                              "Mỗi edge: {from, to, kind} với kind = dependsOn | true | false " +
                              "(true/false dùng sau node condition/segment).",
                templateTypes = new[] { "automation", "schedule", "crud", "campaign", "pricing", "blank" },
                layoutHint = "Đặt x tăng dần theo thứ tự chạy (40, 320, 600, 880...), y=180; nhánh true y=80, false y=300."
            },
            factRules = new
            {
                naming = "Tên fact chỉ gồm chữ/số/gạch dưới (vd total, customerName). " +
                         "Webhook JSON cấp 1 thành facts; lồng nhau thành chuỗi JSON.",
                templates = "HTTP url/body/headers chèn {{tenFact}}; bí mật dùng khoá vault " +
                            "(config credentialId/smtpCredentialId/slackCredentialId = id khoá của shop, " +
                            "xem dropdown optionsSource) hoặc {{env:TEN_BIEN}}; không lưu bí mật vào " +
                            "workflow/lịch sử. Notification chèn {tenFact} và gửi thật qua Gmail (SMTP)/Slack/Telegram/Zalo OA khi " +
                            "shop có khoá kênh tương ứng ở Kết nối & khoá, chưa có thì ghi hộp thư đi và nói rõ chưa gửi thật. " +
                            "Người dùng cuối không cần biết cú pháp này — agent viết giúp.",
                httpOutputs = "Sau node http-request: httpStatus, httpBody, và http_<trường> nếu API trả JSON."
            },
            validationRules = new[]
            {
                "Graph phải có ít nhất một bước; id không trùng; không vòng lặp.",
                "Nên có một bước bắt đầu (trigger/webhook-trigger/schedule-trigger).",
                "Node condition/segment nên nối đủ nhánh true và false.",
                "http-request bắt buộc có url http/https công khai (địa chỉ nội bộ bị chặn SSRF).",
                "schedule-trigger bắt buộc cron 5 trường hợp lệ, khớp scheduleKind/time/weekday.",
                "Bước chưa nối vào quy trình sẽ bị cảnh báo disconnected."
            },
            safety = new
            {
                draftByDefault = "publish:false (mặc định) tạo bản nháp; người dùng duyệt trong Studio rồi xuất bản. " +
                                 "Chỉ gửi publish:true khi người dùng đã đồng ý rõ ràng.",
                guards = "SSRF guard cho HTTP node, webhook tối đa 256 KB, secret bị che (••••••••) trong mọi " +
                         "phản hồi workflow/JSON/lịch sử và bản nhân bản không kế thừa secret; webhook nhận ký " +
                         "HMAC X-Muonroi-Signature + X-Muonroi-Timestamp (chống replay) hoặc header X-Webhook-Secret cũ; " +
                         "thông báo gửi thật qua Gmail (SMTP)/Slack/Telegram/Zalo OA khi shop có khoá vault tương ứng ở Kết nối & khoá, chưa có thì ghi hộp thư đi."
            },
            nodes = NodeCatalog.All.Select(d => new
            {
                type = d.Type,
                labelVi = d.LabelVi,
                groupVi = d.GroupVi,
                descriptionVi = d.DescriptionVi,
                branchKinds = d.BranchKinds,
                config = d.Config.Select(f => new
                {
                    key = f.Key, type = f.Type, required = f.Required,
                    description = f.Description, @default = f.Default,
                    example = f.Example,
                    // Labeled options: send `value`, show label to humans.
                    options = (f.Options ?? []).Select(o => new
                    {
                        value = o.Value, labelVi = o.LabelVi, labelEn = o.LabelEn
                    }),
                    optionsSource = f.OptionsSource,
                    expression = f.Expression is null ? null : new
                    {
                        format = f.Expression.Format,
                        operators = f.Expression.Operators
                    },
                    secret = f.Secret
                })
            }),
            examples = new object[]
            {
                new
                {
                    title = "Đơn mới trong Dữ liệu hoặc webhook → đơn lớn thì thông báo đội vận hành",
                    graph = StudioDefaults.AutomationTemplate()
                },
                new
                {
                    title = "Mỗi sáng 8h tạo coupon VIP10 và thông báo",
                    graph = ScheduleCouponExample()
                }
            }
        });
    }

    private static WorkflowGraph ScheduleCouponExample()
    {
        WorkflowGraph graph = StudioDefaults.ScheduleTemplate();
        graph.Workflow = "schedule-vip-coupon";
        graph.Nodes[0].Label = "Mỗi sáng 8 giờ";
        graph.Nodes[0].Config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"scheduleKind":"daily","time":"08:00","everyMinutes":30,"weekday":1,"cron":"0 8 * * *","timezone":"Asia/Bangkok"}""")!;
        graph.Nodes.Insert(1, new WorkflowNode
        {
            Id = "coupon", Type = "createCoupon", Label = "Tạo coupon VIP10", Order = 20,
            X = 340, Y = 80,
            Config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"code":"VIP10","percent":10,"maxDiscount":100000}""")!
        });
        graph.Nodes[2].X = 640;
        graph.Nodes[3].X = 920;
        graph.Edges =
        [
            new() { From = "schedule", To = "coupon" },
            new() { From = "coupon", To = "notify" },
            new() { From = "notify", To = "end" }
        ];
        return graph;
    }

    // ── Validate / create / read ─────────────────────────────────────────────
    public sealed class ValidateRequest
    {
        public WorkflowGraph Graph { get; set; } = new();
    }

    [HttpPost("workflows/validate")]
    public async Task<IActionResult> Validate([FromBody] ValidateRequest input, CancellationToken ct)
    {
        if (Guard() is { } error) return error;
        WorkflowValidator.Report report = await ValidateWithSsrfAsync(input.Graph, ct);
        return Ok(ReportDto(report));
    }

    private async Task<WorkflowValidator.Report> ValidateWithSsrfAsync(
        WorkflowGraph graph, CancellationToken ct)
    {
        WorkflowValidator.Report report = WorkflowValidator.Validate(graph,
            configuration.GetValue<bool>("HttpNode:AllowPrivateTargets"));
        // Full SSRF pre-check incl. DNS for literal template-free URLs.
        foreach (WorkflowNode n in (graph.Nodes ?? []).Where(n => n.Type == "http-request"))
        {
            string? url = DynamicWorkflowEngine.GetString(n, "url");
            if (string.IsNullOrWhiteSpace(url) || url.Contains("{{")) continue;
            if (report.Errors.Any(e => e.NodeId == n.Id && e.Field == "url")) continue;
            string? guard = await httpExecutor.ValidateTargetAsync(url, ct);
            if (guard is not null)
                report.Errors.Add(new WorkflowValidator.Issue("http-url-blocked", guard, n.Id, "url"));
        }
        return report;
    }

    private static object ReportDto(WorkflowValidator.Report report) => new
    {
        valid = report.Valid,
        errors = report.Errors.Select(e => new { code = e.Code, message = e.Message, nodeId = e.NodeId, field = e.Field }),
        warnings = report.Warnings.Select(e => new { code = e.Code, message = e.Message, nodeId = e.NodeId, field = e.Field })
    };

    public sealed class CreateWorkflowRequest
    {
        public string TenantId { get; set; } = "default";
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public bool Publish { get; set; }
        public WorkflowGraph Graph { get; set; } = new();
        /// <summary>Optimistic-concurrency guard (409 on mismatch), same as Studio save.</summary>
        public int? ExpectedVersion { get; set; }
    }

    [HttpPost("workflows")]
    public async Task<IActionResult> Create([FromBody] CreateWorkflowRequest input, CancellationToken ct)
    {
        if (Guard() is { } error) return error;
        if (string.IsNullOrWhiteSpace(input.Name))
            return BadRequest(new { error = "Hãy đặt tên cho workflow (name)." });
        WorkflowValidator.Report report = await ValidateWithSsrfAsync(input.Graph, ct);
        if (!report.Valid)
            return BadRequest(new
            {
                error = "Graph chưa hợp lệ — sửa các lỗi rồi gửi lại.",
                validation = ReportDto(report)
            });
        // Same static-analysis publish gate as Studio (branch A): a
        // severe rule conflict refuses publish:true; drafts/warnings pass.
        RuleStaticAnalysisService.Report staticAnalysis =
            await ruleAnalysis.AnalyzeGraphAsync(input.TenantId, input.Graph, ct);
        if (input.Publish && staticAnalysis.HasBlockingConflicts)
            return BadRequest(new
            {
                error = staticAnalysis.SummaryVi,
                code = "static-analysis-conflict",
                staticAnalysis
            });
        // Same quota gate as Studio/wizard saves (P5-C): a new workflow
        // name from the Agent API counts against the plan, and a block is
        // audited with the workflow name — agent creates used to bypass
        // both quota and the Nhật ký trail entirely.
        using IDisposable quotaLock = await QuotaGate.AcquireAsync(ct);
        bool isNewName = !await db.Workflows.AnyAsync(
            w => w.TenantId == input.TenantId && w.Name == input.Name.Trim(), ct);
        if (isNewName)
        {
            BillingService.QuotaCheck quota =
                await billing.CheckAsync(input.TenantId, "workflow", ct);
            if (!quota.Allowed)
            {
                await audit.RecordAsync(input.TenantId, "",
                    "quota.blocked",
                    (quota.ErrorVi ?? "Vượt hạn mức quy trình.") +
                    $" (agent “{AgentName}” chưa tạo được quy trình " +
                    $"“{input.Name.Trim()}”)",
                    targetType: "Workflow", ct: ct);
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { error = quota.ErrorVi });
            }
        }
        if (input.ExpectedVersion is { } expected)
        {
            int current = await saveService.CurrentVersionAsync(input.TenantId, input.Name, ct);
            if (current != expected)
                return Conflict(new
                {
                    error = $"Workflow already at version {current}; expected {expected}. " +
                            "Reload the latest version before saving.",
                    code = "version-conflict",
                    currentVersion = current,
                    expectedVersion = expected
                });
        }
        WorkflowDefinition def = await saveService.SaveAsync(
            input.TenantId, input.Name, input.Description,
            input.Publish ? "published" : "draft", input.Graph,
            createdBy: "agent", agentName: AgentName, ct);
        await audit.RecordAsync(input.TenantId, "",
            input.Publish ? "workflow.publish" : "workflow.save_draft",
            input.Publish
                ? $"Agent “{AgentName}” xuất bản quy trình “{def.Name}” " +
                  $"(phiên bản {def.Version})."
                : $"Agent “{AgentName}” lưu nháp quy trình “{def.Name}” " +
                  $"(phiên bản {def.Version}) để chủ shop duyệt.",
            targetType: "Workflow", targetId: def.Id.ToString(), ct: ct);
        log.Audit(input.Publish ? "agent.workflow.publish" : "agent.workflow.create",
            "Workflow", def.Id.ToString(), isSuccess: true,
            previousStatus: null, newStatus: def.Status,
            extraData: new { agent = AgentName, name = def.Name, version = def.Version });
        return Created($"/api/agent/workflows/{def.Id}", WorkflowResultDto(def, report));
    }

    private object WorkflowResultDto(WorkflowDefinition def, WorkflowValidator.Report? report = null) => new
    {
        id = def.Id,
        name = def.Name,
        status = def.Status,
        version = def.Version,
        createdBy = def.CreatedBy,
        agentName = def.AgentName,
        studioUrl = $"/studio.html?workflow={def.Id}",
        webhookUrl = def.WebhookKey is null ? null : $"{Request.Scheme}://{Request.Host}/api/hooks/{def.WebhookKey}",
        nextRunAtUtc = def.NextRunAtUtc,
        note = def.Status == "draft"
            ? "Bản nháp: người dùng mở studioUrl để duyệt rồi bấm Xuất bản."
            : "Đã xuất bản theo yêu cầu publish:true.",
        validation = report is null ? null : ReportDto(report)
    };

    [HttpGet("workflows")]
    public async Task<IActionResult> List(
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        if (Guard() is { } error) return error;
        var all = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == tenantId).OrderByDescending(w => w.Version).ToListAsync(ct);
        var publishedByName = all.Where(w => w.Status == "published")
            .GroupBy(w => w.Name)
            .ToDictionary(g => g.Key, g => (int?)g.Max(w => w.Version));
        return Ok(all.GroupBy(w => w.Name).Select(g => g.First())
            .Select(w => StudioController.WorkflowDto(w, publishedVersion:
                publishedByName.GetValueOrDefault(w.Name))));
    }

    [HttpGet("workflows/{id:int}")]
    public async Task<IActionResult> ById(int id, CancellationToken ct)
    {
        if (Guard() is { } error) return error;
        WorkflowDefinition? def = await db.Workflows.AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == id, ct);
        return def is null
            ? NotFound(new { error = "Không tìm thấy workflow." })
            : Ok(StudioController.WorkflowDto(def));
    }

    // ── Simulate / run / run detail ──────────────────────────────────────────
    public sealed class FactsRequest
    {
        public Dictionary<string, JsonElement> Facts { get; set; } = new();
    }

    [HttpPost("workflows/{id:int}/simulate")]
    public async Task<IActionResult> Simulate(
        int id, [FromBody] FactsRequest input, CancellationToken ct)
    {
        if (Guard() is { } error) return error;
        (WorkflowDefinition? def, WorkflowGraph? graph, IActionResult? failure) = await LoadAsync(id, ct);
        if (failure is not null) return failure;
        var facts = DynamicWorkflowEngine.NormalizeRecord(input.Facts);
        GenericRunResult result = await engine.RunGraphAsync(graph!, facts,
            new DynamicWorkflowEngine.Context
            {
                TenantId = def!.TenantId, Entity = "automation", Operation = "Simulate", DryRun = true
            }, ct);
        log.Audit("agent.workflow.simulate", "Workflow", id.ToString(),
            isSuccess: !result.Failed, newStatus: result.Failed ? "failed" : "simulated",
            extraData: new { agent = AgentName });
        return Ok(new
        {
            dryRun = true,
            rejected = result.Rejected,
            rejectMessage = result.RejectMessage,
            trace = result.Trace,
            record = result.Record
        });
    }

    [HttpPost("workflows/{id:int}/run")]
    public async Task<IActionResult> Run(
        int id, [FromBody] FactsRequest input, CancellationToken ct)
    {
        if (Guard() is { } error) return error;
        (WorkflowDefinition? def, WorkflowGraph? graph, IActionResult? failure) = await LoadAsync(id, ct);
        if (failure is not null) return failure;
        var facts = DynamicWorkflowEngine.NormalizeRecord(input.Facts);
        (WorkflowRun run, GenericRunResult result) = await runService.ExecuteAndRecordAsync(
            def, graph!, def!.TenantId, def.Name, "manual", facts,
            "automation", "AgentRun", ct, createdBy: "agent");
        log.Audit("agent.workflow.run", "Workflow", def.Id.ToString(),
            isSuccess: run.Status == "success", newStatus: run.Status,
            extraData: new { agent = AgentName, runId = run.Id });
        return Ok(new
        {
            runId = run.Id,
            status = run.Status,
            error = run.Error,
            trace = result.Trace,
            record = JsonDocument.Parse(run.OutputJson).RootElement
        });
    }

    [HttpGet("runs/{id:guid}")]
    public async Task<IActionResult> RunById(Guid id, CancellationToken ct)
    {
        if (Guard() is { } error) return error;
        WorkflowRun? run = await db.WorkflowRuns.AsNoTracking()
            .Include(r => r.Steps).FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return NotFound(new { error = "Không tìm thấy lượt chạy này." });
        return Ok(new
        {
            run.Id, run.WorkflowId, run.WorkflowName, run.WorkflowVersion,
            run.TriggerType, run.Status, run.StartedAt, run.FinishedAt, run.DurationMs,
            run.Error, run.CreatedBy,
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

    private async Task<(WorkflowDefinition?, WorkflowGraph?, IActionResult?)> LoadAsync(
        int id, CancellationToken ct)
    {
        WorkflowDefinition? def = await db.Workflows.AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == id, ct);
        if (def is null) return (null, null, NotFound(new { error = "Không tìm thấy workflow." }));
        WorkflowGraph? graph;
        try { graph = JsonSerializer.Deserialize<WorkflowGraph>(def.GraphJson, SeedData.JsonOptions); }
        catch { graph = null; }
        if (graph is null)
            return (null, null, BadRequest(new { error = "Workflow đã lưu có graph không đọc được." }));
        return (def, graph, null);
    }
}
