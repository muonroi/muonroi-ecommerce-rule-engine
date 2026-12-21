using Microsoft.AspNetCore.SignalR;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Hubs;

/// <summary>
/// Studio realtime hub at /hubs/studio: presence (who is viewing/editing
/// which workflow, per tenant), plus server-pushed workflowSaved /
/// runStarted / runProgress / runCompleted events (see StudioRealtimeNotifier).
/// Auth is the existing user session: cookie, Bearer header, or the
/// access_token query parameter SignalR browser clients send. Anonymous
/// connections are aborted; the tenant group comes from the session, never
/// from client input, so guest demo tenants stay isolated.
/// </summary>
public sealed class StudioHub(
    UserAuthService auth, StudioPresenceRegistry presence,
    StudioRealtimeNotifier notifier) : Hub
{
    public override async Task OnConnectedAsync()
    {
        UserAuthService.SessionUser? user = ResolveUser();
        if (user is null)
        {
            Context.Abort();
            return;
        }
        presence.Join(Context.ConnectionId, user);
        await Groups.AddToGroupAsync(Context.ConnectionId,
            StudioRealtimeNotifier.TenantGroup(user.TenantId));
        await base.OnConnectedAsync();
        await notifier.PresenceChangedAsync(user.TenantId);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        StudioPresenceRegistry.PresenceEntry? entry = presence.Leave(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
        if (entry is not null)
            await notifier.PresenceChangedAsync(entry.TenantId);
    }

    /// <summary>Client announces which workflow it is viewing/editing (null = dashboard).</summary>
    public async Task SetPresence(string? workflowName, string? mode)
    {
        StudioPresenceRegistry.PresenceEntry? entry =
            presence.Update(Context.ConnectionId, workflowName, mode);
        if (entry is not null)
            await notifier.PresenceChangedAsync(entry.TenantId);
    }

    /// <summary>Current presence snapshot for the caller's tenant.</summary>
    public object GetPresence()
    {
        StudioPresenceRegistry.PresenceEntry? entry = presence.Get(Context.ConnectionId);
        if (entry is null) return new { tenantId = (string?)null, users = Array.Empty<object>() };
        return new
        {
            tenantId = entry.TenantId,
            users = presence.ForTenant(entry.TenantId).Select(e => new
            {
                e.ConnectionId, e.UserId, e.DisplayName, e.Email,
                e.WorkflowName, e.Mode, ConnectedAt = e.ConnectedAtUtc
            }).ToList()
        };
    }

    private UserAuthService.SessionUser? ResolveUser()
    {
        HttpContext? http = Context.GetHttpContext();
        if (http is null) return null;
        UserAuthService.SessionUser? user = auth.Resolve(http);
        if (user is not null) return user;
        // SignalR browser clients cannot set Authorization on WebSocket;
        // the official client sends accessTokenFactory() as ?access_token=.
        string? accessToken = http.Request.Query["access_token"];
        return auth.TryValidate(accessToken);
    }
}
