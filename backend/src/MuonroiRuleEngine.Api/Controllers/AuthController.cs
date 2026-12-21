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
        return await SessionResultAsync(user, StatusCodes.Status201Created, ct: ct);
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        string email = NormalizeEmail(request.Email);
        AppUser? user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        bool ok = PasswordHasher.Verify(request.Password ?? "", user?.PasswordHash ?? DummyHash);
        if (user is null || !ok)
            return Unauthorized(new { error = "Email hoặc mật khẩu chưa đúng. Hãy kiểm tra lại nhé." });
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

    [HttpPost("logout")]
    public IActionResult Logout()
    {
        auth.ClearSessionCookie(HttpContext);
        return Ok(new { ok = true });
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
