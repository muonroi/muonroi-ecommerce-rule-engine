using Microsoft.AspNetCore.Mvc;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Tenant isolation enforcement for Studio/data endpoints that historically
/// trusted a ?tenantId= / body tenantId parameter:
///  - Signed-in tenant user (incl. guest + impersonated): scope is ALWAYS
///    their own tenant; a foreign tenantId in the request is ignored, so
///    guest A can never read/write guest B's workspace by guessing ids.
///  - Host admin: may target any tenant explicitly (default "default").
///  - Anonymous: only the public seeded tenants (default / fashion-shop)
///    are readable; any other tenant (guest workspaces, real shops)
///    requires login. A valid ApiKey header acts as a trusted caller.
/// </summary>
public sealed class TenantScope(UserAuthService auth, IConfiguration configuration)
{
    public static readonly string[] PublicTenants = ["default", "fashion-shop"];

    public sealed record Result(string? TenantId, UserAuthService.SessionUser? User,
        IActionResult? Error)
    {
        public bool Ok => Error is null;
    }

    private bool ApiKeyOk(HttpContext context)
    {
        string? apiKey = configuration["ApiKey"];
        return !string.IsNullOrWhiteSpace(apiKey) &&
               string.Equals(context.Request.Headers["X-Api-Key"], apiKey,
                   StringComparison.Ordinal);
    }

    public async Task<Result> ResolveAsync(
        AppDbContext db, HttpContext context, string? requestedTenantId,
        CancellationToken ct = default)
    {
        string requested = string.IsNullOrWhiteSpace(requestedTenantId)
            ? "default" : requestedTenantId.Trim();
        UserAuthService.FreshSession fresh =
            await auth.ResolveFreshAsync(db, context, ct);
        if (fresh.Ok)
        {
            UserAuthService.SessionUser user = fresh.User!;
            return new Result(
                user.IsHostAdmin ? requested : user.TenantId, user, null);
        }
        // A presented-but-invalid/expired session for a non-public tenant
        // must not silently fall back to public access.
        if (ApiKeyOk(context)) return new Result(requested, null, null);
        if (PublicTenants.Contains(requested, StringComparer.OrdinalIgnoreCase))
            return new Result(requested, null, null);
        return new Result(null, null, new ObjectResult(new
        {
            error = "Dữ liệu này thuộc phiên dùng thử/shop riêng. " +
                    "Hãy đăng nhập (hoặc bấm “Dùng thử ngay” để tạo phiên của riêng bạn) rồi thử lại."
        })
        { StatusCode = StatusCodes.Status401Unauthorized });
    }

    /// <summary>Check an already-loaded row's tenant against the caller's
    /// scope (by-id endpoints). Returns an error result or null when allowed.
    /// Anonymous callers may only touch public-seed rows.</summary>
    public async Task<IActionResult?> CheckRowAsync(
        AppDbContext db, HttpContext context, string rowTenantId,
        CancellationToken ct = default)
    {
        Result scope = await ResolveAsync(db, context, rowTenantId, ct);
        if (!scope.Ok) return scope.Error;
        if (scope.User is { IsHostAdmin: false } &&
            !string.Equals(scope.TenantId, rowTenantId, StringComparison.Ordinal))
            return new ObjectResult(new
            {
                error = "Dữ liệu này thuộc shop/phiên dùng thử khác nên bạn không truy cập được."
            })
            { StatusCode = StatusCodes.Status403Forbidden };
        return null;
    }
}
