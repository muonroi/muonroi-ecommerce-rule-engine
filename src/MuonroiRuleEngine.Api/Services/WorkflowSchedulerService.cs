using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Phase 3 schedule trigger: ticks every ~30s, fires published
/// schedule-trigger workflows whose NextRunAtUtc is due, then advances
/// NextRunAtUtc BEFORE executing so a slow run cannot double-fire.
/// Missed occurrences while the instance slept fire once, then the next
/// future occurrence is scheduled (no catch-up storm).
/// Limitation (honest): single-instance assumption — Render Free runs one
/// instance and spins down when idle, so schedules only fire while awake.
/// Disable with Schedule:Enabled=false (tests do this and call RunDueOnceAsync).
/// </summary>
public sealed class WorkflowSchedulerService(
    IServiceScopeFactory scopeFactory, IConfiguration configuration,
    Muonroi.Logging.Abstractions.IMLog<WorkflowSchedulerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Schedule:Enabled", true))
        {
            logger.Info("Workflow scheduler disabled (Schedule:Enabled=false).");
            return;
        }
        // Let startup seeding finish before the first tick.
        try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunDueOnceAsync(DateTime.UtcNow, stoppingToken); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { logger.Error(ex, "Workflow scheduler tick failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Fire every due published schedule workflow once. Returns runs created.</summary>
    public async Task<int> RunDueOnceAsync(DateTime nowUtc, CancellationToken ct)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var runService = scope.ServiceProvider.GetRequiredService<WorkflowRunService>();

        var published = await db.Workflows
            .Where(w => w.Status == "published" && w.NextRunAtUtc != null && w.NextRunAtUtc <= nowUtc)
            .OrderByDescending(w => w.Version)
            .ToListAsync(ct);
        // Latest published version per tenant+name only.
        var due = published
            .GroupBy(w => (w.TenantId, w.Name))
            .Select(g => g.First())
            .ToList();

        int fired = 0;
        foreach (WorkflowDefinition def in due)
        {
            WorkflowGraph? graph;
            try { graph = JsonSerializer.Deserialize<WorkflowGraph>(def.GraphJson, SeedData.JsonOptions); }
            catch { continue; }
            WorkflowNode? trigger = graph?.Nodes.FirstOrDefault(n => n.Type == "schedule-trigger");
            if (graph is null || trigger is null) continue;
            string? cron = DynamicWorkflowEngine.GetString(trigger, "cron");
            if (!CronSchedule.TryParse(cron, out CronSchedule? schedule, out _) || schedule is null)
                continue;
            string timeZone = DynamicWorkflowEngine.GetString(trigger, "timezone")
                              ?? CronSchedule.DefaultTimeZone;

            // Claim first: advance next-run + stamp last-run before executing.
            double lateMinutes = def.NextRunAtUtc is { } dueAt
                ? (nowUtc - dueAt).TotalMinutes : 0;
            if (lateMinutes > 5)
                logger.Warn("Schedule workflow {WorkflowName} fired late by {LateMinutes} minutes " +
                    "(instance was likely asleep); missed occurrences are not replayed",
                    def.Name, Math.Round(lateMinutes, 1));
            def.LastRunAtUtc = nowUtc;
            def.NextRunAtUtc = schedule.NextOccurrenceUtc(nowUtc, timeZone);
            def.UpdatedAt = nowUtc;
            await db.SaveChangesAsync(ct);

            var input = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["scheduledAt"] = TimeZoneInfo.ConvertTimeFromUtc(
                    DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc),
                    CronSchedule.ResolveTimeZone(timeZone)).ToString("yyyy-MM-dd HH:mm:ss"),
                ["source"] = "schedule"
            };
            await runService.ExecuteAndRecordAsync(def, graph, def.TenantId, def.Name,
                "schedule", input, "automation", "Schedule", ct);
            fired++;
            logger.Info("Schedule workflow {WorkflowName} fired; next run {NextRunAtUtc}",
                def.Name, def.NextRunAtUtc);
        }
        return fired;
    }
}
