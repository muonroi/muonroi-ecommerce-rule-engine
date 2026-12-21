using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>PBKDF2-HMAC-SHA256 password hashing (210k iterations, per-user salt).
/// Stored format: pbkdf2-sha256$iterations$base64(salt)$base64(hash).</summary>
public static class PasswordHasher
{
    private const int Iterations = 210_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public static string Hash(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return false;
        string[] parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" ||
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

    public UserAuthService(IConfiguration configuration,
        Muonroi.Logging.Abstractions.IMLog<UserAuthService> log,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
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
        string Role = Permissions.RoleUser, bool IsHostAdmin = false)
    {
        public string[] PermissionsList => Permissions.For(Role, IsHostAdmin);
        public bool Has(string permission) => PermissionsList.Contains(permission);
    }
    public sealed record IssuedSession(string Token, DateTimeOffset ExpiresAt);

    public IssuedSession Issue(AppUser user)
    {
        DateTimeOffset now = _time.GetUtcNow();
        DateTimeOffset expiresAt = now.AddHours(LifetimeHours);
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
            permissions = Permissions.For(user.Role, user.IsHostAdmin),
            iss = UiActivationTokenService.Issuer,
            scope = SessionScope,
            iat = now.ToUnixTimeSeconds(),
            exp = expiresAt.ToUnixTimeSeconds()
        }));
        string signingInput = $"{header}.{payload}";
        return new IssuedSession($"{signingInput}.{Base64UrlEncode(Sign(signingInput))}", expiresAt);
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

    public SessionUser? TryValidate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        string[] parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using JsonDocument header = JsonDocument.Parse(Base64UrlDecode(parts[0]));
            if (!header.RootElement.TryGetProperty("alg", out JsonElement alg) ||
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
            bool ok = root.TryGetProperty("iss", out JsonElement iss) &&
                      iss.GetString() == UiActivationTokenService.Issuer &&
                      root.TryGetProperty("scope", out JsonElement scope) &&
                      scope.GetString() == SessionScope &&
                      root.TryGetProperty("exp", out JsonElement exp) &&
                      exp.TryGetInt64(out long expUnix) &&
                      expUnix > _time.GetUtcNow().ToUnixTimeSeconds() &&
                      root.TryGetProperty("sub", out JsonElement sub) &&
                      int.TryParse(sub.GetString(), out id);
            if (!ok) return null;
            return new SessionUser(id,
                root.GetProperty("email").GetString() ?? "",
                root.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "",
                root.TryGetProperty("tenant", out JsonElement tenant) ? tenant.GetString() ?? "default" : "default",
                root.TryGetProperty("role", out JsonElement role) ? role.GetString() ?? Permissions.RoleUser : Permissions.RoleUser,
                root.TryGetProperty("hostAdmin", out JsonElement host) && host.ValueKind == JsonValueKind.True);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException)
        {
            return null;
        }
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

    public void ClearSessionCookie(HttpContext context) =>
        context.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps, Path = "/"
        });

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
