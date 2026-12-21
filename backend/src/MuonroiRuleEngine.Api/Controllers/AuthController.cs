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
public sealed class AuthController(AppDbContext db, UserAuthService auth) : ControllerBase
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

    private IActionResult SessionResult(AppUser user, int status = StatusCodes.Status200OK)
    {
        UserAuthService.IssuedSession session = auth.Issue(user);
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
                permissions = Permissions.For(user.Role, user.IsHostAdmin)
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
        if (!await db.Shops.AnyAsync(s => s.TenantId == tenantId, ct))
            return BadRequest(new { error = $"Chưa có shop (tenant) '{tenantId}'." });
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
        return SessionResult(user, StatusCodes.Status201Created);
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        string email = NormalizeEmail(request.Email);
        AppUser? user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        bool ok = PasswordHasher.Verify(request.Password ?? "", user?.PasswordHash ?? DummyHash);
        if (user is null || !ok)
            return Unauthorized(new { error = "Email hoặc mật khẩu chưa đúng. Hãy kiểm tra lại nhé." });
        return SessionResult(user);
    }

    [HttpPost("logout")]
    public IActionResult Logout()
    {
        auth.ClearSessionCookie(HttpContext);
        return Ok(new { ok = true });
    }

    [HttpGet("me")]
    public IActionResult Me()
    {
        UserAuthService.SessionUser? user = auth.Resolve(HttpContext);
        if (user is null)
            return Unauthorized(new { error = "Bạn chưa đăng nhập." });
        return Ok(new
        {
            user = new
            {
                id = user.Id, email = user.Email,
                displayName = user.DisplayName, tenantId = user.TenantId,
                role = user.Role, isHostAdmin = user.IsHostAdmin,
                permissions = Permissions.For(user.Role, user.IsHostAdmin)
            }
        });
    }
}
