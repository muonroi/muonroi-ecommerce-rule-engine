using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Muonroi.Governance.License;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Phase 3 activation bridge (docs/UI-ENGINE-UPGRADE-PLAN.md): the backend
/// already verifies the Muonroi license, so it mints a short-lived HS256 JWT
/// for frontend UI components instead of asking the user to paste an
/// activation JWT. Hand-rolled HMAC-SHA256 + base64url — no new NuGet
/// dependency for one small token.
///
/// Behaviour choices (documented, deliberate):
/// - Valid license with tier != Free  -> scope "ui-components", real tier/features.
/// - Free / invalid / expired license -> SOFT DOWNGRADE: still issue a token,
///   but scope "ui-oss", tier "Free", limited=true. Components check the
///   scope claim and keep OSS features working instead of hard-failing.
/// - Signing key from config UiActivation:SigningKey (env
///   UiActivation__SigningKey). When unset, an ephemeral random per-process
///   key is generated and a warning logged once: tokens then invalidate on
///   restart / differ between instances — set the env var in production.
/// - Issuance requires a signed-in user (POST /api/ui/activation-token
///   returns 401 when anonymous); the token carries that user's tenant and
///   the server-verified license tier/features.
/// </summary>
public sealed class UiActivationTokenService
{
    public const string Issuer = "muonroi-rule-engine";
    public const string LicensedScope = "ui-components";
    public const string OssScope = "ui-oss";
    public const int LifetimeMinutes = 30;

    private readonly LicenseState _license;
    private readonly Muonroi.Logging.Abstractions.IMLog<UiActivationTokenService> _log;
    private readonly TimeProvider _time;
    private readonly byte[] _signingKey;

    /// <summary>True when UiActivation:SigningKey was configured (stable
    /// across restarts/instances); false = ephemeral per-process key.</summary>
    public bool SigningKeyConfigured { get; }

    public UiActivationTokenService(
        IConfiguration configuration,
        LicenseState license,
        Muonroi.Logging.Abstractions.IMLog<UiActivationTokenService> log,
        TimeProvider? timeProvider = null)
    {
        _license = license;
        _log = log;
        _time = timeProvider ?? TimeProvider.System;

        string? configured = configuration["UiActivation:SigningKey"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            _signingKey = RandomNumberGenerator.GetBytes(32);
            SigningKeyConfigured = false;
            // Singleton service => this warning fires once per process.
            _log.Warn(
                "UiActivation:SigningKey is not configured; using an ephemeral " +
                "per-process signing key. UI activation tokens will invalidate on " +
                "restart and differ between instances. Set env " +
                "UiActivation__SigningKey (32+ random characters) in production.");
        }
        else
        {
            _signingKey = Encoding.UTF8.GetBytes(configured);
            SigningKeyConfigured = true;
            if (_signingKey.Length < 32)
                _log.Warn(
                    "UiActivation:SigningKey is shorter than 32 bytes; use a longer " +
                    "random secret in production.");
        }
    }

    /// <summary>Licensed = verified license whose trusted tier is above Free.
    /// TrustedTier (not the raw claimed Tier) so an unverified payload can
    /// never unlock the ui-components scope.</summary>
    private bool Licensed =>
        _license.IsValid && _license.TrustedTier != LicenseTier.Free;

    public string Scope => Licensed ? LicensedScope : OssScope;

    public sealed record ActivationResult(
        string Token, DateTimeOffset ExpiresAt, string Tier,
        string[] Features, string Scope, bool Limited);

    public sealed record ActivationStatus(
        string Tier, bool Valid, string Scope, bool SigningKeyConfigured);

    public ActivationStatus Status() => new(
        _license.TrustedTier.ToString(), _license.IsValid, Scope, SigningKeyConfigured);

    /// <summary>Mint a 30-minute activation token (see class remarks for the
    /// soft-downgrade rule). Audited via IMLog without the token itself.</summary>
    public ActivationResult Issue(string tenantId = "default", string subject = "ui",
        string role = Permissions.RoleUser, string[]? permissions = null, string? edition = null)
    {
        bool licensed = Licensed;
        string tier = licensed ? _license.TrustedTier.ToString() : LicenseTier.Free.ToString();
        string[] features = licensed
            ? _license.Features ?? _license.Payload?.AllowedFeatures ?? []
            : [];
        string scope = licensed ? LicensedScope : OssScope;

        DateTimeOffset now = _time.GetUtcNow();
        DateTimeOffset expiresAt = now.AddMinutes(LifetimeMinutes);
        string header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
            new { alg = "HS256", typ = "JWT" }));
        string payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = subject,
            iss = Issuer,
            tenant = tenantId,
            role,
            permissions = permissions ?? Permissions.For(role, isHostAdmin: false),
            // edition = subscription plan (guest trial stays Free even on
            // an Enterprise-licensed server); tier/licenseTier = the
            // server license, a separate concept with its own label.
            edition = Permissions.NormalizeEdition(edition) ?? "Free",
            plan = Permissions.NormalizeEdition(edition) ?? "Free",
            tier,
            licenseTier = tier,
            features,
            scope,
            iat = now.ToUnixTimeSeconds(),
            exp = expiresAt.ToUnixTimeSeconds()
        }));
        string signingInput = $"{header}.{payload}";
        string signature = Base64UrlEncode(Sign(signingInput));

        _log.Audit("ui.activation-token.issue", "UiActivation", tenantId,
            isSuccess: true, previousStatus: null, newStatus: scope,
            extraData: new { tier, limited = !licensed, expiresInMinutes = LifetimeMinutes });

        return new ActivationResult(
            $"{signingInput}.{signature}", expiresAt, tier, features, scope, Limited: !licensed);
    }

    /// <summary>
    /// Verify signature (fixed-time), alg, issuer and expiry. Returns the
    /// payload document on success (caller disposes). Nothing is protected
    /// by this yet — it exists for tests and future component/API checks.
    /// </summary>
    public bool TryVerify(string? token, out JsonDocument? payload)
    {
        payload = null;
        if (string.IsNullOrWhiteSpace(token)) return false;
        string[] parts = token.Split('.');
        if (parts.Length != 3) return false;

        byte[] providedSignature;
        try
        {
            using JsonDocument header = JsonDocument.Parse(Base64UrlDecode(parts[0]));
            if (!header.RootElement.TryGetProperty("alg", out JsonElement alg) ||
                alg.GetString() != "HS256")
                return false;
            providedSignature = Base64UrlDecode(parts[2]);
            payload = JsonDocument.Parse(Base64UrlDecode(parts[1]));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            payload?.Dispose();
            payload = null;
            return false;
        }

        byte[] expectedSignature = Sign($"{parts[0]}.{parts[1]}");
        bool signatureOk = providedSignature.Length == expectedSignature.Length &&
            CryptographicOperations.FixedTimeEquals(providedSignature, expectedSignature);
        JsonElement root = payload.RootElement;
        bool issuerOk = root.TryGetProperty("iss", out JsonElement iss) &&
                        iss.GetString() == Issuer &&
                        root.TryGetProperty("scope", out JsonElement scopeEl) &&
                        scopeEl.GetString() is LicensedScope or OssScope;
        bool notExpired = root.TryGetProperty("exp", out JsonElement exp) &&
                          exp.TryGetInt64(out long expUnix) &&
                          expUnix > _time.GetUtcNow().ToUnixTimeSeconds();
        if (!signatureOk || !issuerOk || !notExpired)
        {
            payload.Dispose();
            payload = null;
            return false;
        }
        return true;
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
