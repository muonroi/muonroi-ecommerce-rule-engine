using System.Text.Json;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Muonroi.Governance.License;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.License;
using MuonroiRuleEngine.Api.Pdf;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Studio APIs: Workflow Canvas (pricing simulation, generic CRUD/campaign
/// workflows, versioned save/publish), PDF Designer (band templates,
/// versioned, real Muonroi PDF preview), outbox and license capabilities.
/// Mutating save/run endpoints are covered by the optional ApiKey middleware.
/// </summary>
[ApiController]
[Route("api/studio")]
public sealed class StudioController(
    AppDbContext db,
    WorkflowSimulationService simulation,
    DynamicWorkflowEngine dynamicEngine,
    PricingService pricing,
    StudioPdfRenderer pdfRenderer,
    WorkflowRunService runService,
    WorkflowSaveService saveService,
    Muonroi.Logging.Abstractions.IMLog<StudioController> log,
    IConfiguration configuration,
    LicenseState licenseState,
    LicenseBootstrap.LicenseMaterial licenseMaterial,
    UserAuthService userAuth, TenantScope tenantScope,
    BillingService billing, AuditService audit,
    RuleStaticAnalysisService ruleAnalysis) : ControllerBase
{
    // ── Templates & capabilities ────────────────────────────────────────────
    [HttpGet("workflow-templates")]
    public IActionResult WorkflowTemplates() => Ok(new object[]
    {
        new { key = "pricing", title = "Tính giá & đơn hàng",
              description = "Ví dụ: khách VIP được giảm 15%, đơn lớn cần duyệt.",
              graph = StudioDefaults.DefaultWorkflow() },
        new { key = "crud", title = "Quy tắc cho dữ liệu (CRUD)",
              description = "Ví dụ: kiểm tra giá sản phẩm trước khi lưu, tự cộng phí đóng gói cho hàng thời trang.",
              graph = StudioDefaults.CrudTemplate() },
        new { key = "campaign", title = "Chạy campaign",
              description = "Ví dụ: tặng coupon VIP15 cho khách VIP.",
              graph = StudioDefaults.CampaignTemplate() },
        new { key = "automation", title = "Automation: đơn mới → kiểm tra → thông báo đội vận hành",
              description = "Ví dụ: có đơn mới trong Dữ liệu (tạo tay hoặc nhập Excel/CSV) hoặc hệ thống " +
                            "khác gửi đơn tới webhook; đơn từ 500.000đ trở lên thì gửi email thông báo " +
                            "cho đội vận hành (địa chỉ mẫu, đổi thành email thật của shop). " +
                            "Đổi nguồn kích hoạt ở bước bắt đầu nếu chỉ muốn một nguồn.",
              graph = StudioDefaults.AutomationTemplate() },
        new { key = "schedule", title = "Automation theo lịch",
              description = "Ví dụ: mỗi ngày 9 giờ sáng tự nhắc việc (giờ Việt Nam).",
              graph = StudioDefaults.ScheduleTemplate() },
        new { key = "advanced", title = "Luồng nâng cao: lặp + gộp nhánh + quy trình con",
              description = "Ví dụ: lặp qua từng món hàng (dữ liệu mẫu items=[100000,200000,300000]đ, total=600000đ), " +
                            "hai nhánh kiểm tra gộp lại, rồi gọi quy trình con tính phí đóng gói.",
              graph = StudioDefaults.AdvancedFlowTemplate() },
        new { key = "rule-depth", title = "Chống lạm dụng coupon (CEP) + cộng dồn khuyến mãi",
              description = "Ví dụ: khách thử coupon ≥5 lần/10 phút thì chặn (CEP); " +
                            "khuyến mãi cộng dồn theo bảng CollectSum; kiểm tra bằng JavaScript sandbox; " +
                            "dựng thông báo bằng Liquid. Dữ liệu mẫu: customerId, tier=vip, subtotal=600000 (đ), couponCount=2.",
              graph = StudioDefaults.RuleDepthTemplate() },
        new { key = "blank", title = "Trang trắng",
              description = "Bắt đầu từ đầu, tự kéo thả các bước.",
              graph = StudioDefaults.BlankTemplate() }
    });

    [HttpGet("capabilities")]
    public IActionResult Capabilities()
    {
        bool licensedWebEnabled = string.Equals(
            Environment.GetEnvironmentVariable("MUONROI_ENABLE_LICENSED_WEB"), "true",
            StringComparison.OrdinalIgnoreCase);
        bool tierOk = licenseState.IsValid && licenseState.TrustedTier >= LicenseTier.Licensed;
        return Ok(new
        {
            license = LicenseBootstrap.StatusPayload(licenseState, licenseMaterial),
            licensedWebEnabled,
            components = new object[]
            {
                new { componentType = "workflow-canvas", package = "(own OSS implementation)",
                      status = "active", replaces = "@muonroi/ui-engine-rule-components flow designer" },
                new { componentType = "pdf-designer", package = "(own OSS implementation)",
                      status = "active", replaces = "Muonroi.Pdf.Enterprise designer/metering" },
                new { componentType = "rule-engine-runtime-web", package = "Muonroi.RuleEngine.Runtime.Web",
                      status = licensedWebEnabled && tierOk ? "active" : tierOk ? "licensed-not-enabled" : "not-licensed",
                      replaces = "ruleset CRUD/dry-run/SignalR hub at /api/v1/rule-engine/*" },
                new { componentType = "decision-table-web", package = "Muonroi.RuleEngine.DecisionTable.Web",
                      status = licensedWebEnabled && tierOk ? "active" : tierOk ? "licensed-not-enabled" : "not-licensed",
                      replaces = "decision-table CRUD/import/export at /api/v1/decision-tables/*" },
                new { componentType = "pdf-enterprise", package = "Muonroi.Pdf.Enterprise",
                      status = "not-integrated",
                      replaces = "metering/feature-gate wrapper; needs Governance.Enterprise + quota" },
                new { componentType = "ui-rule-components", package = "@muonroi/ui-engine-rule-components",
                      status = licenseMaterial.ActivationJwtConfigured ? "jwt-present" : "activation-jwt-missing",
                      replaces = "licensed flow designer / decision-table / trace widgets (needs activation JWT)" }
            }
        });
    }

    // ── Workflow simulation ─────────────────────────────────────────────────
    [HttpPost("workflows/simulate")]
    public async Task<IActionResult> SimulatePricing(
        [FromBody] SimulateWorkflowRequest input, CancellationToken ct)
    {
        try
        {
            SimulateWorkflowResponse result = await simulation.SimulateAsync(input, ct);
            // Signed-in pricing simulations are audited (anonymous demo
            // simulations are not, to keep the trail meaningful).
            if (result.IsValid && userAuth.Resolve(HttpContext) is { } actor)
                await audit.RecordAsync(input.Request.TenantId, actor.Email,
                    "pricing.simulate",
                    $"Chạy thử tính giá: tổng {result.Result?.GrandTotal:N0}đ, " +
                    $"quyết định {result.Result?.Decision}.",
                    actorUserId: actor.Id, targetType: "Workflow", ct: ct);
            return result.IsValid ? Ok(result) : BadRequest(result);
        }
        catch (UnknownTenantException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpPost("workflows/simulate-generic")]
    public async Task<IActionResult> SimulateGeneric(
        [FromBody] GenericSimulateRequest input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        input.TenantId = scope.TenantId!;
        var errors = ValidateGenericGraph(input.Graph);
        if (errors.Count > 0) return BadRequest(new { errors });
        var record = DynamicWorkflowEngine.NormalizeRecord(input.Record);
        GenericRunResult result = await dynamicEngine.RunGraphAsync(input.Graph, record,
            new DynamicWorkflowEngine.Context
            {
                TenantId = input.TenantId, Entity = input.Entity,
                Operation = input.Operation, DryRun = true
            }, ct);
        return Ok(result);
    }

    // ── Campaign ────────────────────────────────────────────────────────────
    [HttpPost("campaigns/simulate")]
    public async Task<IActionResult> SimulateCampaign([FromBody] CampaignRequest input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        input.TenantId = scope.TenantId!;
        var errors = ValidateGenericGraph(input.Graph);
        if (errors.Count > 0) return BadRequest(new { errors });
        var (matched, percent, assumedBasket, couponCode) = await CampaignAudienceAsync(input, ct);
        return Ok(new
        {
            matchedCount = matched.Count,
            matched = matched.Select(m => new
            {
                name = m.GetValueOrDefault("name"), email = m.GetValueOrDefault("email"),
                tier = m.GetValueOrDefault("tier"), totalSpent = m.GetValueOrDefault("totalSpent")
            }),
            discountPercent = percent,
            assumedBasket,
            estimatedCost = VndMoney.Round(matched.Count * assumedBasket * percent / 100m),
            couponCodePreview = couponCode,
            note = "Ước tính = số khách khớp × giỏ hàng giả định × % giảm. Chưa gửi gì cả."
        });
    }

    [HttpPost("campaigns/run")]
    public async Task<IActionResult> RunCampaign([FromBody] CampaignRequest input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        input.TenantId = scope.TenantId!;
        var errors = ValidateGenericGraph(input.Graph);
        if (errors.Count > 0) return BadRequest(new { errors });
        BillingService.QuotaCheck quota = await billing.CheckAsync(input.TenantId, "run", ct);
        if (!quota.Allowed)
        {
            await audit.RecordAsync(input.TenantId, scope.User?.Email ?? "",
                "quota.blocked", quota.ErrorVi ?? "Vượt hạn mức lượt chạy.",
                actorUserId: scope.User?.Id ?? 0, targetType: "WorkflowRun", ct: ct);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = quota.ErrorVi });
        }
        var (matched, percent, assumedBasket, couponCode) = await CampaignAudienceAsync(input, ct);
        int outboxBefore = await db.Outbox.CountAsync(o => o.TenantId == input.TenantId, ct);
        var traces = new List<WorkflowStepTrace>();
        int sentReal = 0;
        foreach (Dictionary<string, object?> customer in matched.Take(100))
        {
            var record = new Dictionary<string, object?>(customer, StringComparer.OrdinalIgnoreCase);
            GenericRunResult run = await dynamicEngine.RunGraphAsync(input.Graph, record,
                new DynamicWorkflowEngine.Context
                {
                    TenantId = input.TenantId, Entity = "customers",
                    Operation = "Campaign", DryRun = false
                }, ct);
            if (traces.Count == 0) traces = run.Trace;
            if (run.Record.TryGetValue("notificationSent", out object? sent) && sent is true)
                sentReal++;
        }
        int outboxCreated = await db.Outbox.CountAsync(o => o.TenantId == input.TenantId, ct) - outboxBefore;
        // Phase 3: campaign runs land in the per-step history too.
        var campaignResult = new GenericRunResult { Trace = traces };
        campaignResult.Record["matchedCount"] = matched.Count;
        campaignResult.Record["couponCode"] = couponCode;
        campaignResult.Record["outboxCreated"] = outboxCreated;
        campaignResult.Record["sentReal"] = sentReal;
        log.Audit("studio.campaign.run", "Campaign", input.TenantId, isSuccess: true,
            extraData: new { matched = matched.Count, coupon = couponCode, outboxCreated, sentReal });
        WorkflowRun campaignRun = await runService.RecordCompletedAsync(
            null, input.TenantId, "Campaign", "campaign", campaignResult,
            new Dictionary<string, object?> { ["matchedCount"] = matched.Count }, ct);
        return Ok(new
        {
            matchedCount = matched.Count,
            couponCode,
            discountPercent = percent,
            estimatedCost = VndMoney.Round(matched.Count * assumedBasket * percent / 100m),
            outboxCreated,
            sentReal,
            runId = campaignRun.Id,
            trace = traces,
            note = sentReal > 0
                ? $"Đã tạo coupon và gửi thật {sentReal} thông báo (email/Slack qua khoá kết nối của shop); " +
                  "bản ghi còn lại nằm ở hộp thư đi."
                : "Đã tạo coupon và ghi thông báo vào hộp thư đi. Shop chưa có khoá email SMTP/Slack " +
                  "nên chưa gửi thật — thêm khoá ở mục Kết nối & khoá để campaign gửi email thật."
        });
    }

    private async Task<(List<Dictionary<string, object?>> Matched, decimal Percent,
        decimal AssumedBasket, string CouponCode)> CampaignAudienceAsync(
        CampaignRequest input, CancellationToken ct)
    {
        var customers = await db.DynamicRecords.AsNoTracking()
            .Where(r => r.TenantId == input.TenantId && r.Entity == "customers")
            .OrderBy(r => r.Id).ToListAsync(ct);
        var segmentNodes = input.Graph.Nodes
            .Where(n => n.Type is "segment" or "condition").ToList();
        var matched = customers
            .Select(c => DynamicWorkflowEngine.ParseRecordJson(c.DataJson))
            .Where(record => segmentNodes.All(n => DynamicWorkflowEngine.EvaluateCondition(n, record)))
            .ToList();
        WorkflowNode? discount = input.Graph.Nodes.FirstOrDefault(n => n.Type == "discount");
        WorkflowNode? coupon = input.Graph.Nodes.FirstOrDefault(n => n.Type == "createCoupon");
        decimal percent = DynamicWorkflowEngine.GetDecimal(discount ?? coupon ?? new WorkflowNode(), "percent") ?? 0m;
        decimal assumedBasket = discount is null ? 500_000m
            : DynamicWorkflowEngine.GetDecimal(discount, "assumedBasket") ?? 500_000m;
        string couponCode = (coupon is null ? null : DynamicWorkflowEngine.GetString(coupon, "code"))
                            ?? "STUDIO10";
        return (matched, percent, assumedBasket, couponCode.ToUpperInvariant());
    }

    /// <summary>First validation error message, or null when the graph can run.</summary>
    public static string? ValidateAutomationGraph(WorkflowGraph graph) =>
        WorkflowValidator.Validate(graph).Errors.FirstOrDefault()?.Message;

    private List<WorkflowValidationIssue> ValidateGenericGraph(WorkflowGraph graph) =>
        WorkflowValidator.Validate(graph,
                configuration.GetValue<bool>("HttpNode:AllowPrivateTargets")).Errors
            .Select(e => new WorkflowValidationIssue(e.Code, e.Message, e.NodeId)).ToList();

    // ── Workflow persistence (versioned) ────────────────────────────────────
    [HttpGet("workflows/default")]
    public IActionResult DefaultWorkflow() => Ok(StudioDefaults.DefaultWorkflow());

    [HttpGet("workflows")]
    public async Task<IActionResult> Workflows([FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        var all = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == tenantId).OrderByDescending(w => w.Version).ToListAsync(ct);
        // Latest version decides the badge, but an older published version
        // keeps running while a newer draft is edited — surface both so
        // the list never reads "Nháp" for a workflow that is live (P5-C).
        var publishedByName = all.Where(w => w.Status == "published")
            .GroupBy(w => w.Name)
            .ToDictionary(g => g.Key, g => (int?)g.Max(w => w.Version));
        return Ok(all.GroupBy(w => w.Name).Select(g => g.First())
            .Select(w => WorkflowDto(w, publishedVersion:
                publishedByName.GetValueOrDefault(w.Name))));
    }

    [HttpGet("workflows/{id:int}")]
    public async Task<IActionResult> WorkflowById(int id, CancellationToken ct)
    {
        WorkflowDefinition? w = await db.Workflows.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (w is null) return NotFound(new { error = "Không tìm thấy quy trình." });
        IActionResult? rowError = await tenantScope.CheckRowAsync(db, HttpContext, w.TenantId, ct);
        if (rowError is not null) return rowError;
        int? publishedVersion = await db.Workflows.AsNoTracking()
            .Where(x => x.TenantId == w.TenantId && x.Name == w.Name &&
                        x.Status == "published")
            .MaxAsync(x => (int?)x.Version, ct);
        return Ok(WorkflowDto(w, publishedVersion: publishedVersion));
    }

    [HttpGet("workflows/versions")]
    public async Task<IActionResult> WorkflowVersions(
        [FromQuery] string name, [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        var versions = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == scope.TenantId && w.Name == name)
            .OrderByDescending(w => w.Version).ToListAsync(ct);
        int? publishedVersion = versions.Where(w => w.Status == "published")
            .Select(w => (int?)w.Version).Max();
        return Ok(versions.Select(w =>
            WorkflowDto(w, publishedVersion: publishedVersion)));
    }

    [HttpPost("workflows")]
    public async Task<IActionResult> SaveWorkflow([FromBody] SaveWorkflowRequest input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
            return BadRequest(new { error = "Hãy đặt tên cho quy trình." });
        if (input.Status is not ("draft" or "published"))
            return BadRequest(new { error = "Trạng thái phải là draft (nháp) hoặc published (đã xuất bản)." });
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        input.TenantId = scope.TenantId!;
        var errors = ValidateGenericGraph(input.Graph);
        if (errors.Count > 0) return BadRequest(new { errors });
        // Static rule analysis before publish (branch A): warnings never
        // block and drafts are never blocked; only a severe conflict
        // (same conditions, different results / hit-policy violation in a
        // referenced decision table) refuses the publish.
        RuleStaticAnalysisService.Report staticAnalysis =
            await ruleAnalysis.AnalyzeGraphAsync(input.TenantId, input.Graph, ct);
        if (input.Status == "published" && staticAnalysis.HasBlockingConflicts)
            return BadRequest(new
            {
                error = staticAnalysis.SummaryVi,
                code = "static-analysis-conflict",
                staticAnalysis
            });
        // QuotaGate covers isNewName + quota check + save atomically.
        using IDisposable quotaLock = await QuotaGate.AcquireAsync(ct);
        // New workflow name = new quota slot; saving a new version is free.
        bool isNewName = !await db.Workflows.AnyAsync(
            w => w.TenantId == input.TenantId && w.Name == input.Name, ct);
        if (isNewName)
        {
            BillingService.QuotaCheck quota =
                await billing.CheckAsync(input.TenantId, "workflow", ct);
            if (!quota.Allowed)
            {
                UserAuthService.SessionUser? actor = userAuth.Resolve(HttpContext);
                await audit.RecordAsync(input.TenantId, actor?.Email ?? "",
                    "quota.blocked",
                    (quota.ErrorVi ?? "Vượt hạn mức quy trình.") +
                    $" (chưa lưu được quy trình “{input.Name.Trim()}” ở trạng thái " +
                    $"{(input.Status == "published" ? "xuất bản" : "nháp")})",
                    actorUserId: actor?.Id ?? 0, targetType: "Workflow", ct: ct);
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { error = quota.ErrorVi });
            }
        }
        // Optimistic concurrency: refuse to silently overwrite a newer
        // version saved by someone else since this editor loaded.
        if (input.ExpectedVersion is { } expected)
        {
            int current = await saveService.CurrentVersionAsync(input.TenantId, input.Name, ct);
            if (current != expected)
                return Conflict(new
                {
                    error = $"Quy trình này đã được lưu thành phiên bản {current} bởi người khác " +
                            $"(bạn đang sửa từ phiên bản {expected}). Hãy tải lại bản mới nhất " +
                            "rồi áp dụng lại thay đổi của bạn để tránh ghi đè.",
                    code = "version-conflict",
                    currentVersion = current,
                    expectedVersion = expected
                });
        }
        WorkflowDefinition def = await saveService.SaveAsync(
            input.TenantId, input.Name, input.Description, input.Status, input.Graph,
            createdBy: "user", agentName: null, ct,
            savedByName: userAuth.Resolve(HttpContext)?.DisplayName);
        // Audit EVERY save (draft and publish), even for ApiKey/public-
        // tenant saves with no user session (actor blank) — a saved draft
        // must never be invisible in the Nhật ký page (blind round 6:
        // only publishes were recorded). Details carry the workflow name
        // so Nhật ký search by name finds the row.
        UserAuthService.SessionUser? saver = scope.User ??
            userAuth.Resolve(HttpContext);
        await audit.RecordAsync(input.TenantId, saver?.Email ?? "",
            input.Status == "published" ? "workflow.publish" : "workflow.save_draft",
            input.Status == "published"
                ? $"Xuất bản quy trình “{def.Name}” (phiên bản {def.Version})."
                : $"Lưu nháp quy trình “{def.Name}” (phiên bản {def.Version}).",
            actorUserId: saver?.Id ?? 0, targetType: "Workflow",
            targetId: def.Id.ToString(), ct: ct);
        int? publishedVersion = input.Status == "published" ? def.Version
            : await db.Workflows.AsNoTracking()
                .Where(w => w.TenantId == def.TenantId && w.Name == def.Name &&
                            w.Status == "published")
                .MaxAsync(w => (int?)w.Version, ct);
        log.Audit(input.Status == "published" ? "studio.workflow.publish" : "studio.workflow.save",
            "Workflow", def.Id.ToString(), isSuccess: true, newStatus: def.Status,
            extraData: new { name = def.Name, version = def.Version, tenant = def.TenantId });
        return Created($"/api/studio/workflows/{def.Id}",
            WorkflowDto(def, publishedVersion: publishedVersion,
                staticAnalysis: staticAnalysis));
    }

    public static object WorkflowDto(WorkflowDefinition w, bool secretCleared = false,
        int? publishedVersion = null,
        RuleStaticAnalysisService.Report? staticAnalysis = null)
    {
        string triggerType = "manual";
        string? scheduleCron = null;
        try
        {
            WorkflowGraph? graph = JsonSerializer.Deserialize<WorkflowGraph>(w.GraphJson, SeedData.JsonOptions);
            WorkflowNode? trigger = graph?.Nodes.FirstOrDefault(n =>
                n.Type is "webhook-trigger" or "schedule-trigger" or "trigger");
            if (trigger is not null)
            {
                triggerType = trigger.Type switch
                {
                    // P5: surface the chosen trigger source in the list.
                    "webhook-trigger" => DataTriggerService.TriggerSourceOf(trigger) switch
                    {
                        "data" => "data",
                        "both" => "data+webhook",
                        _ => "webhook"
                    },
                    "schedule-trigger" => "schedule",
                    _ => DynamicWorkflowEngine.GetString(trigger, "triggerKind") ?? "crud"
                };
                if (trigger.Type == "schedule-trigger")
                    scheduleCron = DynamicWorkflowEngine.GetString(trigger, "cron");
            }
            else if (graph?.Metadata.GetValueOrDefault("templateType") == "pricing")
                triggerType = "pricing";
        }
        catch { /* keep defaults */ }
        return new
        {
            w.Id, w.TenantId, w.Name, w.Status, w.Version, w.CreatedAt, w.UpdatedAt,
            // Latest published version of this workflow name (null = never
            // published). When Status is draft but this is set, that older
            // published version is still the one running.
            PublishedVersion = publishedVersion,
            w.Description, w.WebhookKey,
            WebhookPath = w.WebhookKey is null ? null : $"/api/hooks/{w.WebhookKey}",
            w.NextRunAtUtc, w.LastRunAtUtc,
            TriggerType = triggerType,
            w.CreatedBy, w.AgentName,
            // True only on a fresh clone whose inherited secret was
            // cleared: the UI tells the owner to set a new one.
            SecretCleared = secretCleared,
            ScheduleCron = scheduleCron,
            // Secrets never leave the server: webhook secret / literal
            // auth headers are masked (see GraphSecretRedactor). Saving
            // the mask back keeps the stored value.
            Graph = GraphSecretRedactor.RedactJson(w.GraphJson),
            // Pre-publish static-analysis findings (save response only;
            // null on list/get so payloads stay lean).
            StaticAnalysis = staticAnalysis
        };
    }


    public sealed record QuotaBlockedInput(
        string? TenantId, string? ActionLabel, string? WorkflowName);

    /// <summary>
    /// P6-B (blind vòng 8): giao diện chặn tạo quy trình thứ 6 ngay từ
    /// đầu (đầy hạn mức) nên không gọi API lưu — trước đây Nhật ký không
    /// có dòng nào cho lần chặn đó. Endpoint này để giao diện báo lần
    /// chặn; máy chủ KIỂM TRA LẠI hạn mức (không tin client) và chỉ ghi
    /// audit quota.blocked khi shop thật sự đầy hạn mức, kèm lý do +
    /// hạn mức + thao tác bị chặn, tìm được trong Nhật ký.
    /// </summary>
    [HttpPost("workflows/quota-blocked")]
    public async Task<IActionResult> QuotaBlocked(
        [FromBody] QuotaBlockedInput input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId ?? "default", ct);
        if (!scope.Ok) return scope.Error!;
        // MSEC102 (wave15 licensed audit): reporting a quota block writes
        // audit state, so a signed-in user needs workflows.manage as
        // declared. ApiKey/public-seed callers keep existing behaviour.
        if (scope.User is { } quotaUser &&
            !quotaUser.Has(Permissions.WorkflowsManage))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Tài khoản của bạn chưa có quyền quản lý quy trình " +
                        "(workflows.manage). Hãy nhờ quản trị shop (Admin) " +
                        "thực hiện hoặc cấp quyền."
            });
        string tenantId = scope.TenantId!;
        // MSEC201 (wave15): 8 concurrent quota-blocked reports produced
        // 2 exceptions on the SQLite test host — CheckAsync mutates the
        // shared in-memory quota tracker (reset + record snapshot) and
        // the audit insert is a write; SQLite allows one writer at a
        // time, so parallel reports raced into "database is locked"
        // 500s. Serialize check+audit through the same QuotaGate as
        // every other quota path (single-instance demo). On Postgres
        // (live VPS) concurrent inserts would not lock each other out,
        // but the shared tracker reset still needs the gate; the cost
        // is negligible for this rare endpoint.
        using IDisposable quotaLock = await QuotaGate.AcquireAsync(ct);
        BillingService.QuotaCheck quota =
            await billing.CheckAsync(tenantId, "workflow", ct);
        if (quota.Allowed)
            return Ok(new
            {
                blocked = false,
                used = quota.Usage.Workflows,
                max = quota.Plan.MaxWorkflows == int.MaxValue
                    ? (int?)null : quota.Plan.MaxWorkflows
            });
        string action = string.IsNullOrWhiteSpace(input.ActionLabel)
            ? "Tạo quy trình mới" : input.ActionLabel.Trim();
        string name = string.IsNullOrWhiteSpace(input.WorkflowName)
            ? "" : $" “{input.WorkflowName.Trim()}”";
        UserAuthService.SessionUser? actor = scope.User ??
            userAuth.Resolve(HttpContext);
        await audit.RecordAsync(tenantId, actor?.Email ?? "",
            "quota.blocked",
            (quota.ErrorVi ?? "Vượt hạn mức quy trình.") +
            $" (bị chặn khi: {action}{name}; đã dùng " +
            $"{quota.Usage.Workflows}/{quota.Plan.MaxWorkflows} quy trình " +
            $"của gói {quota.Plan.NameVi})",
            actorUserId: actor?.Id ?? 0, targetType: "Workflow", ct: ct);
        return Ok(new
        {
            blocked = true,
            used = quota.Usage.Workflows,
            max = quota.Plan.MaxWorkflows,
            error = quota.ErrorVi
        });
    }

    // ── "Workflow của tôi": duplicate / rename / delete ─────────────────────
    [HttpPost("workflows/{id:int}/duplicate")]
    public async Task<IActionResult> DuplicateWorkflow(int id, CancellationToken ct)
    {
        WorkflowDefinition? source = await db.Workflows.AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == id, ct);
        if (source is null) return NotFound(new { error = "Không tìm thấy quy trình." });
        IActionResult? rowError = await tenantScope.CheckRowAsync(db, HttpContext, source.TenantId, ct);
        if (rowError is not null) return rowError;
        using IDisposable quotaLock = await QuotaGate.AcquireAsync(ct);
        BillingService.QuotaCheck quota = await billing.CheckAsync(source.TenantId, "workflow", ct);
        if (!quota.Allowed)
        {
            UserAuthService.SessionUser? actor = userAuth.Resolve(HttpContext);
            await audit.RecordAsync(source.TenantId, actor?.Email ?? "",
                "quota.blocked",
                (quota.ErrorVi ?? "Vượt hạn mức quy trình.") +
                $" (nhân bản quy trình “{source.Name}”)",
                actorUserId: actor?.Id ?? 0, targetType: "Workflow", ct: ct);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = quota.ErrorVi });
        }
        string baseName = source.Name + " (bản sao)";
        string name = baseName;
        int suffix = 2;
        while (await db.Workflows.AnyAsync(
                   w => w.TenantId == source.TenantId && w.Name == name, ct))
            name = $"{baseName} {suffix++}";
        WorkflowGraph? graph = JsonSerializer.Deserialize<WorkflowGraph>(source.GraphJson, SeedData.JsonOptions);
        bool hasWebhook = graph?.Nodes.Any(n => n.Type == "webhook-trigger") == true;
        // A clone never inherits secrets: it gets its own webhook URL and
        // the owner sets a fresh secret, so rotating/sharing one
        // workflow's secret never silently affects the other.
        bool secretCleared = graph is not null && GraphSecretRedactor.ClearSecrets(graph);
        var copy = new WorkflowDefinition
        {
            TenantId = source.TenantId, Name = name, Status = "draft",
            Description = source.Description,
            GraphJson = graph is null
                ? source.GraphJson
                : JsonSerializer.Serialize(graph, SeedData.JsonOptions),
            Version = 1,
            // A copy gets its OWN webhook key; the original URL stays untouched.
            WebhookKey = hasWebhook ? WorkflowSaveService.GenerateWebhookKey() : null,
            UpdatedAt = DateTime.UtcNow
        };
        db.Workflows.Add(copy);
        await db.SaveChangesAsync(ct);
        UserAuthService.SessionUser? dupActor = userAuth.Resolve(HttpContext);
        await audit.RecordAsync(source.TenantId, dupActor?.Email ?? "",
            "workflow.duplicate",
            $"Nhân bản quy trình “{source.Name}” thành bản nháp “{copy.Name}”.",
            actorUserId: dupActor?.Id ?? 0, targetType: "Workflow",
            targetId: copy.Id.ToString(), ct: ct);
        return Created($"/api/studio/workflows/{copy.Id}",
            WorkflowDto(copy, secretCleared));
    }

    public sealed class RenameWorkflowRequest
    {
        public string Name { get; set; } = string.Empty;
    }

    [HttpPut("workflows/{id:int}/rename")]
    public async Task<IActionResult> RenameWorkflow(
        int id, [FromBody] RenameWorkflowRequest input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
            return BadRequest(new { error = "Hãy nhập tên mới cho quy trình." });
        WorkflowDefinition? source = await db.Workflows.FirstOrDefaultAsync(w => w.Id == id, ct);
        if (source is null) return NotFound(new { error = "Không tìm thấy quy trình." });
        IActionResult? rowError = await tenantScope.CheckRowAsync(db, HttpContext, source.TenantId, ct);
        if (rowError is not null) return rowError;
        string newName = input.Name.Trim();
        if (await db.Workflows.AnyAsync(w => w.TenantId == source.TenantId &&
                w.Name == newName && w.Name != source.Name, ct))
            return BadRequest(new { error = $"Đã có quy trình tên “{newName}”. Hãy chọn tên khác." });
        string oldName = source.Name;
        var versions = await db.Workflows
            .Where(w => w.TenantId == source.TenantId && w.Name == source.Name).ToListAsync(ct);
        foreach (WorkflowDefinition v in versions)
        {
            v.Name = newName;
            v.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        UserAuthService.SessionUser? renameActor = userAuth.Resolve(HttpContext);
        await audit.RecordAsync(source.TenantId, renameActor?.Email ?? "",
            "workflow.rename",
            $"Đổi tên quy trình “{oldName}” thành “{newName}”.",
            actorUserId: renameActor?.Id ?? 0, targetType: "Workflow",
            targetId: source.Id.ToString(), ct: ct);
        return Ok(WorkflowDto(versions.OrderByDescending(v => v.Version).First(),
            publishedVersion: versions.Where(v => v.Status == "published")
                .Select(v => (int?)v.Version).Max()));
    }

    [HttpDelete("workflows/{id:int}")]
    public async Task<IActionResult> DeleteWorkflow(int id, CancellationToken ct)
    {
        WorkflowDefinition? source = await db.Workflows.AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == id, ct);
        if (source is null) return NotFound(new { error = "Không tìm thấy quy trình." });
        IActionResult? rowError = await tenantScope.CheckRowAsync(db, HttpContext, source.TenantId, ct);
        if (rowError is not null) return rowError;
        // Delete every version of this workflow name; run history is kept.
        int deleted = await db.Workflows
            .Where(w => w.TenantId == source.TenantId && w.Name == source.Name)
            .ExecuteDeleteAsync(ct);
        UserAuthService.SessionUser? deleteActor = userAuth.Resolve(HttpContext);
        await audit.RecordAsync(source.TenantId, deleteActor?.Email ?? "",
            "workflow.delete",
            $"Xoá quy trình “{source.Name}” ({deleted} phiên bản).",
            actorUserId: deleteActor?.Id ?? 0, targetType: "Workflow",
            targetId: source.Id.ToString(), ct: ct);
        return Ok(new { deleted = true, name = source.Name, versionsDeleted = deleted });
    }

    // ── PDF templates (versioned) ───────────────────────────────────────────
    [HttpGet("pdf-templates/default")]
    public IActionResult DefaultPdfTemplate()
    {
        PdfTemplate template = StudioDefaults.DefaultPdfTemplate();
        template.Bands = StudioPdfRenderer.NormalizeBands(template);
        template.Blocks = [];
        return Ok(new { template, variables = StudioDefaults.PdfVariables });
    }

    [HttpGet("pdf-templates")]
    public async Task<IActionResult> PdfTemplates([FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        var all = await db.PdfTemplates.AsNoTracking()
            .Where(t => t.TenantId == tenantId).OrderByDescending(t => t.Version).ToListAsync(ct);
        return Ok(all.GroupBy(t => t.Name).Select(g => g.First()).Select(PdfTemplateDto));
    }

    [HttpGet("pdf-templates/{id:int}")]
    public async Task<IActionResult> PdfTemplateById(int id, CancellationToken ct)
    {
        PdfTemplateDefinition? t = await db.PdfTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (t is null) return NotFound(new { error = "Không tìm thấy mẫu PDF." });
        IActionResult? rowError = await tenantScope.CheckRowAsync(db, HttpContext, t.TenantId, ct);
        return rowError ?? Ok(PdfTemplateDto(t));
    }

    [HttpGet("pdf-templates/versions")]
    public async Task<IActionResult> PdfTemplateVersions(
        [FromQuery] string name, [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        return Ok((await db.PdfTemplates.AsNoTracking()
            .Where(t => t.TenantId == scope.TenantId && t.Name == name)
            .OrderByDescending(t => t.Version).ToListAsync(ct)).Select(PdfTemplateDto));
    }

    [HttpPost("pdf-templates")]
    public async Task<IActionResult> SavePdfTemplate([FromBody] SavePdfTemplateRequest input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        input.TenantId = scope.TenantId!;
        string? error = ValidateTemplate(input.Template);
        if (error is not null) return BadRequest(new { error });
        if (input.Status is not ("draft" or "published"))
            return BadRequest(new { error = "Trạng thái phải là draft (nháp) hoặc published (đã xuất bản)." });
        string name = string.IsNullOrWhiteSpace(input.Name) ? input.Template.Name : input.Name.Trim();
        int version = (await db.PdfTemplates
            .Where(t => t.TenantId == input.TenantId && t.Name == name)
            .MaxAsync(t => (int?)t.Version, ct) ?? 0) + 1;
        var def = new PdfTemplateDefinition
        {
            TenantId = input.TenantId, Name = name, DocumentType = input.Template.DocumentType,
            Status = input.Status,
            TemplateJson = JsonSerializer.Serialize(input.Template, SeedData.JsonOptions),
            Version = version
        };
        db.PdfTemplates.Add(def);
        await db.SaveChangesAsync(ct);
        UserAuthService.SessionUser? pdfActor = scope.User ??
            userAuth.Resolve(HttpContext);
        await audit.RecordAsync(input.TenantId, pdfActor?.Email ?? "",
            input.Status == "published"
                ? "pdf-template.publish" : "pdf-template.save_draft",
            input.Status == "published"
                ? $"Xuất bản mẫu PDF “{def.Name}” (phiên bản {def.Version})."
                : $"Lưu nháp mẫu PDF “{def.Name}” (phiên bản {def.Version}).",
            actorUserId: pdfActor?.Id ?? 0, targetType: "PdfTemplate",
            targetId: def.Id.ToString(), ct: ct);
        return Created($"/api/studio/pdf-templates/{def.Id}", PdfTemplateDto(def));
    }

    [HttpPost("pdf-templates/render")]
    [HttpPost("pdf-templates/preview")]
    public async Task<IActionResult> RenderPdfTemplate(
        [FromBody] RenderPdfTemplateRequest input, CancellationToken ct)
    {
        PdfTemplate? template = input.Template;
        if (template is null && input.TemplateId is { } id)
        {
            PdfTemplateDefinition? def = await db.PdfTemplates.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == id, ct);
            if (def is null) return NotFound(new { error = "Không tìm thấy mẫu PDF." });
            IActionResult? rowError = await tenantScope.CheckRowAsync(
                db, HttpContext, def.TenantId, ct);
            if (rowError is not null) return rowError;
            template = JsonSerializer.Deserialize<PdfTemplate>(def.TemplateJson, SeedData.JsonOptions);
        }
        if (template is null)
            return BadRequest(new { error = "Hãy gửi mẫu PDF (template) hoặc mã mẫu đã lưu (templateId)." });
        string? error = ValidateTemplate(template);
        if (error is not null) return BadRequest(new { error });
        // Pricing runs against the caller's own shop settings when signed in.
        TenantScope.Result pricingScope = await tenantScope.ResolveAsync(
            db, HttpContext, input.Request.TenantId, ct);
        if (pricingScope.Ok) input.Request.TenantId = pricingScope.TenantId!;
        try
        {
            (PricingResponse response, ShopSettings shop) =
                await pricing.EvaluateAsync(input.Request, "studio-pdf", ct, persistAudit: false);
            (byte[] bytes, var result) = await pdfRenderer.RenderAsync(
                template, input.Request, response, shop, ct);
            Response.Headers["X-Pdf-Page-Count"] = result.PageCount.ToString();
            Response.Headers["X-Execution-Id"] = response.ExecutionId.ToString();
            return File(bytes, "application/pdf", $"{template.DocumentType}-studio.pdf");
        }
        catch (UnknownTenantException ex) { return BadRequest(new { error = ex.Message }); }
    }

    private static string? ValidateTemplate(PdfTemplate template)
    {
        var blocks = StudioPdfRenderer.NormalizeBands(template).SelectMany(b => b.Controls).ToList();
        if (blocks.Count == 0) return "Mẫu PDF chưa có khối nội dung nào — hãy kéo thả ít nhất một khối.";
        if (blocks.Count > 80) return "Mẫu PDF có quá nhiều khối (tối đa 80).";
        foreach (PdfBlock block in blocks)
        {
            if (!StudioPdfRenderer.KnownBlockTypes.Contains(block.Type))
                return $"Khối '{block.Type}' không được hỗ trợ.";
            if (!StudioPdfRenderer.KnownConditions.Contains(block.Condition ?? "always"))
                return $"Điều kiện hiển thị '{block.Condition}' không được hỗ trợ.";
            if ((block.Text?.Length ?? 0) > 2000)
                return "Nội dung một khối quá dài (tối đa 2000 ký tự).";
        }
        return null;
    }

    private static object PdfTemplateDto(PdfTemplateDefinition t) => new
    {
        t.Id, t.TenantId, t.Name, t.DocumentType, t.Status, t.Version, t.CreatedAt,
        Template = JsonDocument.Parse(t.TemplateJson).RootElement
    };

    /// <summary>Download a PDF generated by a generatePdf workflow step.
    /// Requires a signed-in user of the same tenant (or host admin), or the
    /// correct ApiKey header. Fresh session check: suspensions apply.</summary>
    [HttpGet("pdf-files/{id:guid}")]
    public async Task<IActionResult> PdfFile(Guid id, CancellationToken ct)
    {
        GeneratedPdfFile? file = await db.GeneratedPdfFiles.AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, ct);
        if (file is null)
            return NotFound(new { error = "Không tìm thấy file PDF này." });
        string? apiKey = configuration["ApiKey"];
        bool apiKeyOk = !string.IsNullOrWhiteSpace(apiKey) &&
            string.Equals(Request.Headers["X-Api-Key"], apiKey, StringComparison.Ordinal);
        if (!apiKeyOk)
        {
            UserAuthService.FreshSession fresh =
                await userAuth.ResolveFreshAsync(db, HttpContext, ct);
            if (!fresh.Ok)
                return StatusCode(fresh.Status, new { error = fresh.Error });
            if (!fresh.User!.IsHostAdmin && fresh.User.TenantId != file.TenantId)
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "File PDF này thuộc shop khác nên bạn không tải được."
                });
        }
        return File(file.Bytes, "application/pdf", file.FileName);
    }

    // ── Outbox ──────────────────────────────────────────────────────────────
    [HttpGet("outbox")]
    public async Task<IActionResult> Outbox(
        [FromQuery] string tenantId = "default", [FromQuery][Range(1, 200)] int take = 50, CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        return Ok(await db.Outbox.AsNoTracking()
            .Where(o => o.TenantId == scope.TenantId)
            .OrderByDescending(o => o.Id).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct));
    }
}

/// <summary>Sanitized license status (tier/features/expiry/valid only).</summary>
[ApiController]
[Route("api/license")]
public sealed class LicenseController(
    LicenseState licenseState, LicenseBootstrap.LicenseMaterial licenseMaterial) : ControllerBase
{
    [HttpGet("status")]
    public IActionResult Status() =>
        Ok(LicenseBootstrap.StatusPayload(licenseState, licenseMaterial));
}
