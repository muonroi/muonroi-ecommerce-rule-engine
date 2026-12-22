using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// P5 (blind round 6): published automation workflows whose trigger source
/// includes new data ("Khi có đơn mới trong Dữ liệu" / "Cả hai") actually
/// run when a record is created in Data — manually (DynamicController) or
/// by Excel/CSV import (DataExchangeService). Before this, the sample
/// "notify ops for orders ≥ 500.000đ" workflow only waited for a webhook,
/// so an imported 650.000đ order produced no run and no history.
///
/// Rules:
///  - Only newly created records trigger. Re-importing/updating an
///    existing record (matched by mã đơn/SKU/email) never re-runs, and a
///    per-record guard (triggerRecordId in the stored run input) makes a
///    repeated call for the same record a no-op.
///  - History records the trigger source: TriggerType "data-create"
///    (tạo tay trong Dữ liệu) or "data-import" (nhập Excel/CSV); the run
///    input also carries triggerSource/triggerEntity/triggerRecordId.
///  - Every run counts toward the plan's monthly run quota (usage is
///    counted from WorkflowRuns). When quota is exhausted the run is
///    skipped, an audit "quota.blocked" row + warning log are written,
///    and the caller surfaces the block — the data itself still saves.
///  - Import also runs published CRUD "After" rules (templateType=crud,
///    operation=Create) which previously never fired on import at all;
///    their transforms are written back like DynamicController does.
///    "Before" rules cannot reject an already-imported row, so they do
///    not run on import (manual create still runs them before saving).
/// </summary>
public sealed class DataTriggerService(
    AppDbContext db, DynamicWorkflowEngine engine, WorkflowRunService runService,
    BillingService billing, AuditService audit,
    Muonroi.Logging.Abstractions.IMLog<DataTriggerService> log)
{
    public const string SourceCreate = "data-create";
    public const string SourceImport = "data-import";

    public sealed record CreatedRecord(int Id, Dictionary<string, object?> Facts);

    public sealed record Outcome(
        int Ran, int BlockedByQuota, IReadOnlyList<string> WorkflowNames,
        List<WorkflowStepTrace> Trace, List<string> Actions)
    {
        public static Outcome Empty { get; } = new(0, 0, [], [], []);
    }

    /// <summary>Trigger source of a webhook-trigger node; workflows saved
    /// before P5 have no triggerSource and stay webhook-only (no surprise
    /// runs/quota use until the owner picks a source and re-publishes).</summary>
    public static string TriggerSourceOf(WorkflowNode trigger) =>
        (DynamicWorkflowEngine.GetString(trigger, "triggerSource") ?? "webhook")
        .Trim().ToLowerInvariant();

    public static bool SourceIncludesData(string source) => source is "data" or "both";
    public static bool SourceIncludesWebhook(string source) => source is "webhook" or "both";

    /// <summary>Run every matching published workflow once per created
    /// record. <paramref name="includeCrudAfter"/> is true for import
    /// (manual create already ran CRUD rules in DynamicController).</summary>
    public async Task<Outcome> RunForCreatedRecordsAsync(
        string tenantId, string entity, IReadOnlyList<CreatedRecord> created,
        string source, bool includeCrudAfter, CancellationToken ct)
    {
        if (created.Count == 0) return Outcome.Empty;
        entity = entity.ToLowerInvariant();

        List<(WorkflowDefinition Def, WorkflowGraph Graph)> matches =
            await PublishedDataWorkflowsAsync(tenantId, entity, ct);
        if (includeCrudAfter)
        {
            foreach ((WorkflowDefinition def, WorkflowGraph graph) in
                     await engine.PublishedCrudWorkflowsAsync(
                         tenantId, entity, "Create", "After", ct))
                if (matches.All(m => m.Def.Name != def.Name))
                    matches.Add((def, graph));
        }
        if (matches.Count == 0) return Outcome.Empty;

        int ran = 0, blocked = 0;
        var names = new List<string>();
        var trace = new List<WorkflowStepTrace>();
        var actions = new List<string>();
        foreach (CreatedRecord record in created)
        {
            foreach ((WorkflowDefinition def, WorkflowGraph graph) in matches)
            {
                bool isCrud = graph.Nodes.Any(n => n.Type == "trigger") &&
                              !graph.Nodes.Any(n => n.Type == "webhook-trigger");
                // Quota check + dedupe + run + history persist must be
                // atomic enough that parallel creates/imports cannot race
                // past the monthly run limit or double-run one record.
                using IDisposable gate = await QuotaGate.AcquireAsync(ct);
                if (await AlreadyRanAsync(tenantId, def.Name, entity, record.Id, ct))
                    continue;
                BillingService.QuotaCheck quota =
                    await billing.CheckAsync(tenantId, "run", ct);
                if (!quota.Allowed)
                {
                    blocked++;
                    string detail =
                        $"Quy trình “{def.Name}” chưa chạy cho {EntityLabelVi(entity)} mới " +
                        $"({SourceLabelVi(source)}): {quota.ErrorVi}";
                    await audit.RecordAsync(tenantId, "", "quota.blocked", detail,
                        targetType: "WorkflowRun", targetId: def.Id.ToString(), ct: ct);
                    using (log.BeginProperty("TenantId", tenantId))
                        log.Warn("Data-trigger run blocked by quota: workflow {WorkflowName} " +
                                 "entity {Entity} record {RecordId} source {TriggerSource}",
                            def.Name, entity, record.Id, source);
                    actions.Add(detail);
                    continue;
                }

                Dictionary<string, object?> facts = BuildFacts(entity, record, source);
                await billing.RecordRunAsync(tenantId, ct);
                (WorkflowRun run, GenericRunResult result) =
                    await runService.ExecuteAndRecordAsync(
                        def, graph, tenantId, def.Name, source, facts,
                        entity, "Create", ct);
                ran++;
                if (!names.Contains(def.Name)) names.Add(def.Name);
                trace.AddRange(result.Trace);
                actions.AddRange(result.Actions);
                using (log.BeginProperty("TenantId", tenantId))
                    log.Info("Data-trigger run: workflow {WorkflowName} entity {Entity} " +
                             "record {RecordId} source {TriggerSource} status {RunStatus}",
                        def.Name, entity, record.Id, source, run.Status);

                // CRUD After rules may transform the record; persist that
                // like the manual-create path does. Automation (webhook-
                // trigger) runs are notify-style: no write-back.
                if (isCrud)
                {
                    DynamicRecord? stored = await db.DynamicRecords
                        .FirstOrDefaultAsync(r => r.Id == record.Id &&
                            r.TenantId == tenantId && r.Entity == entity, ct);
                    if (stored is not null)
                    {
                        var clean = result.Record
                            .Where(kv => !kv.Key.StartsWith("trigger", StringComparison.OrdinalIgnoreCase))
                            .ToDictionary(kv => kv.Key, kv => kv.Value,
                                StringComparer.OrdinalIgnoreCase);
                        stored.DataJson = JsonSerializer.Serialize(clean, SeedData.JsonOptions);
                        stored.UpdatedAt = DateTime.UtcNow;
                        await db.SaveChangesAsync(ct);
                    }
                }
            }
        }
        return new Outcome(ran, blocked, names, trace, actions);
    }

    /// <summary>Latest published version per name whose webhook-trigger
    /// source includes new data for this entity.</summary>
    private async Task<List<(WorkflowDefinition, WorkflowGraph)>> PublishedDataWorkflowsAsync(
        string tenantId, string entity, CancellationToken ct)
    {
        var definitions = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == tenantId && w.Status == "published")
            .OrderByDescending(w => w.Version).ToListAsync(ct);
        var matches = new List<(WorkflowDefinition, WorkflowGraph)>();
        foreach (WorkflowDefinition def in definitions.GroupBy(w => w.Name).Select(g => g.First()))
        {
            WorkflowGraph? graph;
            try { graph = JsonSerializer.Deserialize<WorkflowGraph>(def.GraphJson, SeedData.JsonOptions); }
            catch { continue; }
            WorkflowNode? trigger = graph?.Nodes.FirstOrDefault(n => n.Type == "webhook-trigger");
            if (graph is null || trigger is null) continue;
            if (!SourceIncludesData(TriggerSourceOf(trigger))) continue;
            string dataEntity = (DynamicWorkflowEngine.GetString(trigger, "dataEntity")
                                 ?? "orders").Trim().ToLowerInvariant();
            if (!string.Equals(dataEntity, entity, StringComparison.OrdinalIgnoreCase)) continue;
            matches.Add((def, graph));
        }
        return matches;
    }

    private async Task<bool> AlreadyRanAsync(
        string tenantId, string workflowName, string entity, int recordId, CancellationToken ct)
    {
        // triggerRecordId is never the last input key (BuildFacts adds
        // triggerOperation after it), so the trailing comma pins the exact
        // id (123 must not match 1234).
        string needle = $"\"triggerRecordId\":{recordId},";
        string entityNeedle = $"\"triggerEntity\":\"{entity}\"";
        return await db.WorkflowRuns.AsNoTracking().AnyAsync(r =>
            r.TenantId == tenantId && r.WorkflowName == workflowName &&
            r.InputJson.Contains(needle) && r.InputJson.Contains(entityNeedle), ct);
    }

    private static Dictionary<string, object?> BuildFacts(
        string entity, CreatedRecord record, string source)
    {
        var facts = new Dictionary<string, object?>(record.Facts, StringComparer.OrdinalIgnoreCase);
        // Order records carry customerName; webhook payloads/templates use
        // {name}. Alias so one template works for both sources.
        if (!facts.ContainsKey("name") &&
            facts.TryGetValue("customerName", out object? customer) && customer is not null)
            facts["name"] = customer;
        // Threshold semantics (QA P5): "đơn từ 500.000đ" means the order
        // value BEFORE auto-promotion, so originalTotal always exists
        // (falls back to total when no promotion applied).
        if (!facts.ContainsKey("originalTotal") &&
            facts.TryGetValue("total", out object? total) && total is not null)
            facts["originalTotal"] = total;
        facts["triggerSource"] = source;
        facts["triggerEntity"] = entity;
        facts["triggerRecordId"] = record.Id;
        facts["triggerOperation"] = "Create";
        return facts;
    }

    public static string EntityLabelVi(string entity) => entity switch
    {
        "orders" => "đơn hàng",
        "products" => "sản phẩm",
        "customers" => "khách hàng",
        _ => "bản ghi"
    };

    public static string SourceLabelVi(string source) => source switch
    {
        SourceImport => "nhập Excel/CSV vào Dữ liệu",
        SourceCreate => "tạo mới trong Dữ liệu",
        _ => source
    };
}
