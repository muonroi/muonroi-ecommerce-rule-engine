using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using MuonroiRuleEngine.Api.Hubs;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Realtime Studio presence + notifications over SignalR (Muonroi.SignalR
/// registration + TenantHubFilter; see docs/REALTIME-FOCUS-BARCODE.md).
/// Presence is in-memory per process (single demo instance): one entry per
/// connection, scoped to the signed-in user's tenant — guest demo sessions
/// each own a tenant, so guests never see each other. Run progress and
/// workflow-saved events broadcast to the tenant group only.
/// </summary>
public sealed class StudioPresenceRegistry
{
    public sealed record PresenceEntry(
        string ConnectionId, int UserId, string DisplayName, string Email,
        string TenantId, string? WorkflowName, string Mode, DateTime ConnectedAtUtc);

    private readonly ConcurrentDictionary<string, PresenceEntry> _entries = new();

    public PresenceEntry Join(string connectionId, UserAuthService.SessionUser user)
    {
        var entry = new PresenceEntry(connectionId, user.Id, user.DisplayName,
            user.Email, user.TenantId, null, "viewing", DateTime.UtcNow);
        _entries[connectionId] = entry;
        return entry;
    }

    public PresenceEntry? Update(string connectionId, string? workflowName, string? mode)
    {
        if (!_entries.TryGetValue(connectionId, out PresenceEntry? entry)) return null;
        PresenceEntry updated = entry with
        {
            WorkflowName = string.IsNullOrWhiteSpace(workflowName) ? null : workflowName.Trim(),
            Mode = mode is "editing" or "viewing" ? mode : entry.Mode
        };
        _entries[connectionId] = updated;
        return updated;
    }

    public PresenceEntry? Leave(string connectionId) =>
        _entries.TryRemove(connectionId, out PresenceEntry? entry) ? entry : null;

    public PresenceEntry? Get(string connectionId) =>
        _entries.TryGetValue(connectionId, out PresenceEntry? entry) ? entry : null;

    /// <summary>Everyone currently connected in one tenant (deduped by user for display counts).</summary>
    public IReadOnlyList<PresenceEntry> ForTenant(string tenantId) =>
        _entries.Values
            .Where(e => string.Equals(e.TenantId, tenantId, StringComparison.Ordinal))
            .OrderBy(e => e.ConnectedAtUtc)
            .ToList();
}

/// <summary>Broadcast helpers used by save/run services; failures never break the caller.</summary>
public sealed class StudioRealtimeNotifier(
    IHubContext<StudioHub> hub, StudioPresenceRegistry presence,
    Muonroi.Logging.Abstractions.IMLog<StudioRealtimeNotifier> log)
{
    public static string TenantGroup(string tenantId) => $"tenant:{tenantId}";

    public async Task PresenceChangedAsync(string tenantId)
    {
        var users = presence.ForTenant(tenantId).Select(e => new
        {
            e.ConnectionId, e.UserId, e.DisplayName, e.Email,
            e.WorkflowName, e.Mode, ConnectedAt = e.ConnectedAtUtc
        }).ToList();
        await SafeSendAsync(tenantId, "presenceChanged", new { tenantId, users });
    }

    public Task WorkflowSavedAsync(string tenantId, int workflowId, string name,
        int version, string status, string savedBy, string? savedByName) =>
        SafeSendAsync(tenantId, "workflowSaved", new
        {
            tenantId, workflowId, name, version, status, savedBy, savedByName,
            savedAt = DateTime.UtcNow
        });

    public Task RunStartedAsync(string tenantId, string workflowName, string triggerType) =>
        SafeSendAsync(tenantId, "runStarted", new
        {
            tenantId, workflowName, triggerType, startedAt = DateTime.UtcNow
        });

    public Task RunProgressAsync(string tenantId, string workflowName, Domain.WorkflowStepTrace step) =>
        SafeSendAsync(tenantId, "runProgress", new
        {
            tenantId, workflowName, step.NodeId, step.Label, step.Type,
            step.Status, step.DurationMs, Effect = step.EffectText, step.Error
        });

    public Task RunCompletedAsync(string tenantId, Guid runId, string workflowName,
        string triggerType, string status, double durationMs, string? error) =>
        SafeSendAsync(tenantId, "runCompleted", new
        {
            tenantId, runId, workflowName, triggerType, status, durationMs, error,
            finishedAt = DateTime.UtcNow
        });

    private async Task SafeSendAsync(string tenantId, string method, object payload)
    {
        try
        {
            await hub.Clients.Group(TenantGroup(tenantId)).SendAsync(method, payload);
        }
        catch (Exception ex)
        {
            log.Warn("Realtime broadcast {Method} to tenant {TenantId} failed: {Message}",
                method, tenantId, ex.Message);
        }
    }
}

/// <summary>
/// Adapter so Muonroi.SignalR's TenantHubFilter can resolve the tenant from
/// this app's session (cookie/Bearer/access_token) instead of building-block
/// token claims. The filter then publishes TenantContext.CurrentTenantId for
/// each hub invocation, exactly as designed upstream.
/// </summary>
public sealed class SessionTenantIdResolver(UserAuthService auth)
    : Muonroi.Tenancy.Abstractions.Interfaces.ITenantIdResolver
{
    public Task<string?> ResolveTenantIdAsync(HttpContext context) =>
        Task.FromResult(auth.Resolve(context)?.TenantId);
}

/// <summary>
/// ILicenseGuard fallback for Free/OSS mode (no valid license): the real
/// guard is registered by AddLicenseProtection only with a Licensed+ tier,
/// but TenantHubFilter needs the service to exist. It must be permissive:
/// building-block packages treat a *missing* guard as Free mode and skip
/// feature gates, so a throwing fallback would break pricing/PDF in
/// Free mode (verified: RuleOrchestrator EnsureFeature("rule-engine")).
/// Tenant isolation is enforced by hub groups + session auth instead.
/// </summary>
public sealed class FreeModeLicenseGuard(Muonroi.Governance.License.LicenseState state)
    : Muonroi.Governance.License.ILicenseGuard
{
    public Muonroi.Governance.License.LicenseState Current => state;
    public Muonroi.Governance.License.LicenseTier Tier => state.TrustedTier;
    public bool IsFreeMode => true;
    public void EnsureValid(string actionType, string? actionName = null,
        string? payloadHash = null, string? correlationId = null) { }
    // Permissive for OSS/unknown feature names (Free mode must not break
    // pricing/PDF), but known commercial capabilities resolve against the
    // real license state — otherwise e.g. Muonroi.SecurityTesting.
    // Enterprise's security.runtime_audit gate would pass on a Free tier.
    public bool HasFeature(string featureName) =>
        Muonroi.Governance.Abstractions.License.LicenseCapabilityResolver
            .ResolveCapabilityForRequest(featureName) is null ||
        Muonroi.Governance.Abstractions.License.LicenseCapabilityResolver
            .HasAccess(state, featureName);
    public void EnsureFeature(string featureName) { }
    public void RecordAction(Muonroi.Governance.License.LicenseActionContext context) { }
    public string GetChainToken() => string.Empty;
    public string DecryptSecurely(string purpose, string encryptedData,
        Func<string, string, string> decryptor) => decryptor(purpose, encryptedData);
}
