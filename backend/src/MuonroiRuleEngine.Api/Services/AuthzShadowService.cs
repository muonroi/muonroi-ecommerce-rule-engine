using Muonroi.AuthZ.Authorization;
using Muonroi.RuleEngine.Abstractions;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// AuthZ migration seam (docs/RULE-ENGINE-DEPTH-PLAN.md §7): the demo
/// permission model expressed as a building-block rule
/// (<see cref="IRule{TContext}"/> over AuthorizationRuleContext) evaluated by
/// Muonroi.AuthZ's IAuthorizationPolicyEvaluator in shadow mode. The existing
/// session gate stays authoritative; this service reports whether AuthZ
/// agrees for every permission in the catalog.
///
/// Claims contract (the adapter future authoritative mode reuses):
///  - UserId   = "{tenantId}:{userId}" — tenant included because the AuthZ
///               decision cache key is userId:resource:action only
///               (upstream gap: tenant/claims not in the key).
///  - Roles    = [Admin|User] (+ "HostAdmin" when host).
///  - Claims   = permissions (string[]), isHostAdmin (bool), tenantId.
/// Resource = permission key prefix (e.g. "workflows"), Action = suffix
/// (e.g. "manage"); the rule reconstructs "workflows.manage".
/// </summary>
public sealed class StudioPermissionRule : IRule<AuthorizationRuleContext>
{
    public string Code => "STUDIO_PERMISSION";
    public int Order => 10;
    public RuleType Type => RuleType.Validation;

    public Task<RuleResult> EvaluateAsync(
        AuthorizationRuleContext ctx, FactBag facts, CancellationToken ct)
    {
        string permission = $"{ctx.Resource}.{ctx.Action}";
        bool isHost = ctx.Claims.TryGetValue("isHostAdmin", out object? hostFlag)
                      && hostFlag is true;
        string[] granted = ctx.Claims.TryGetValue("permissions", out object? raw)
            ? raw as string[] ?? []
            : [];
        bool allowed = isHost ||
                       granted.Contains(permission, StringComparer.OrdinalIgnoreCase);
        facts.Set("authz.permission", permission);
        facts.Set("authz.allowed", allowed);
        return Task.FromResult(allowed
            ? RuleResult.Passed()
            : RuleResult.Failure(
                $"Tài khoản chưa có quyền {permission} (AuthZ rule STUDIO_PERMISSION)."));
    }
}

public sealed class AuthzShadowService(IAuthorizationPolicyEvaluator evaluator)
{
    public static AuthorizationRuleContext ToContext(
        UserAuthService.SessionUser user, string permission)
    {
        int dot = permission.LastIndexOf('.');
        string resource = dot > 0 ? permission[..dot] : permission;
        string action = dot > 0 ? permission[(dot + 1)..] : "manage";
        return new AuthorizationRuleContext
        {
            UserId = $"{user.TenantId}:{user.Id}",
            TenantId = user.TenantId,
            Resource = resource,
            Action = action,
            Roles = user.IsHostAdmin
                ? [user.Role, "HostAdmin"]
                : [user.Role],
            Claims = new Dictionary<string, object?>
            {
                ["permissions"] = user.PermissionsList,
                ["isHostAdmin"] = user.IsHostAdmin,
                ["tenantId"] = user.TenantId,
                ["email"] = user.Email
            }
        };
    }

    /// <summary>Evaluate every catalog permission through AuthZ and compare
    /// with the authoritative session check.</summary>
    public async Task<object> EvaluateAllAsync(
        UserAuthService.SessionUser user, CancellationToken ct)
    {
        var rows = new List<object>();
        int mismatches = 0;
        foreach ((string key, string labelVi) in Permissions.Catalog)
        {
            AuthorizationResult authz = await evaluator.EvaluateAsync(
                ToContext(user, key), ct);
            bool session = user.Has(key);
            bool match = authz.IsAuthorized == session;
            if (!match) mismatches++;
            rows.Add(new
            {
                permission = key,
                labelVi,
                sessionAllowed = session,
                authzAllowed = authz.IsAuthorized,
                authzReason = authz.DeniedReason,
                match
            });
        }
        return new
        {
            mode = "shadow (session gate vẫn là chuẩn; AuthZ chạy song song để đối chiếu)",
            user = user.Email,
            tenantId = user.TenantId,
            role = user.Role,
            isHostAdmin = user.IsHostAdmin,
            mismatches,
            permissions = rows
        };
    }
}
