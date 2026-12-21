using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Shared workflow save path for Studio and the Agent API: versioning,
/// stable webhook key per workflow name, schedule next-run computation on
/// publish, and createdBy audit (user | agent).
/// </summary>
public sealed class WorkflowSaveService(AppDbContext db, StudioRealtimeNotifier? notifier = null)
{
    /// <summary>Latest stored version for a workflow name (0 = does not exist yet).</summary>
    public async Task<int> CurrentVersionAsync(string tenantId, string name, CancellationToken ct) =>
        await db.Workflows
            .Where(w => w.TenantId == tenantId && w.Name == name.Trim())
            .MaxAsync(w => (int?)w.Version, ct) ?? 0;

    public async Task<WorkflowDefinition> SaveAsync(
        string tenantId, string name, string? description, string status,
        WorkflowGraph graph, string createdBy, string? agentName, CancellationToken ct,
        string? savedByName = null)
    {
        name = name.Trim();
        int version = (await db.Workflows
            .Where(w => w.TenantId == tenantId && w.Name == name)
            .MaxAsync(w => (int?)w.Version, ct) ?? 0) + 1;

        // Clients never receive stored secrets (GraphSecretRedactor masks
        // them in every DTO), so a save that still carries the mask means
        // "keep the stored secret". Restore it from the latest version of
        // this workflow; a mask with no predecessor becomes empty. A real
        // new value rotates the secret, an empty value removes it.
        string? previousJson = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == tenantId && w.Name == name)
            .OrderByDescending(w => w.Version)
            .Select(w => w.GraphJson)
            .FirstOrDefaultAsync(ct);
        WorkflowGraph? previous = null;
        if (previousJson is not null)
        {
            try
            {
                previous = JsonSerializer.Deserialize<WorkflowGraph>(
                    previousJson, SeedData.JsonOptions);
            }
            catch (JsonException) { /* unreadable history: masks clear */ }
        }
        GraphSecretRedactor.RestoreMasked(graph, previous);

        string? webhookKey = null;
        if (graph.Nodes.Any(n => n.Type == "webhook-trigger"))
        {
            // Stable across versions so a shared webhook URL keeps working.
            webhookKey = await db.Workflows.AsNoTracking()
                .Where(w => w.TenantId == tenantId && w.Name == name && w.WebhookKey != null)
                .OrderByDescending(w => w.Version)
                .Select(w => w.WebhookKey)
                .FirstOrDefaultAsync(ct) ?? GenerateWebhookKey();
        }

        DateTime? nextRunAtUtc = null;
        WorkflowNode? scheduleNode = graph.Nodes.FirstOrDefault(n => n.Type == "schedule-trigger");
        if (status == "published" && scheduleNode is not null &&
            CronSchedule.TryParse(DynamicWorkflowEngine.GetString(scheduleNode, "cron"),
                out CronSchedule? cron, out _) && cron is not null)
        {
            nextRunAtUtc = cron.NextOccurrenceUtc(DateTime.UtcNow,
                DynamicWorkflowEngine.GetString(scheduleNode, "timezone") ?? CronSchedule.DefaultTimeZone);
        }

        var def = new WorkflowDefinition
        {
            TenantId = tenantId,
            Name = name,
            Status = status,
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            GraphJson = JsonSerializer.Serialize(graph, SeedData.JsonOptions),
            Version = version,
            WebhookKey = webhookKey,
            NextRunAtUtc = nextRunAtUtc,
            UpdatedAt = DateTime.UtcNow,
            CreatedBy = createdBy,
            AgentName = agentName
        };
        db.Workflows.Add(def);
        await db.SaveChangesAsync(ct);
        if (notifier is not null)
            await notifier.WorkflowSavedAsync(def.TenantId, def.Id, def.Name,
                def.Version, def.Status, createdBy, savedByName ?? agentName);
        return def;
    }

    public static string GenerateWebhookKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
