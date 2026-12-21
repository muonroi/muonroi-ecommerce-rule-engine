using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>Durable tenant-scoped audit trail (AuditLogs table), shared by
/// billing/gating/studio actions so the admin audit view shows the main
/// user actions and every plan/quota block — not only admin CRUD.</summary>
public sealed class AuditService(AppDbContext db)
{
    public async Task RecordAsync(string tenantId, string actorEmail, string action,
        string details, int actorUserId = 0, string targetType = "Tenant",
        string? targetId = null, CancellationToken ct = default)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorUserId,
            ActorEmail = actorEmail ?? string.Empty,
            Action = action,
            TargetType = targetType,
            TargetId = targetId ?? tenantId,
            TenantId = string.IsNullOrWhiteSpace(tenantId) ? "default" : tenantId,
            Details = details
        });
        await db.SaveChangesAsync(ct);
    }
}
