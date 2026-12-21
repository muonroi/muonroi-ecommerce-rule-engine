using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.Abstractions.Rules;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// <see cref="ICanaryRolloutService"/> over the demo DB
/// (docs/RULE-ENGINE-DEPTH-PLAN.md §1). The building-block implementation
/// (CanaryRolloutService) only ships with the Postgres
/// RuleEngineDbContext; this adapter implements the same interface over
/// RuleSetControlRecords so RulesEngineService canary routing works with the
/// signed file store. Registered in DI, so the Runtime itself asks this
/// service which version a tenant executes.
///
/// Targeting: explicit tenant id wins; otherwise a deterministic percentage
/// bucket (SHA-256 of workflow+tenant) — stable per tenant, unlike the
/// package's random PercentageRuleActivationStrategy.
/// </summary>
public sealed class DbCanaryRolloutService(AppDbContext db) : ICanaryRolloutService
{
    public static bool InPercentBucket(string workflowName, string tenantId, int percent)
    {
        if (percent <= 0) return false;
        if (percent >= 100) return true;
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes($"{workflowName}:{tenantId}"));
        int bucket = (hash[0] << 8 | hash[1]) % 100;
        return bucket < percent;
    }

    private async Task<RuleSetControlRecord?> FindCanaryAsync(
        string workflowName, string tenantId, CancellationToken ct)
    {
        var candidates = await db.RuleSetControls.AsNoTracking()
            .Where(r => r.WorkflowName == workflowName &&
                        (r.CanaryTenantId != null || r.CanaryPercent != null) &&
                        (r.Status == "approved" || r.Status == "active"))
            .OrderByDescending(r => r.Version)
            .ToListAsync(ct);
        return candidates.FirstOrDefault(r =>
            string.Equals(r.CanaryTenantId, tenantId, StringComparison.OrdinalIgnoreCase) ||
            (r.CanaryPercent is { } pct && InPercentBucket(workflowName, tenantId, pct)));
    }

    public async Task<int?> GetCanaryVersionForTenantAsync(
        string workflowName, string tenantId, CancellationToken cancellationToken = default)
    {
        RuleSetControlRecord? canary =
            await FindCanaryAsync(workflowName, tenantId, cancellationToken);
        return canary?.Version;
    }

    public async Task<bool> IsCanaryActiveForTenantAsync(
        string workflowName, string tenantId, CancellationToken cancellationToken = default) =>
        await GetCanaryVersionForTenantAsync(workflowName, tenantId, cancellationToken)
            is not null;

    public async Task<CanaryRolloutRecord> StartCanaryAsync(
        StartCanaryRequest request, CancellationToken cancellationToken = default)
    {
        RuleSetControlRecord record = await db.RuleSetControls.FirstOrDefaultAsync(
            r => r.WorkflowName == request.WorkflowName && r.Version == request.Version,
            cancellationToken)
            ?? throw new InvalidOperationException(
                $"Ruleset '{request.WorkflowName}' v{request.Version} chưa được xuất bản.");
        record.CanaryTenantId = request.TargetTenantIds.FirstOrDefault();
        record.CanaryPercent = request.TargetPercentage;
        if (record.Status == "draft") record.Status = "approved";
        record.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return ToRecord(record);
    }

    public async Task PromoteCanaryAsync(
        Guid rolloutId, string promotedBy, CancellationToken cancellationToken = default)
    {
        // Rollout id is derived from the control record id (see ToRecord);
        // promotion itself (activating the version) is done by
        // RuleDepthService through RulesEngineService.SetActiveVersionAsync.
        RuleSetControlRecord? record = await FindByRolloutIdAsync(rolloutId, cancellationToken);
        if (record is null) return;
        record.CanaryTenantId = null;
        record.CanaryPercent = null;
        record.Status = "active";
        record.DecidedBy = promotedBy;
        record.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RollbackCanaryAsync(
        Guid rolloutId, string rolledBackBy, string reason,
        CancellationToken cancellationToken = default)
    {
        RuleSetControlRecord? record = await FindByRolloutIdAsync(rolloutId, cancellationToken);
        if (record is null) return;
        record.CanaryTenantId = null;
        record.CanaryPercent = null;
        record.DecidedBy = rolledBackBy;
        record.DecisionReason = reason;
        record.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<RuleSetControlRecord?> FindByRolloutIdAsync(
        Guid rolloutId, CancellationToken ct)
    {
        var all = await db.RuleSetControls
            .Where(r => r.CanaryTenantId != null || r.CanaryPercent != null)
            .ToListAsync(ct);
        return all.FirstOrDefault(r => RolloutId(r) == rolloutId);
    }

    public static Guid RolloutId(RuleSetControlRecord record)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(
            $"canary:{record.TenantId}:{record.WorkflowName}:{record.Version}"));
        return new Guid(hash);
    }

    public static CanaryRolloutRecord ToRecord(RuleSetControlRecord record) => new()
    {
        Id = RolloutId(record),
        TenantId = record.TenantId,
        WorkflowName = record.WorkflowName,
        Version = record.Version,
        TargetTenantIds = record.CanaryTenantId is null ? [] : [record.CanaryTenantId],
        TargetPercentage = record.CanaryPercent
    };
}
