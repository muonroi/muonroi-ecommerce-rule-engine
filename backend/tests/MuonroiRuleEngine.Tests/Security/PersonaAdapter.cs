#pragma warning disable MBB001, MBB002 // tests: direct DateTime/JsonSerializer use
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Tests.Security;

/// <summary>
/// Persona adapter between Muonroi.SecurityTesting.Enterprise and this
/// demo's hand-written auth. The Enterprise PersonaTokenMinter mints
/// building-block JWTs (sub=user-a, tenant_id claim, permission claims,
/// RSA/fallback signing) that the demo session validator would always
/// reject, so without an adapter every Enterprise probe would degenerate
/// to "401 for everyone" and prove nothing.
///
/// The adapter is a DelegatingHandler in the security test host: it reads
/// the persona JWT claims (unverified — it only routes the probe) and
/// re-issues the equivalent REAL demo credential:
///   TenantA/UserA + required permission  -> tenant-A Admin session
///   TenantA/UserA, permission stripped   -> tenant-A user, zero permissions
///   TenantB/UserB                        -> tenant-B Admin session (attacker)
///   TenantA/UserB                        -> tenant-A plain User (non-owner)
///   expired persona                      -> demo-format JWT, past exp,
///                                           correctly signed (tests expiry)
///   alg=none persona                     -> passed through untouched
///   anonymous                            -> no credential
/// Agent API endpoints: the single trusted AgentApiKey is attached only
/// for the AuthorizedOwner persona with a LIVE session. The key is not
/// tenant-scoped by design (trusted operator credential), so attacker
/// personas must not receive it — and neither must the RevokedToken /
/// expired owner (MSEC101 wave15: attaching the key there let a revoked
/// persona read agent manifest/list with 200; the app now also rejects
/// a dead presented session next to a valid key). Agent-key scope is
/// covered by manual scenario tests.
/// RevokedToken persona: PersonaTokenMinter registers the persona
/// token's jti in the demo's ITokenRevocationStore (Muonroi.Auth
/// TokenRevocationStore, registered in Program.cs); the adapter sees
/// that registration, issues the equivalent demo session and revokes
/// ITS jti too, so the probe genuinely replays a revoked demo token
/// (MSEC303). Suspend user/tenant remains the coarser kill-switch.
/// </summary>
public sealed class PersonaAdapter : ISecurityDataSeeder
{
    public const string TenantA = "sec-tenant-a";
    public const string TenantB = "sec-tenant-b";
    public const string UserA = "user-a";
    public const string UserB = "user-b";

    public const string AdminAEmail = "sec-admin-a@security.test";
    public const string AdminBEmail = "sec-admin-b@security.test";
    public const string PlainAEmail = "sec-plain-a@security.test";
    public const string NoPermAEmail = "sec-noperm-a@security.test";
    public const string GuestEmail = "sec-guest@security.test";
    public const string GuestTenant = "sec-guest-tenant";
    public const string Password = "Security@12345";

    /// <summary>Seed 2 tenants + guest workspace + persona users + one
    /// workflow owned by tenant A (BOLA target). Idempotent.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> SeedAsync(
        AppDbContext db, CancellationToken ct = default)
    {
        foreach ((string tenant, string name, bool demo) in new[]
                 {
                     (TenantA, "Security Tenant A", false),
                     (TenantB, "Security Tenant B", false),
                     (GuestTenant, "Security Guest", true)
                 })
        {
            if (!await db.Shops.AnyAsync(s => s.TenantId == tenant, ct))
                db.Shops.Add(new Shop
                {
                    TenantId = tenant, ShopName = name, Edition = "Enterprise",
                    IsDemoSession = demo,
                    DemoExpiresAt = demo ? DateTime.UtcNow.AddHours(2) : null
                });
        }

        async Task<AppUser> EnsureUser(string email, string tenant, string role,
            string? permissionsJson = null, bool isGuest = false)
        {
            AppUser? user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
            if (user is not null) return user;
            user = new AppUser
            {
                Email = email, DisplayName = email, TenantId = tenant, Role = role,
                PasswordHash = PasswordHasher.Hash(Password),
                PermissionsJson = permissionsJson, IsGuest = isGuest
            };
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
            return user;
        }

        await db.SaveChangesAsync(ct);
        AppUser adminA = await EnsureUser(AdminAEmail, TenantA, Permissions.RoleAdmin);
        await EnsureUser(AdminBEmail, TenantB, Permissions.RoleAdmin);
        await EnsureUser(PlainAEmail, TenantA, Permissions.RoleUser);
        await EnsureUser(NoPermAEmail, TenantA, Permissions.RoleUser, permissionsJson: "[]");
        await EnsureUser(GuestEmail, GuestTenant, Permissions.RoleAdmin, isGuest: true);

        WorkflowDefinition? workflow = await db.Workflows.FirstOrDefaultAsync(
            w => w.TenantId == TenantA && w.Name == "sec-bola-target", ct);
        if (workflow is null)
        {
            workflow = new WorkflowDefinition
            {
                TenantId = TenantA, Name = "sec-bola-target", Status = "draft",
                GraphJson = "{\"workflow\":\"sec-bola-target\",\"nodes\":[],\"edges\":[]}",
                Version = 1, CreatedBy = "user"
            };
            db.Workflows.Add(workflow);
            await db.SaveChangesAsync(ct);
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["WorkflowDefinition"] = workflow.Id.ToString(),
            ["/api/studio/workflows/{id:int}"] = workflow.Id.ToString(),
            ["api/studio/workflows/{id:int}"] = workflow.Id.ToString(),
            ["AppUser"] = adminA.Id.ToString(),
            ["/api/admin/users/{id:int}"] = adminA.Id.ToString(),
        };
    }

    public async Task<IReadOnlyDictionary<string, string>> SeedAsync(
        IServiceProvider serviceProvider, string tenantId, string userId,
        CancellationToken cancellationToken = default)
    {
        AppDbContext db = serviceProvider.GetRequiredService<AppDbContext>();
        return await SeedAsync(db, cancellationToken);
    }
}

/// <summary>Translates Enterprise persona JWTs into demo credentials.</summary>
public sealed class PersonaAdapterHandler(IServiceProvider services) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? bearer = request.Headers.Authorization?.Parameter;
        if (!string.IsNullOrWhiteSpace(bearer) &&
            TryReadPersonaClaims(bearer, out PersonaClaims persona))
        {
            await TranslateAsync(request, persona, cancellationToken);
        }
        return await base.SendAsync(request, cancellationToken);
    }

    private sealed record PersonaClaims(
        string? Subject, string? Tenant, long Exp, bool AlgNone,
        bool HasDemoPermission, string? Jti = null);

    private static bool TryReadPersonaClaims(string jwt, out PersonaClaims claims)
    {
        claims = new PersonaClaims(null, null, 0, false, false);
        string[] parts = jwt.Split('.');
        if (parts.Length != 3) return false;
        try
        {
            using JsonDocument header = JsonDocument.Parse(Base64UrlDecode(parts[0]));
            using JsonDocument payload = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            JsonElement root = payload.RootElement;
            string? sub = root.TryGetProperty("sub", out JsonElement s) ? s.GetString() : null;
            // Only translate Enterprise personas; real demo tokens (numeric
            // sub, scope=user-session) pass through untouched.
            if (sub is not (PersonaAdapter.UserA or PersonaAdapter.UserB)) return false;
            string? tenant = null;
            foreach (string name in new[] { "tenant_id", "tid", "tenant" })
                if (root.TryGetProperty(name, out JsonElement t) &&
                    t.ValueKind == JsonValueKind.String)
                { tenant = t.GetString(); break; }
            long exp = root.TryGetProperty("exp", out JsonElement e) &&
                       e.TryGetInt64(out long v) ? v : 0;
            bool algNone = header.RootElement.TryGetProperty("alg", out JsonElement alg) &&
                           alg.GetString() == "none";
            bool hasPerm = false;
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (!prop.Name.Contains("permission", StringComparison.OrdinalIgnoreCase))
                    continue;
                string text = prop.Value.ValueKind == JsonValueKind.Array
                    ? string.Join(",", prop.Value.EnumerateArray()
                        .Select(x => x.GetString() ?? ""))
                    : prop.Value.GetString() ?? "";
                // Demo permission keys look like "workflows.manage";
                // stripped personas carry "0" / empty / subset-of-one = none.
                if (text.Contains('.')) hasPerm = true;
            }
            string? jti = root.TryGetProperty("jti", out JsonElement j) &&
                          j.ValueKind == JsonValueKind.String
                ? j.GetString() : null;
            claims = new PersonaClaims(sub, tenant, exp, algNone, hasPerm, jti);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }

    private async Task TranslateAsync(
        HttpRequestMessage request, PersonaClaims persona, CancellationToken ct)
    {
        if (persona.AlgNone)
            return; // tampered token must reach the app as-is and be rejected

        bool expired = persona.Exp > 0 &&
                       persona.Exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string email = (persona.Tenant, persona.Subject, persona.HasDemoPermission) switch
        {
            (PersonaAdapter.TenantB, _, _) => PersonaAdapter.AdminBEmail,
            (PersonaAdapter.TenantA, PersonaAdapter.UserB, _) => PersonaAdapter.PlainAEmail,
            (_, _, false) => PersonaAdapter.NoPermAEmail,
            _ => PersonaAdapter.AdminAEmail
        };
        using IServiceScope scope = services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Seed once only: re-seeding on every probe re-inserts the BOLA
        // target workflow after a legitimate owner DELETE, and the
        // Enterprise side-effect spy then attributes that INSERT to the
        // next (403) probe as a leaked write (false MSEC102).
        if (!await db.Users.AnyAsync(
                u => u.Email == PersonaAdapter.AdminAEmail, ct))
            await PersonaAdapter.SeedAsync(db, ct);
        AppUser user = await db.Users.AsNoTracking()
            .FirstAsync(u => u.Email == email, ct);
        UserAuthService auth = scope.ServiceProvider.GetRequiredService<UserAuthService>();

        string token;
        bool revoked = false;
        if (expired)
        {
            token = CraftExpiredDemoToken(user);
        }
        else
        {
            UserAuthService.IssuedSession issued = auth.Issue(user);
            token = issued.Token;
            // RevokedToken persona: the minter pre-registered the
            // persona jti in the app's revocation store. Mirror that
            // revocation onto the translated demo session so the app
            // must reject it as a post-revoke replay.
            var store = scope.ServiceProvider
                .GetService<Muonroi.Auth.Jwt.ITokenRevocationStore>();
            revoked = persona.Jti is not null &&
                      store?.IsRevoked(persona.Jti) == true;
            if (revoked)
                auth.RevokeToken(issued.Jti, issued.ExpiresAt);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Agent API: attach the trusted key only for the owner persona
        // with a live session. A revoked/expired owner must reach the
        // app as a dead credential and get 401 (MSEC101) — never be
        // silently upgraded to the trusted key.
        string path = request.RequestUri?.AbsolutePath ?? "";
        if (path.StartsWith("/api/agent/", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.Remove("X-Api-Key");
            bool isOwner = email == PersonaAdapter.AdminAEmail &&
                           !expired && !revoked;
            if (isOwner)
                request.Headers.TryAddWithoutValidation(
                    "X-Api-Key", SecurityFactory.ApiKey);
        }
    }

    /// <summary>Demo-format session JWT (same claims/issuer/scope, signed
    /// with the test Auth:SigningKey) whose exp is already past.</summary>
    private static string CraftExpiredDemoToken(AppUser user)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
            new { alg = "HS256", typ = "JWT" }));
        string payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = user.Id.ToString(), email = user.Email, name = user.DisplayName,
            tenant = user.TenantId, role = user.Role, hostAdmin = false,
            permissions = Array.Empty<string>(), guest = false,
            iss = UiActivationTokenService.Issuer,
            scope = UserAuthService.SessionScope,
            iat = now - 7200, exp = now - 3600
        }));
        string input = $"{header}.{payload}";
        using var hmac = new HMACSHA256(
            Encoding.UTF8.GetBytes(SecurityFactory.AuthSigningKey));
        return $"{input}.{Base64UrlEncode(hmac.ComputeHash(Encoding.ASCII.GetBytes(input)))}";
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
