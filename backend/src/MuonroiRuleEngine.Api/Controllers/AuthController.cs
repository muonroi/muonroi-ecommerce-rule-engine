using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Minimal email/password user auth. Passwords are PBKDF2-hashed; a session
/// is a 12h HS256 JWT returned in the body (Bearer) and set as the HttpOnly
/// `muonroi_session` cookie. Every user belongs to one tenant/shop.
/// The seeded demo account (see SeedData) is intentionally public so anyone
/// can try the Studio; real deployments should disable/change it.
/// </summary>
[ApiController]
[Route("api/auth")]
public sealed class AuthController(AppDbContext db, UserAuthService auth,
    DemoSessionService demoSessions, BillingService billing,
    AuditService audit) : ControllerBase
{
    public sealed record RegisterRequest(string? Email, string? Password,
        string? DisplayName, string? TenantId);
    public sealed record LoginRequest(string? Email, string? Password);

    // Verified against when the email does not exist, so login timing does
    // not reveal whether an account exists.
    private static readonly string DummyHash = PasswordHasher.Hash("dummy-password-for-timing");

    private static string NormalizeEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    private static bool LooksLikeEmail(string email) =>
        email.Length is >= 3 and <= 254 && email.Contains('@') &&
        email.IndexOf('@') > 0 && email[(email.IndexOf('@') + 1)..].Contains('.');

    private async Task<IActionResult> SessionResultAsync(AppUser user,
        int status = StatusCodes.Status200OK, AppUser? impersonator = null,
        CancellationToken ct = default)
    {
        UserAuthService.IssuedSession session = auth.Issue(user, impersonator);
        Shop? shop = user.IsHostAdmin ? null : await db.Shops.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == user.TenantId, ct);
        string[] orgGrants = await UserAuthService.OrgGrantsAsync(db, user, ct);
        auth.SetSessionCookie(HttpContext, session);
        return StatusCode(status, new
        {
            token = session.Token,
            tokenType = "Bearer",
            expiresAt = session.ExpiresAt,
            user = new
            {
                id = user.Id, email = user.Email,
                displayName = user.DisplayName, tenantId = user.TenantId,
                role = user.Role, isHostAdmin = user.IsHostAdmin,
                permissions = UserAuthService.FromUser(user, orgGrants).PermissionsList,
                isGuest = user.IsGuest,
                isDemoSession = shop?.IsDemoSession ?? false,
                demoExpiresAt = shop?.DemoExpiresAt,
                // Subscription plan (guest trial = Free) — the single
                // source of truth for UI plan display; the server license
                // tier is reported separately by dashboard/activation.
                plan = BillingService.PlanFor(shop?.Edition).Key,
                edition = BillingService.PlanFor(shop?.Edition).Key,
                planLabelVi = BillingService.PlanLabelVi(shop?.Edition,
                    shop?.SubscriptionStatus, shop?.IsDemoSession ?? false),
                isTrial = BillingService.IsTrial(shop?.SubscriptionStatus,
                    shop?.IsDemoSession ?? false),
                currency = shop?.Currency,
                orgUnitId = user.OrgUnitId,
                impersonatedBy = impersonator is null ? null : new
                {
                    id = impersonator.Id, email = impersonator.Email,
                    displayName = impersonator.DisplayName
                }
            }
        });
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request, CancellationToken ct)
    {
        string email = NormalizeEmail(request.Email);
        if (!LooksLikeEmail(email))
            return BadRequest(new { error = "Email chưa hợp lệ. Hãy nhập email dạng ten@congty.com." });
        if ((request.Password?.Length ?? 0) < 8)
            return BadRequest(new { error = "Mật khẩu cần ít nhất 8 ký tự." });
        string tenantId = string.IsNullOrWhiteSpace(request.TenantId) ? "default" : request.TenantId.Trim();
        Shop? shop = await db.Shops.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);
        if (shop is null)
            return BadRequest(new { error = $"Chưa có shop (tenant) '{tenantId}'." });
        if (!shop.IsActive)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Shop (tenant) này đang bị tạm ngưng nên chưa đăng ký được. " +
                        "Hãy liên hệ quản trị hệ thống."
            });
        if (shop.IsDemoSession)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Đây là phiên dùng thử tạm thời nên không đăng ký tài khoản vào được. " +
                        "Hãy tạo phiên dùng thử của riêng bạn hoặc đăng ký vào shop thật."
            });
        // QuotaGate: check + insert must be atomic (parallel-register race).
        using IDisposable quotaLock = await QuotaGate.AcquireAsync(ct);
        BillingService.QuotaCheck quota = await billing.CheckAsync(tenantId, "user", ct);
        if (!quota.Allowed)
        {
            await audit.RecordAsync(tenantId, email, "quota.blocked",
                quota.ErrorVi ?? "Vượt hạn mức người dùng.", ct: ct);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = quota.ErrorVi });
        }
        if (await db.Users.AnyAsync(u => u.Email == email, ct))
            return Conflict(new { error = "Email này đã có tài khoản. Hãy đăng nhập thay vì đăng ký." });

        var user = new AppUser
        {
            Email = email,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName)
                ? email[..email.IndexOf('@')] : request.DisplayName.Trim(),
            PasswordHash = PasswordHasher.Hash(request.Password!),
            TenantId = tenantId
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(tenantId, email, "auth.register",
            $"Đăng ký tài khoản mới cho shop {tenantId}.",
            actorUserId: user.Id, targetType: "User",
            targetId: user.Id.ToString(), ct: ct);
        return await SessionResultAsync(user, StatusCodes.Status201Created, ct: ct);
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        string email = NormalizeEmail(request.Email);
        AppUser? user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        bool ok = PasswordHasher.Verify(request.Password ?? "", user?.PasswordHash ?? DummyHash);
        if (user is null || !ok)
        {
            // Durable audit of failed logins (P7-B). Unknown email goes to
            // the host-only "system" tenant so it never leaks into a shop's
            // Nhật ký; the password is never recorded.
            await audit.RecordAsync(user?.TenantId ?? "system", email,
                "auth.login_failed",
                "Đăng nhập thất bại (email/mật khẩu chưa đúng).",
                actorUserId: user?.Id ?? 0, targetType: "User",
                targetId: user?.Id.ToString(), ct: ct);
            return Unauthorized(new { error = "Email hoặc mật khẩu chưa đúng. Hãy kiểm tra lại nhé." });
        }
        if (!user.IsActive)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Tài khoản của bạn đã bị tạm khoá. Hãy liên hệ quản trị shop để được mở lại."
            });
        if (!user.IsHostAdmin)
        {
            Shop? shop = await db.Shops.AsNoTracking()
                .FirstOrDefaultAsync(s => s.TenantId == user.TenantId, ct);
            if (shop is { IsActive: false })
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "Shop (tenant) của bạn đang bị tạm ngưng. Hãy liên hệ quản trị hệ thống."
                });
        }
        await audit.RecordAsync(user.TenantId, user.Email, "auth.login",
            "Đăng nhập thành công.", actorUserId: user.Id,
            targetType: "User", targetId: user.Id.ToString(), ct: ct);
        // Transparent upgrade: legacy PBKDF2 hash -> Muonroi BCrypt hash.
        if (PasswordHasher.IsLegacy(user.PasswordHash))
        {
            user.PasswordHash = PasswordHasher.Hash(request.Password ?? "");
            await db.SaveChangesAsync(ct);
        }
        return await SessionResultAsync(user, ct: ct);
    }

    /// <summary>One-tap guest demo: creates an ephemeral isolated workspace
    /// (own tenant + seed clone) that auto-deletes after 2h of inactivity.
    /// No email/password needed; the session token is the only credential.</summary>
    [HttpPost("guest")]
    public async Task<IActionResult> Guest(CancellationToken ct)
    {
        var (session, error) = await demoSessions.CreateGuestAsync(ct);
        if (session is null)
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error });
        return await SessionResultAsync(session.User,
            StatusCodes.Status201Created, ct: ct);
    }

    /// <summary>Real server-side logout (P4-A, blind round 5: four blind
    /// sessions landed in the same guest shop despite đăng xuất).
    /// Previously this only expired the cookie: the stateless 12h JWT
    /// stayed valid, the guest shop/user stayed alive, and any retained
    /// Bearer token (shell storage) or leftover cookie resurrected the
    /// old shop on landing. Now:
    ///  - guest/demo session: the ephemeral shop + all its data + the
    ///    guest user are deleted immediately (exactly what the island's
    ///    confirm dialog promises), so the old token resolves to a
    ///    non-existent user (401) and the next Dùng thử creates a new
    ///    shop with a different code;
    ///  - regular/host account: SessionVersion is incremented, revoking
    ///    every token issued before this logout (ResolveFreshAsync
    ///    compares the "sv" claim);
    ///  - impersonation: both the impersonated and impersonator session
    ///    versions are bumped so a retained impersonation token dies too;
    ///  - the session cookie is expired with matching attributes.
    /// Anonymous/already-dead logout still succeeds (idempotent).</summary>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        UserAuthService.SessionUser? claims = auth.ResolveForLogout(HttpContext);
        // Per-token revocation of the presented session, on top of the
        // SessionVersion revoke-all below.
        auth.RevokeToken(claims?.Jti,
            DateTimeOffset.UtcNow.AddHours(UserAuthService.LifetimeHours));
        bool guestSessionDeleted = false;
        if (claims is not null)
        {
            AppUser? user = await db.Users
                .FirstOrDefaultAsync(u => u.Id == claims.Id, ct);
            Shop? shop = user is null || user.IsHostAdmin
                ? null
                : await db.Shops.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.TenantId == user.TenantId, ct);
            if (user is not null && !claims.IsImpersonating &&
                user.IsGuest && shop is { IsDemoSession: true })
            {
                await DemoSessionService.DeleteTenantDataAsync(
                    db, user.TenantId, ct);
                guestSessionDeleted = true;
            }
            else if (user is not null)
            {
                user.SessionVersion++;
                if (claims.ImpersonatedById is { } impersonatorId)
                {
                    AppUser? impersonator = await db.Users
                        .FirstOrDefaultAsync(u => u.Id == impersonatorId, ct);
                    if (impersonator is not null) impersonator.SessionVersion++;
                }
                db.AuditLogs.Add(new AuditLog
                {
                    ActorUserId = user.Id, ActorEmail = user.Email,
                    Action = "auth.logout", TargetType = "User",
                    TargetId = user.Id.ToString(), TenantId = user.TenantId,
                    Details = "Đăng xuất; mọi phiên đăng nhập trước đó đã bị thu hồi."
                });
                await db.SaveChangesAsync(ct);
            }
        }
        auth.ClearSessionCookie(HttpContext);
        return Ok(new { ok = true, guestSessionDeleted });
    }

    /// <summary>Current user, resolved fresh from DB so role/permission
    /// changes and suspensions apply immediately to existing tokens.</summary>
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return StatusCode(fresh.Status, new { error = fresh.Error });
        UserAuthService.SessionUser user = fresh.User!;
        Shop? shop = user.IsHostAdmin ? null : await db.Shops.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == user.TenantId, ct);
        return Ok(new
        {
            user = new
            {
                id = user.Id, email = user.Email,
                displayName = user.DisplayName, tenantId = user.TenantId,
                role = user.Role, isHostAdmin = user.IsHostAdmin,
                permissions = user.PermissionsList,
                isGuest = user.IsGuest,
                isDemoSession = shop?.IsDemoSession ?? user.DemoExpiresAt is not null,
                demoExpiresAt = user.DemoExpiresAt,
                plan = BillingService.PlanFor(shop?.Edition).Key,
                edition = BillingService.PlanFor(shop?.Edition).Key,
                planLabelVi = BillingService.PlanLabelVi(shop?.Edition,
                    shop?.SubscriptionStatus, shop?.IsDemoSession ?? false),
                isTrial = BillingService.IsTrial(shop?.SubscriptionStatus,
                    shop?.IsDemoSession ?? false),
                currency = shop?.Currency,
                orgUnitId = user.OrgUnitId,
                impersonatedBy = user.IsImpersonating ? new
                {
                    id = user.ImpersonatedById, email = user.ImpersonatedByEmail
                } : null
            }
        });
    }
}
