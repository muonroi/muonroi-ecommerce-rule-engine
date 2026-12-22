using System.Text.Json;

namespace MuonroiRuleEngine.Api.Domain;

// ── Workflow Studio graph ────────────────────────────────────────────────────
// Shape intentionally matches the Muonroi UI Engine graph contract
// (GET /ui-engine/catalog/graph): { workflow, nodes[], edges[], metadata }.
// Extra studio fields (type/x/y/config) ride along so the licensed
// rule-flow-designer component can swap in later without a data migration.

public sealed class WorkflowGraph
{
    public string Workflow { get; set; } = "ecommerce-pricing";
    public List<WorkflowNode> Nodes { get; set; } = [];
    public List<WorkflowEdge> Edges { get; set; } = [];
    public Dictionary<string, string> Metadata { get; set; } = new();
}

public sealed class WorkflowNode
{
    public string Id { get; set; } = string.Empty;
    /// <summary>cart|stock|tier|generatedDiscount|decisionTable|coupon|customDiscount|shipping|tax|risk|final|pdfOutput</summary>
    public string Type { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int Order { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>Free-form per-type config; the simulation service reads known keys only.</summary>
    public Dictionary<string, JsonElement> Config { get; set; } = new();
    public Dictionary<string, string> Metadata { get; set; } = new();
}

public sealed class WorkflowEdge
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public string Kind { get; set; } = "dependsOn";
}

public sealed class SimulateWorkflowRequest
{
    public WorkflowGraph Graph { get; set; } = new();
    public PricingRequest Request { get; set; } = new();
}

public sealed record WorkflowValidationIssue(string Code, string Message, string? NodeId);

public sealed record NodeEffect(
    string NodeId, string Type, string Label, int Step,
    string EffectText, decimal? AmountDelta, bool IsSuccess);

public sealed class SimulateWorkflowResponse
{
    public bool IsValid { get; set; }
    public List<WorkflowValidationIssue> Errors { get; set; } = [];
    public List<WorkflowValidationIssue> Warnings { get; set; } = [];
    public List<string> ExecutionOrder { get; set; } = [];
    public List<NodeEffect> NodeEffects { get; set; } = [];
    public PricingResponse? Baseline { get; set; }
    public PricingResponse? Result { get; set; }
    public decimal DeltaVsBaseline { get; set; }
    public List<string> Explanations { get; set; } = [];
    /// <summary>Same tree as Result.DecisionTrace, hoisted for convenience:
    /// core pricing group + configured workflow nodes, áp/không áp + lý do.</summary>
    public Services.DecisionTraceView? DecisionTrace { get; set; }
    public string PdfDocumentType { get; set; } = "invoice";
}

public sealed class SaveWorkflowRequest
{
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = "Quy trình tính giá";
    /// <summary>draft | published</summary>
    public string Status { get; set; } = "draft";
    public string? Description { get; set; }
    public WorkflowGraph Graph { get; set; } = new();
    /// <summary>Optimistic-concurrency guard: version the editor loaded.
    /// When set and the stored latest version differs, save returns 409
    /// instead of silently overwriting someone else's newer version.</summary>
    public int? ExpectedVersion { get; set; }
}

/// <summary>Manual "Chạy thật ngay" run of a generic/automation graph.</summary>
public sealed class ManualRunRequest
{
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = "Quy trình của tôi";
    public int? WorkflowId { get; set; }
    public WorkflowGraph Graph { get; set; } = new();
    /// <summary>Input facts (key/value rows from the Studio form).</summary>
    public Dictionary<string, JsonElement> Record { get; set; } = new();
}

// ── PDF Studio template ──────────────────────────────────────────────────────
// Block-based template: the server renders blocks to sanitized HTML, so no
// arbitrary user HTML/script ever reaches the Muonroi PDF engine.

public sealed class PdfTemplate
{
    public string Name { get; set; } = "Hoá đơn mặc định";
    public string DocumentType { get; set; } = "invoice"; // invoice|quotation|decision-report
    public PdfPageSettings Page { get; set; } = new();
    /// <summary>DevExpress-style bands. When empty, Blocks is normalized into bands.</summary>
    public List<PdfBand> Bands { get; set; } = [];
    /// <summary>Flat block list (phase-2 draft shape, kept for compatibility).</summary>
    public List<PdfBlock> Blocks { get; set; } = [];
}

public sealed class PdfPageSettings
{
    public string Size { get; set; } = "A4"; // A4|Letter
    public string Orientation { get; set; } = "Portrait"; // Portrait|Landscape
    public int MarginMm { get; set; } = 15;
}

/// <summary>Report band: reportHeader|pageHeader|detail|reportFooter|pageFooter.</summary>
public sealed class PdfBand
{
    public string Id { get; set; } = string.Empty;
    public string Type { get; set; } = "detail";
    public string Label { get; set; } = string.Empty;
    public List<PdfBlock> Controls { get; set; } = [];
}

public sealed class PdfBlock
{
    public string Id { get; set; } = string.Empty;
    /// <summary>brandHeader|shopInfo|customerInfo|heading|text|itemsTable|discountLines|totals|
    /// conditionalBadge|note|terms|qrPlaceholder|signature|divider|spacer</summary>
    public string Type { get; set; } = "text";
    public string Text { get; set; } = string.Empty;
    /// <summary>always|requiresReview|vip|couponApplied|approved|review|rejected</summary>
    public string Condition { get; set; } = "always";
    /// <summary>Bound field expression, e.g. {{order.total}} (field controls).</summary>
    public string? Expression { get; set; }
    /// <summary>Display format hint: currency|date|text.</summary>
    public string? Format { get; set; }
    public int WidthPercent { get; set; } = 100;
    public PdfBlockStyle Style { get; set; } = new();
}

public sealed class PdfBlockStyle
{
    public string? Color { get; set; }
    public string Align { get; set; } = "left"; // left|center|right
    public int FontSize { get; set; } = 11;
    public bool Bold { get; set; }
    public string? Background { get; set; }
}

public sealed class SavePdfTemplateRequest
{
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = "Hoá đơn mặc định";
    public string Status { get; set; } = "draft"; // draft|published
    public PdfTemplate Template { get; set; } = new();
}

public sealed class RenderPdfTemplateRequest
{
    /// <summary>Inline draft template (preview before saving). Wins over TemplateId.</summary>
    public PdfTemplate? Template { get; set; }
    /// <summary>Saved template definition id.</summary>
    public int? TemplateId { get; set; }
    public PricingRequest Request { get; set; } = new();
}

// ── Generic workflow (CRUD rules / campaign) ─────────────────────────────────

public sealed class GenericSimulateRequest
{
    public WorkflowGraph Graph { get; set; } = new();
    public string TenantId { get; set; } = "default";
    public string Entity { get; set; } = "products";
    public string Operation { get; set; } = "Create";
    /// <summary>Sample record fields (dry-run, nothing is saved).</summary>
    public Dictionary<string, JsonElement> Record { get; set; } = new();
}

public sealed class CampaignRequest
{
    public WorkflowGraph Graph { get; set; } = new();
    public string TenantId { get; set; } = "default";
}

/// <summary>One executed (or skipped) step. Status: ran|skipped|error.
/// Output is the fact snapshot after the step (values truncated).</summary>
public sealed record WorkflowStepTrace(
    string NodeId, string Type, string Label, string EffectText, bool IsSuccess,
    string Status = "ran", double DurationMs = 0, string? Error = null,
    Dictionary<string, object?>? Output = null);

public sealed class GenericRunResult
{
    public bool Rejected { get; set; }
    public string? RejectMessage { get; set; }
    /// <summary>Hard failure (e.g. HTTP node error without continue-on-error).</summary>
    public bool Failed { get; set; }
    public string? ErrorMessage { get; set; }
    /// <summary>At least one step errored but the run continued (partial).</summary>
    public bool HasErrors { get; set; }
    public Dictionary<string, object?> Record { get; set; } = new();
    public List<WorkflowStepTrace> Trace { get; set; } = [];
    public List<string> Actions { get; set; } = [];
}
