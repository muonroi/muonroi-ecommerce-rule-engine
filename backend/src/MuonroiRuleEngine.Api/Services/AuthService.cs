using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Password hashing via the Muonroi building-block hasher
/// (Muonroi.Auth BCryptPasswordHasher, BCrypt work factor from the package).
/// New hashes are BCrypt ($2a$/$2b$…). Legacy PBKDF2 hashes from before the
/// adoption (pbkdf2-sha256$iterations$salt$hash) still verify, and login
/// transparently re-hashes them to BCrypt — existing demo/host accounts keep
/// working. See docs/BUILDING-BLOCK-ADOPTION.md.
/// </summary>
public static class PasswordHasher
{
    private static readonly Muonroi.Auth.Helpers.BCryptPasswordHasher BCryptHasher = new();

    public static string Hash(string password) =>
        BCryptHasher.HashPassword(password, out _);

    /// <summary>True when the stored hash uses the legacy PBKDF2 format and
    /// should be upgraded after a successful login.</summary>
    public static bool IsLegacy(string? stored) =>
        stored is not null && stored.StartsWith("pbkdf2-sha256$", StringComparison.Ordinal);

    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return false;
        if (IsLegacy(stored)) return VerifyLegacyPbkdf2(password, stored);
        try { return BCryptHasher.VerifyPassword(password, stored); }
        catch { return false; } // malformed stored hash
    }

    private static bool VerifyLegacyPbkdf2(string password, string stored)
    {
        string[] parts = stored.Split('$');
        if (parts.Length != 4 ||
            !int.TryParse(parts[1], out int iterations) || iterations <= 0)
            return false;
        try
        {
            byte[] salt = Convert.FromBase64String(parts[2]);
            byte[] expected = Convert.FromBase64String(parts[3]);
            byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
                password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
    }
}

/// <summary>
/// Minimal user session auth: HS256 JWT (12h) sent as Authorization: Bearer
/// and/or the HttpOnly `muonroi_session` cookie. Scope claim
/// "user-session" keeps session tokens distinct from UI activation tokens
/// even when both share the fallback signing key. Signing key:
/// Auth:SigningKey, else UiActivation:SigningKey, else ephemeral per-process
/// (sessions then invalidate on restart — set Auth__SigningKey in prod).
/// </summary>
public sealed class UserAuthService
{
    public const string CookieName = "muonroi_session";
    public const string SessionScope = "user-session";
    public const int LifetimeHours = 12;

    private readonly byte[] _signingKey;
    private readonly TimeProvider _time;
    private readonly Muonroi.Auth.Jwt.ITokenRevocationStore? _revocation;

    public UserAuthService(IConfiguration configuration,
        Muonroi.Logging.Abstractions.IMLog<UserAuthService> log,
        TimeProvider? timeProvider = null,
        Muonroi.Auth.Jwt.ITokenRevocationStore? revocation = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _revocation = revocation;
        string? configured = configuration["Auth:SigningKey"]
            ?? configuration["UiActivation:SigningKey"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            _signingKey = RandomNumberGenerator.GetBytes(32);
            log.Warn("Auth:SigningKey is not configured; using an ephemeral " +
                     "per-process signing key. User sessions will invalidate on " +
                     "restart. Set env Auth__SigningKey (32+ random characters).");
        }
        else
        {
            _signingKey = Encoding.UTF8.GetBytes(configured);
            if (_signingKey.Length < 32)
                log.Warn("Auth signing key is shorter than 32 bytes; use a longer secret.");
        }
    }

    public sealed record SessionUser(int Id, string Email, string DisplayName, string TenantId,
        string Role = Permissions.RoleUser, bool IsHostAdmin = false,
        string[]? ExplicitPermissions = null,
        bool IsGuest = false, DateTime? DemoExpiresAt = null,
        int? ImpersonatedById = null, string? ImpersonatedByEmail = null,
        string[]? OrgPermissions = null, int? OrgUnitId = null,
        int SessionVersion = 0, string? Jti = null)
    {
        public string[] PermissionsList =>
            Permissions.For(Role, IsHostAdmin, ExplicitPermissions, OrgPermissions);
        public bool Has(string permission) => PermissionsList.Contains(permission);
        public bool IsImpersonating => ImpersonatedById is not null;
    }

    /// <summary>SessionUser built from the current DB row (fresh role /
    /// explicit permissions), not from possibly stale token claims.</summary>
    public static SessionUser FromUser(AppUser user,
        string[]? orgPermissions = null, DateTime? demoExpiresAt = null,
        int? impersonatedById = null, string? impersonatedByEmail = null) => new(
        user.Id, user.Email, user.DisplayName, user.TenantId, user.Role,
        user.IsHostAdmin, Permissions.ParseExplicit(user.PermissionsJson),
        user.IsGuest, demoExpiresAt, impersonatedById, impersonatedByEmail,
        orgPermissions, user.OrgUnitId, user.SessionVersion);

    /// <summary>Org-unit permission grants for a user: own unit + ancestors
    /// (inheritance down the tree). Cycle-safe, tenant-scoped.</summary>
    public static async Task<string[]> OrgGrantsAsync(
        AppDbContext db, AppUser user, CancellationToken ct = default)
    {
        if (user.OrgUnitId is not { } startId || user.IsHostAdmin) return [];
        var units = await db.OrgUnits.AsNoTracking()
            .Where(o => o.TenantId == user.TenantId).ToListAsync(ct);
        var byId = units.ToDictionary(o => o.Id);
        var grants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<int>();
        int? current = startId;
        while (current is { } id && seen.Add(id) && byId.TryGetValue(id, out OrgUnit? unit))
        {
            foreach (string perm in Permissions.ParseExplicit(unit.PermissionsJson) ?? [])
                grants.Add(perm);
            current = unit.ParentId;
        }
        return [.. grants];
    }

    /// <summary>Result of a fresh (DB-backed) session check: either the
    /// current user, or an HTTP status + Vietnamese error to return as-is.</summary>
    public sealed record FreshSession(SessionUser? User, int Status, string? Error)
    {
        public bool Ok => User is not null;
    }

    /// <summary>
    /// "Ăn ngay" permission check: validate the token, then reload the user
    /// (and tenant) from DB so role/permission changes and suspensions apply
    /// immediately to already-issued tokens. Suspended user/tenant -> 403
    /// with a clear message; host admin is never blocked by a tenant.
    /// </summary>
    public async Task<FreshSession> ResolveFreshAsync(
        AppDbContext db, HttpContext context, CancellationToken ct = default)
    {
        SessionUser? claims = Resolve(context);
        if (claims is null)
            return new FreshSession(null, StatusCodes.Status401Unauthorized,
                "Bạn cần đăng nhập để thực hiện thao tác này.");
        AppUser? user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == claims.Id, ct);
        if (user is null)
            return new FreshSession(null, StatusCodes.Status401Unauthorized,
                "Tài khoản không còn tồn tại. Hãy đăng nhập lại.");
        if (!user.IsActive)
            return new FreshSession(null, StatusCodes.Status403Forbidden,
                "Tài khoản của bạn đã bị tạm khoá. Hãy liên hệ quản trị shop để được mở lại.");
        // Logout revocation (P4-A): a token issued before the last logout
        // carries an older "sv" claim and is dead even if the browser (or
        // the Angular shell) retained the Bearer token / session cookie.
        // This is what stops the landing page resurrecting the previous
        // guest shop after đăng xuất.
        if (claims.SessionVersion != user.SessionVersion)
            return new FreshSession(null, StatusCodes.Status401Unauthorized,
                "Phiên đăng nhập đã đăng xuất hoặc đã bị thu hồi. " +
                "Hãy đăng nhập lại, hoặc bấm “Dùng thử ngay” để tạo phiên mới.");
        Shop? shop = null;
        if (!user.IsHostAdmin)
        {
            shop = await db.Shops.FirstOrDefaultAsync(s => s.TenantId == user.TenantId, ct);
            if (shop is { IsActive: false })
                return new FreshSession(null, StatusCodes.Status403Forbidden,
                    "Shop (tenant) của bạn đang bị tạm ngưng. Hãy liên hệ quản trị hệ thống.");
            // Ephemeral demo workspace: expired guest sessions are dead even
            // if the cleanup job has not swept the rows yet. Activity slides
            // the TTL (throttled to one write per 5 minutes).
            if (shop is { IsDemoSession: true })
            {
                DateTime now = DateTime.UtcNow;
                if (shop.DemoExpiresAt is { } expires && expires <= now)
                    return new FreshSession(null, StatusCodes.Status401Unauthorized,
                        "Phiên dùng thử đã hết hạn và dữ liệu tạm đã được xoá. " +
                        "Hãy bấm “Dùng thử ngay” để tạo phiên mới.");
                if (shop.DemoLastSeenAt is null ||
                    shop.DemoLastSeenAt < now.AddMinutes(-5))
                {
                    shop.DemoLastSeenAt = now;
                    shop.DemoExpiresAt = now.Add(DemoSessionService.Ttl);
                    await db.SaveChangesAsync(ct);
                }
            }
        }
        // Impersonation: the impersonator must still be an active host admin;
        // otherwise the impersonated session dies immediately.
        if (claims.ImpersonatedById is { } impersonatorId)
        {
            AppUser? impersonator = await db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == impersonatorId, ct);
            if (impersonator is null || !impersonator.IsHostAdmin || !impersonator.IsActive)
                return new FreshSession(null, StatusCodes.Status401Unauthorized,
                    "Phiên đăng nhập thay mặt đã kết thúc. Hãy đăng nhập lại.");
            if (user.IsHostAdmin)
                return new FreshSession(null, StatusCodes.Status403Forbidden,
                    "Không thể đăng nhập thay mặt quản trị hệ thống khác.");
        }
        string[] orgGrants = await OrgGrantsAsync(db, user, ct);
        return new FreshSession(
            FromUser(user, orgGrants, shop?.DemoExpiresAt,
                claims.ImpersonatedById, claims.ImpersonatedByEmail),
            StatusCodes.Status200OK, null);
    }
    public sealed record IssuedSession(
        string Token, DateTimeOffset ExpiresAt, string Jti = "");

    public IssuedSession Issue(AppUser user,
        AppUser? impersonator = null)
    {
        DateTimeOffset now = _time.GetUtcNow();
        DateTimeOffset expiresAt = now.AddHours(LifetimeHours);
        // Per-token id so a single session can be revoked (logout,
        // security probe) without bumping SessionVersion for everyone.
        string jti = Guid.NewGuid().ToString("N");
        string header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
            new { alg = "HS256", typ = "JWT" }));
        string payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = user.Id.ToString(),
            email = user.Email,
            name = user.DisplayName,
            tenant = user.TenantId,
            role = user.Role,
            hostAdmin = user.IsHostAdmin,
            permissions = FromUser(user).PermissionsList,
            guest = user.IsGuest,
            jti,
            sv = user.SessionVersion,
            impBy = impersonator?.Id,
            impEmail = impersonator?.Email,
            iss = UiActivationTokenService.Issuer,
            scope = SessionScope,
            iat = now.ToUnixTimeSeconds(),
            exp = expiresAt.ToUnixTimeSeconds()
        }));
        string signingInput = $"{header}.{payload}";
        return new IssuedSession(
            $"{signingInput}.{Base64UrlEncode(Sign(signingInput))}", expiresAt, jti);
    }

    /// <summary>Resolve the signed-in user from Bearer header or session cookie.</summary>
    public SessionUser? Resolve(HttpContext context)
    {
        string? token = null;
        string auth = context.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            token = auth["Bearer ".Length..].Trim();
        token ??= context.Request.Cookies[CookieName];
        return TryValidate(token);
    }

    /// <summary>Resolve the caller for LOGOUT only: signature/scope are
    /// still verified, but an expired token still identifies whose guest
    /// shop / session version to revoke — otherwise an expired-but-retained
    /// cookie could never be cleaned up server-side.</summary>
    public SessionUser? ResolveForLogout(HttpContext context)
    {
        string? token = null;
        string auth = context.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            token = auth["Bearer ".Length..].Trim();
        // Bearer first, then cookie: try both so a stale Bearer in shell
        // storage cannot mask the cookie's guest session (and vice versa
        // the caller revokes the Bearer identity it presented).
        return TryValidate(token, ignoreExpiry: true) ??
               TryValidate(context.Request.Cookies[CookieName], ignoreExpiry: true);
    }

    public SessionUser? TryValidate(string? token) =>
        TryValidate(token, ignoreExpiry: false);

    /// <summary>MSEC101 (wave15): true when the request PRESENTED a demo
    /// session Bearer token (our issuer + user-session scope) that no
    /// longer validates — revoked jti, expired, or bad signature. API-key
    /// surfaces (Agent API) must fail closed on a dead presented session
    /// instead of silently falling back to the key: a revoked persona
    /// replaying its token next to a valid AgentApiKey is still a
    /// post-revoke replay. No Bearer, or a Bearer that is not a demo
    /// session token at all, returns false (the key alone governs, as
    /// before — real agent clients send only X-Api-Key).</summary>
    public bool PresentedSessionIsDead(HttpContext context)
    {
        string auth = context.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;
        string token = auth["Bearer ".Length..].Trim();
        string[] parts = token.Split('.');
        if (parts.Length != 3) return false;
        try
        {
            using JsonDocument payload =
                JsonDocument.Parse(Base64UrlDecode(parts[1]));
            JsonElement root = payload.RootElement;
            // Crafted JWTs (QA wave15 C1): a non-object payload, or a
            // payload claiming our session scope / issuer with
            // non-string claim values ({"iss":123,...}), must fail
            // closed (401), never throw InvalidOperationException out
            // of GetString/TryGetProperty into a 500. A well-formed
            // foreign JWT (different iss+scope strings) is not a demo
            // session and the key alone still governs.
            if (root.ValueKind != JsonValueKind.Object) return true;
            bool scopeIsSession =
                root.TryGetProperty("scope", out JsonElement scope) &&
                scope.ValueKind == JsonValueKind.String &&
                scope.GetString() == SessionScope;
            bool issuerIsOurs =
                root.TryGetProperty("iss", out JsonElement iss) &&
                iss.ValueKind == JsonValueKind.String &&
                iss.GetString() == UiActivationTokenService.Issuer;
            bool claimsSession = scopeIsSession || issuerIsOurs;
            return claimsSession && TryValidate(token) is null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException
                                        or InvalidOperationException)
        {
            // Unparseable presented JWT next to a key: fail closed.
            return true;
        }
    }

    private SessionUser? TryValidate(string? token, bool ignoreExpiry)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        string[] parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using JsonDocument header = JsonDocument.Parse(Base64UrlDecode(parts[0]));
            if (header.RootElement.ValueKind != JsonValueKind.Object ||
                !header.RootElement.TryGetProperty("alg", out JsonElement alg) ||
                alg.ValueKind != JsonValueKind.String ||
                alg.GetString() != "HS256")
                return null;
            byte[] provided = Base64UrlDecode(parts[2]);
            byte[] expected = Sign($"{parts[0]}.{parts[1]}");
            if (provided.Length != expected.Length ||
                !CryptographicOperations.FixedTimeEquals(provided, expected))
                return null;
            using JsonDocument payload = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            JsonElement root = payload.RootElement;
            int id = 0;
            bool ok = root.ValueKind == JsonValueKind.Object &&
                      root.TryGetProperty("iss", out JsonElement iss) &&
                      iss.ValueKind == JsonValueKind.String &&
                      iss.GetString() == UiActivationTokenService.Issuer &&
                      root.TryGetProperty("scope", out JsonElement scope) &&
                      scope.ValueKind == JsonValueKind.String &&
                      scope.GetString() == SessionScope &&
                      root.TryGetProperty("exp", out JsonElement exp) &&
                      exp.ValueKind == JsonValueKind.Number &&
                      exp.TryGetInt64(out long expUnix) &&
                      (ignoreExpiry ||
                       expUnix > _time.GetUtcNow().ToUnixTimeSeconds()) &&
                      root.TryGetProperty("sub", out JsonElement sub) &&
                      sub.ValueKind == JsonValueKind.String &&
                      int.TryParse(sub.GetString(), out id);
            if (!ok) return null;
            string? jti = root.TryGetProperty("jti", out JsonElement jtiEl) &&
                          jtiEl.ValueKind == JsonValueKind.String
                ? jtiEl.GetString() : null;
            // Per-token revocation (MSEC303 post-revoke replay): a token
            // whose jti was revoked (logout / explicit revoke) is dead
            // even before exp and even if SessionVersion still matches.
            // Logout identification (ignoreExpiry) skips this so an
            // already-revoked token can still be cleaned up idempotently.
            if (!ignoreExpiry && jti is not null &&
                _revocation?.IsRevoked(jti) == true)
                return null;
            return new SessionUser(id,
                root.GetProperty("email").GetString() ?? "",
                root.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "",
                root.TryGetProperty("tenant", out JsonElement tenant) ? tenant.GetString() ?? "default" : "default",
                root.TryGetProperty("role", out JsonElement role) ? role.GetString() ?? Permissions.RoleUser : Permissions.RoleUser,
                root.TryGetProperty("hostAdmin", out JsonElement host) && host.ValueKind == JsonValueKind.True,
                null,
                root.TryGetProperty("guest", out JsonElement guest) && guest.ValueKind == JsonValueKind.True,
                null,
                root.TryGetProperty("impBy", out JsonElement impBy) &&
                    impBy.ValueKind == JsonValueKind.Number && impBy.TryGetInt32(out int impId)
                    ? impId : null,
                root.TryGetProperty("impEmail", out JsonElement impEmail) &&
                    impEmail.ValueKind == JsonValueKind.String ? impEmail.GetString() : null,
                null, null,
                root.TryGetProperty("sv", out JsonElement sv) &&
                    sv.ValueKind == JsonValueKind.Number && sv.TryGetInt32(out int svValue)
                    ? svValue : 0,
                jti);
        }
        catch (Exception ex) when (ex is FormatException or JsonException
                                        or KeyNotFoundException
                                        or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Revoke one session token by jti (no-op without a store
    /// or jti; SessionVersion bump remains the revoke-all mechanism).</summary>
    public void RevokeToken(string? jti, DateTimeOffset expiresAt)
    {
        if (!string.IsNullOrWhiteSpace(jti))
            _revocation?.Revoke(jti, expiresAt.UtcDateTime);
    }

    public void SetSessionCookie(HttpContext context, IssuedSession session) =>
        context.Response.Cookies.Append(CookieName, session.Token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            Path = "/",
            Expires = session.ExpiresAt
        });

    /// <summary>Expire the session cookie with exactly the attributes it
    /// was set with (Path=/, HttpOnly, SameSite=Lax, Secure on https) so
    /// the browser actually drops it — a mismatched Path/Secure delete is
    /// how a leftover cookie resurrects the old guest shop on landing.</summary>
    public void ClearSessionCookie(HttpContext context)
    {
        context.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps, Path = "/",
            Expires = DateTimeOffset.UnixEpoch
        });
        context.Response.Headers.CacheControl = "no-store";
    }

    private byte[] Sign(string signingInput)
    {
        using var hmac = new HMACSHA256(_signingKey);
        return hmac.ComputeHash(Encoding.ASCII.GetBytes(signingInput));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        string base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
        return Convert.FromBase64String(base64);
    }
}

/// <summary>Strong one-time temporary password for admin-created/reset
/// accounts. Returned once in the admin API response; only its PBKDF2 hash
/// is stored and it is never written to audit/log.</summary>
public static class TemporaryPassword
{
    private const string Alphabet =
        "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";

    public static string Generate(int length = 16)
    {
        // Guarantee character-class mix, then shuffle with a CSPRNG.
        char[] chars = new char[length];
        chars[0] = "ABCDEFGHJKLMNPQRSTUVWXYZ"[RandomNumberGenerator.GetInt32(24)];
        chars[1] = "abcdefghijkmnpqrstuvwxyz"[RandomNumberGenerator.GetInt32(24)];
        chars[2] = "23456789"[RandomNumberGenerator.GetInt32(8)];
        chars[3] = "!@#$%"[RandomNumberGenerator.GetInt32(5)];
        for (int i = 4; i < length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        for (int i = length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }
}
