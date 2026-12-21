using System.Text.Json;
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
    LicenseState licenseState,
    LicenseBootstrap.LicenseMaterial licenseMaterial) : ControllerBase
{
    // ── Templates & capabilities ────────────────────────────────────────────
    [HttpGet("workflow-templates")]
    public IActionResult WorkflowTemplates() => Ok(new object[]
    {
        new { key = "pricing", title = "Tính giá & đơn hàng",
              description = "Ví dụ: khách VIP được giảm 15%, đơn lớn cần duyệt.",
              graph = StudioDefaults.DefaultWorkflow() },
        new { key = "crud", title = "Quy tắc cho dữ liệu (CRUD)",
              description = "Ví dụ: chặn sản phẩm giá âm, tự cộng phí cho đồ điện tử.",
              graph = StudioDefaults.CrudTemplate() },
        new { key = "campaign", title = "Chạy campaign",
              description = "Ví dụ: tặng coupon VIP15 cho khách VIP.",
              graph = StudioDefaults.CampaignTemplate() },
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
            return result.IsValid ? Ok(result) : BadRequest(result);
        }
        catch (UnknownTenantException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpPost("workflows/simulate-generic")]
    public async Task<IActionResult> SimulateGeneric(
        [FromBody] GenericSimulateRequest input, CancellationToken ct)
    {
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
            estimatedCost = decimal.Round(matched.Count * assumedBasket * percent / 100m, 2),
            couponCodePreview = couponCode,
            note = "Ước tính = số khách khớp × giỏ hàng giả định × % giảm. Chưa gửi gì cả."
        });
    }

    [HttpPost("campaigns/run")]
    public async Task<IActionResult> RunCampaign([FromBody] CampaignRequest input, CancellationToken ct)
    {
        var errors = ValidateGenericGraph(input.Graph);
        if (errors.Count > 0) return BadRequest(new { errors });
        var (matched, percent, assumedBasket, couponCode) = await CampaignAudienceAsync(input, ct);
        int outboxBefore = await db.Outbox.CountAsync(o => o.TenantId == input.TenantId, ct);
        var traces = new List<WorkflowStepTrace>();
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
        }
        int outboxCreated = await db.Outbox.CountAsync(o => o.TenantId == input.TenantId, ct) - outboxBefore;
        return Ok(new
        {
            matchedCount = matched.Count,
            couponCode,
            discountPercent = percent,
            estimatedCost = decimal.Round(matched.Count * assumedBasket * percent / 100m, 2),
            outboxCreated,
            trace = traces,
            note = "Đã tạo coupon và ghi thông báo vào outbox. Hệ thống demo không gửi email/SMS thật."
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
        decimal assumedBasket = discount is null ? 200m
            : DynamicWorkflowEngine.GetDecimal(discount, "assumedBasket") ?? 200m;
        string couponCode = (coupon is null ? null : DynamicWorkflowEngine.GetString(coupon, "code"))
                            ?? "STUDIO10";
        return (matched, percent, assumedBasket, couponCode.ToUpperInvariant());
    }

    private static List<WorkflowValidationIssue> ValidateGenericGraph(WorkflowGraph graph)
    {
        var errors = new List<WorkflowValidationIssue>();
        if (graph.Nodes.Count == 0)
            errors.Add(new("empty-graph", "Quy trình chưa có bước nào.", null));
        foreach (WorkflowNode n in graph.Nodes)
            if (!DynamicWorkflowEngine.GenericTypes.Contains(n.Type))
                errors.Add(new("unknown-type", $"Bước '{n.Label}' có loại không hỗ trợ: {n.Type}.", n.Id));
        // Cycle check (Kahn)
        var ids = graph.Nodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var indegree = graph.Nodes.ToDictionary(n => n.Id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var outgoing = graph.Nodes.ToDictionary(n => n.Id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowEdge e in graph.Edges.Where(e => ids.Contains(e.From) && ids.Contains(e.To)))
        {
            outgoing[e.From].Add(e.To);
            indegree[e.To]++;
        }
        var queue = new Queue<string>(indegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        int seen = 0;
        while (queue.Count > 0)
        {
            seen++;
            foreach (string to in outgoing[queue.Dequeue()])
                if (--indegree[to] == 0) queue.Enqueue(to);
        }
        if (seen < graph.Nodes.Count)
            errors.Add(new("cycle", "Quy trình có vòng lặp — hãy xoá một đường nối để phá vòng.", null));
        return errors;
    }

    // ── Workflow persistence (versioned) ────────────────────────────────────
    [HttpGet("workflows/default")]
    public IActionResult DefaultWorkflow() => Ok(StudioDefaults.DefaultWorkflow());

    [HttpGet("workflows")]
    public async Task<IActionResult> Workflows([FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var all = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == tenantId).OrderByDescending(w => w.Version).ToListAsync(ct);
        return Ok(all.GroupBy(w => w.Name).Select(g => g.First()).Select(WorkflowDto));
    }

    [HttpGet("workflows/{id:int}")]
    public async Task<IActionResult> WorkflowById(int id, CancellationToken ct)
    {
        WorkflowDefinition? w = await db.Workflows.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return w is null ? NotFound(new { error = "Không tìm thấy quy trình." }) : Ok(WorkflowDto(w));
    }

    [HttpGet("workflows/versions")]
    public async Task<IActionResult> WorkflowVersions(
        [FromQuery] string name, [FromQuery] string tenantId = "default", CancellationToken ct = default) =>
        Ok((await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == tenantId && w.Name == name)
            .OrderByDescending(w => w.Version).ToListAsync(ct)).Select(WorkflowDto));

    [HttpPost("workflows")]
    public async Task<IActionResult> SaveWorkflow([FromBody] SaveWorkflowRequest input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
            return BadRequest(new { error = "Hãy đặt tên cho quy trình." });
        if (input.Status is not ("draft" or "published"))
            return BadRequest(new { error = "Trạng thái phải là draft (nháp) hoặc published (đã xuất bản)." });
        var errors = ValidateGenericGraph(input.Graph);
        if (errors.Count > 0) return BadRequest(new { errors });
        int version = (await db.Workflows
            .Where(w => w.TenantId == input.TenantId && w.Name == input.Name)
            .MaxAsync(w => (int?)w.Version, ct) ?? 0) + 1;
        var def = new WorkflowDefinition
        {
            TenantId = input.TenantId, Name = input.Name.Trim(), Status = input.Status,
            GraphJson = JsonSerializer.Serialize(input.Graph, SeedData.JsonOptions),
            Version = version
        };
        db.Workflows.Add(def);
        await db.SaveChangesAsync(ct);
        return Created($"/api/studio/workflows/{def.Id}", WorkflowDto(def));
    }

    private static object WorkflowDto(WorkflowDefinition w) => new
    {
        w.Id, w.TenantId, w.Name, w.Status, w.Version, w.CreatedAt,
        Graph = JsonDocument.Parse(w.GraphJson).RootElement
    };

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
        var all = await db.PdfTemplates.AsNoTracking()
            .Where(t => t.TenantId == tenantId).OrderByDescending(t => t.Version).ToListAsync(ct);
        return Ok(all.GroupBy(t => t.Name).Select(g => g.First()).Select(PdfTemplateDto));
    }

    [HttpGet("pdf-templates/{id:int}")]
    public async Task<IActionResult> PdfTemplateById(int id, CancellationToken ct)
    {
        PdfTemplateDefinition? t = await db.PdfTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return t is null ? NotFound(new { error = "Không tìm thấy mẫu PDF." }) : Ok(PdfTemplateDto(t));
    }

    [HttpGet("pdf-templates/versions")]
    public async Task<IActionResult> PdfTemplateVersions(
        [FromQuery] string name, [FromQuery] string tenantId = "default", CancellationToken ct = default) =>
        Ok((await db.PdfTemplates.AsNoTracking()
            .Where(t => t.TenantId == tenantId && t.Name == name)
            .OrderByDescending(t => t.Version).ToListAsync(ct)).Select(PdfTemplateDto));

    [HttpPost("pdf-templates")]
    public async Task<IActionResult> SavePdfTemplate([FromBody] SavePdfTemplateRequest input, CancellationToken ct)
    {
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
            template = JsonSerializer.Deserialize<PdfTemplate>(def.TemplateJson, SeedData.JsonOptions);
        }
        if (template is null)
            return BadRequest(new { error = "Hãy gửi mẫu PDF (template) hoặc mã mẫu đã lưu (templateId)." });
        string? error = ValidateTemplate(template);
        if (error is not null) return BadRequest(new { error });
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

    // ── Outbox ──────────────────────────────────────────────────────────────
    [HttpGet("outbox")]
    public async Task<IActionResult> Outbox(
        [FromQuery] string tenantId = "default", [FromQuery] int take = 50, CancellationToken ct = default) =>
        Ok(await db.Outbox.AsNoTracking()
            .Where(o => o.TenantId == tenantId)
            .OrderByDescending(o => o.Id).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct));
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
