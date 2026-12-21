using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Phase 3 run history: executes a generic/automation graph for real and
/// persists a WorkflowRun + per-step WorkflowStepRun rows (ran/skipped/error,
/// duration, effect, output snapshot). Secrets are masked before storage.
/// Retention: last 200 runs per workflow (older runs + steps pruned).
/// </summary>
public sealed class WorkflowRunService(AppDbContext db, DynamicWorkflowEngine engine,
    Muonroi.Logging.Abstractions.IMLog<WorkflowRunService> log,
    StudioRealtimeNotifier? notifier = null)
{
    public const int RetentionPerWorkflow = 200;

    public async Task<(WorkflowRun Run, GenericRunResult Result)> ExecuteAndRecordAsync(
        WorkflowDefinition? definition, WorkflowGraph graph, string tenantId, string workflowName,
        string triggerType, Dictionary<string, object?> input,
        string entity, string operation, CancellationToken ct, string createdBy = "user")
    {
        var startedAt = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        using (log.BeginProperty("TenantId", tenantId))
            log.Info("Workflow run started: {WorkflowName} trigger {TriggerType} by {CreatedBy}",
                workflowName, triggerType, createdBy);
        string inputJson = MaskedJson(input);
        GenericRunResult result;
        string? error = null;
        if (notifier is not null)
            await notifier.RunStartedAsync(tenantId, workflowName, triggerType);
        // Chain progress broadcasts so steps arrive in execution order.
        Task progressTail = Task.CompletedTask;
        void OnStep(WorkflowStepTrace step)
        {
            if (notifier is null) return;
            progressTail = progressTail.ContinueWith(
                _ => notifier.RunProgressAsync(tenantId, workflowName, step),
                TaskScheduler.Default).Unwrap();
        }
        try
        {
            result = await engine.RunGraphAsync(graph, input,
                new DynamicWorkflowEngine.Context
                {
                    TenantId = tenantId, Entity = entity, Operation = operation,
                    DryRun = false, OnStep = OnStep
                }, ct);
            error = result.ErrorMessage ?? result.RejectMessage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new GenericRunResult { Failed = true, ErrorMessage = ex.Message, Record = input };
            error = ex.Message;
            log.Error(ex, "Workflow run crashed: {WorkflowName} trigger {TriggerType}",
                workflowName, triggerType);
        }
        stopwatch.Stop();
        using (log.BeginProperty("TenantId", tenantId))
        {
            foreach (WorkflowStepTrace step in result.Trace)
            {
                if (step.Status == "error")
                    log.Warn("Workflow step failed: {WorkflowName} step {StepLabel} ({NodeType}) " +
                             "status {StepStatus} in {StepDurationMs}ms: {StepError}",
                        workflowName, step.Label, step.Type, step.Status, step.DurationMs, step.Error);
                else
                    log.Debug("Workflow step: {WorkflowName} step {StepLabel} ({NodeType}) " +
                              "status {StepStatus} in {StepDurationMs}ms",
                        workflowName, step.Label, step.Type, step.Status, step.DurationMs);
            }
        }
        await progressTail;
        WorkflowRun run = await PersistAsync(definition, tenantId, workflowName, triggerType,
            result, inputJson, startedAt, stopwatch.Elapsed.TotalMilliseconds, error, ct, createdBy);
        if (notifier is not null)
            await notifier.RunCompletedAsync(tenantId, run.Id, run.WorkflowName,
                triggerType, run.Status, run.DurationMs, run.Error);
        return (run, result);
    }

    /// <summary>Record a run that was already executed elsewhere (campaign, CRUD hooks).</summary>
    public async Task<WorkflowRun> RecordCompletedAsync(
        WorkflowDefinition? definition, string tenantId, string workflowName, string triggerType,
        GenericRunResult result, IReadOnlyDictionary<string, object?> input, CancellationToken ct,
        string createdBy = "user")
    {
        double duration = result.Trace.Sum(t => t.DurationMs);
        WorkflowRun run = await PersistAsync(definition, tenantId, workflowName, triggerType, result,
            MaskedJson(input), DateTime.UtcNow.AddMilliseconds(-duration), duration,
            result.ErrorMessage ?? result.RejectMessage, ct, createdBy);
        if (notifier is not null)
            await notifier.RunCompletedAsync(tenantId, run.Id, run.WorkflowName,
                triggerType, run.Status, run.DurationMs, run.Error);
        return run;
    }

    private async Task<WorkflowRun> PersistAsync(
        WorkflowDefinition? definition, string tenantId, string workflowName, string triggerType,
        GenericRunResult result, string inputJson, DateTime startedAt, double durationMs,
        string? error, CancellationToken ct, string createdBy = "user")
    {
        string status = result.Failed || result.Rejected ? "failed"
            : result.HasErrors ? "partial" : "success";
        var run = new WorkflowRun
        {
            TenantId = tenantId,
            WorkflowId = definition?.Id,
            WorkflowName = definition?.Name ?? workflowName,
            WorkflowVersion = definition?.Version ?? 0,
            TriggerType = triggerType,
            Status = status,
            StartedAt = startedAt,
            FinishedAt = startedAt.AddMilliseconds(durationMs),
            DurationMs = Math.Round(durationMs, 2),
            InputJson = inputJson,
            OutputJson = MaskedJson(result.Record),
            Error = error,
            CreatedBy = createdBy
        };
        int index = 0;
        foreach (WorkflowStepTrace step in result.Trace)
        {
            run.Steps.Add(new WorkflowStepRun
            {
                RunId = run.Id,
                StepIndex = index++,
                NodeId = step.NodeId,
                NodeType = step.Type,
                Label = step.Label,
                Status = step.Status,
                DurationMs = step.DurationMs,
                EffectText = step.EffectText,
                OutputJson = step.Output is null ? "{}" : MaskedJson(step.Output),
                Error = step.Error
            });
        }
        db.WorkflowRuns.Add(run);
        await db.SaveChangesAsync(ct);
        using (log.BeginProperty("WorkflowRunId", run.Id.ToString()))
        using (log.BeginProperty("TenantId", tenantId))
        {
            if (status == "success")
                log.Info("Workflow run finished: {WorkflowName} trigger {TriggerType} status {RunStatus}, " +
                         "{StepCount} steps, {DurationMs}ms, run {WorkflowRunId}",
                    run.WorkflowName, triggerType, status, run.Steps.Count, run.DurationMs, run.Id);
            else
                log.Warn("Workflow run finished: {WorkflowName} trigger {TriggerType} status {RunStatus}, " +
                         "{StepCount} steps, {DurationMs}ms, run {WorkflowRunId}, error {RunError}",
                    run.WorkflowName, triggerType, status, run.Steps.Count, run.DurationMs, run.Id, error);
        }
        await PruneAsync(run, ct);
        return run;
    }

    private async Task PruneAsync(WorkflowRun latest, CancellationToken ct)
    {
        IQueryable<WorkflowRun> scope = latest.WorkflowId is { } workflowId
            ? db.WorkflowRuns.Where(r => r.WorkflowId == workflowId)
            : db.WorkflowRuns.Where(r => r.TenantId == latest.TenantId &&
                                         r.WorkflowName == latest.WorkflowName);
        List<Guid> staleIds = await scope
            .OrderByDescending(r => r.StartedAt)
            .Skip(RetentionPerWorkflow)
            .Select(r => r.Id)
            .ToListAsync(ct);
        if (staleIds.Count == 0) return;
        await db.WorkflowStepRuns.Where(s => staleIds.Contains(s.RunId)).ExecuteDeleteAsync(ct);
        await db.WorkflowRuns.Where(r => staleIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
    }

    // ── Secret masking ───────────────────────────────────────────────────────
    private static readonly string[] SecretKeyHints =
        ["secret", "password", "token", "apikey", "api_key", "authorization", "credential"];

    public static bool IsSecretKey(string key) =>
        SecretKeyHints.Any(h => key.Contains(h, StringComparison.OrdinalIgnoreCase));

    public static string MaskedJson(IReadOnlyDictionary<string, object?> facts)
    {
        var masked = facts.ToDictionary(
            kv => kv.Key,
            kv => IsSecretKey(kv.Key) ? (object?)"***" : kv.Value switch
            {
                string str when str.Length > 2000 => str[..2000] + "…",
                JsonElement je => je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText(),
                var v => v
            },
            StringComparer.OrdinalIgnoreCase);
        try { return JsonSerializer.Serialize(masked, SeedData.JsonOptions); }
        catch { return "{}"; }
    }
}
