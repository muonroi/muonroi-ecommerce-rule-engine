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
public sealed class WorkflowSaveService(AppDbContext db)
{
    public async Task<WorkflowDefinition> SaveAsync(
        string tenantId, string name, string? description, string status,
        WorkflowGraph graph, string createdBy, string? agentName, CancellationToken ct)
    {
        name = name.Trim();
        int version = (await db.Workflows
            .Where(w => w.TenantId == tenantId && w.Name == name)
            .MaxAsync(w => (int?)w.Version, ct) ?? 0) + 1;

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
        return def;
    }

    public static string GenerateWebhookKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
