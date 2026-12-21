using System.Text.Json;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Core.Helpers;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;

namespace MuonroiRuleEngine.Api.License;

/// <summary>
/// License activation wiring (Muonroi.Governance OSS verifier).
///
/// License material is read ONLY from environment/configuration, never from
/// the repository:
///   MUONROI_LICENSE_JSON          full license.json content (secret)
///   MUONROI_LICENSE_PUBLIC_KEY    public.pem content (public key)
///   MUONROI_ACTIVATION_PROOF_JSON activation_proof.json content (secret, optional)
///   MUONROI_ACTIVATION_JWT        activation_jwt.txt content (secret, optional,
///                                 required by licensed frontend components)
/// or file paths via LicenseConfigs__LicenseFilePath / __PublicKeyPath /
/// __ActivationProofPath / __ActivationJwtPath (secret files on the host).
///
/// Env content is materialized to a private temp directory so the real
/// Muonroi LicenseStore/LicenseVerifier can read it. Nothing is logged.
/// Without any license the app runs in Free/OSS mode (LicenseState.CreateFree).
/// </summary>
public static class LicenseBootstrap
{
    public sealed record LicenseMaterial(
        bool LicenseConfigured, bool PublicKeyConfigured,
        bool ActivationProofConfigured, bool ActivationJwtConfigured);

    /// <summary>Materialize env-provided license material; returns what was found.</summary>
    public static LicenseMaterial Materialize(WebApplicationBuilder builder)
    {
        // Locked env names (documented in DEPLOY.md): raw file contents pasted
        // into the host dashboard. Base64-encoded content is also accepted.
        string? licenseJson = NormalizeContent(Env("MUONROI_LICENSE_JSON"), "{");
        string? publicKey = NormalizeContent(Env("MUONROI_LICENSE_PUBLIC_KEY"), "-----BEGIN");
        string? proofJson = NormalizeContent(Env("MUONROI_ACTIVATION_PROOF_JSON"), "{");
        string? jwt = Env("MUONROI_ACTIVATION_JWT")?.Trim();

        bool licenseConfigured = licenseJson is not null ||
            !string.IsNullOrWhiteSpace(builder.Configuration["LicenseConfigs:LicenseFilePath"]);
        bool keyConfigured = publicKey is not null ||
            !string.IsNullOrWhiteSpace(builder.Configuration["LicenseConfigs:PublicKeyPath"]);
        bool proofConfigured = proofJson is not null;
        bool jwtConfigured = jwt is not null;

        if (licenseJson is null && publicKey is null && proofJson is null && jwt is null)
            return new LicenseMaterial(licenseConfigured, keyConfigured, proofConfigured, jwtConfigured);

        string dir = Path.Combine(Path.GetTempPath(), "muonroi-license-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        void Write(string fileName, string content, string configKey)
        {
            string path = Path.Combine(dir, fileName);
            File.WriteAllText(path, content);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            builder.Configuration[configKey] = path;
        }

        if (licenseJson is not null) Write("license.json", licenseJson, "LicenseConfigs:LicenseFilePath");
        if (publicKey is not null) Write("public.pem", publicKey, "LicenseConfigs:PublicKeyPath");
        if (proofJson is not null) Write("activation_proof.json", proofJson, "LicenseConfigs:ActivationProofPath");
        if (jwt is not null) Write("activation_jwt.txt", jwt, "LicenseConfigs:ActivationJwtPath");

        return new LicenseMaterial(licenseConfigured, keyConfigured, proofConfigured, jwtConfigured);
    }

    /// <summary>
    /// Verify the configured license with the real Muonroi LicenseVerifier
    /// before DI registration, so licensed .Web packages are only registered
    /// when the tier truly qualifies. Free/invalid => OSS fallback, app runs.
    /// Note: LicenseVerifier checks signature/expiry/fingerprint/hardware;
    /// it does not compare ProjectId against this app.
    /// </summary>
    public static LicenseState PreVerify(WebApplicationBuilder builder)
    {
        var configs = new LicenseConfigs();
        builder.Configuration.GetSection(LicenseConfigs.SectionName).Bind(configs);
        var json = new MJsonSerializeService();
        var store = new LicenseStore(builder.Environment, configs, json);
        var verifier = new LicenseVerifier(configs, builder.Environment, json);
        LicensePayload? payload = store.Load();
        ActivationProof? proof = store.LoadActivationProof();
        // Fingerprint/hardware are only enforced when the payload binds them;
        // the DI-registered LicenseState re-verifies with the real fingerprint.
        return verifier.Verify(payload, proof, runtimeFingerprint: string.Empty);
    }

    public static void AddLicenseServices(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        builder.Services.AddSingleton<IMDateTimeService, MDateTimeService>();
        builder.Services.AddLicenseProtection(builder.Configuration);
    }

    private static string? Env(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>Trim pasted content; if it does not look like the expected raw
    /// format but decodes from base64 into it, use the decoded content.</summary>
    private static string? NormalizeContent(string? value, string expectedPrefix)
    {
        if (value is null) return null;
        string trimmed = value.Trim();
        if (trimmed.StartsWith(expectedPrefix, StringComparison.Ordinal)) return trimmed;
        try
        {
            string decoded = System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(trimmed)).Trim();
            if (decoded.StartsWith(expectedPrefix, StringComparison.Ordinal)) return decoded;
        }
        catch (FormatException) { /* fall through: verifier will reject */ }
        return trimmed;
    }

    /// <summary>Sanitized status: tier/features/expiry/valid only — never signature or keys.</summary>
    public static object StatusPayload(LicenseState state, LicenseMaterial material) => new
    {
        valid = state.IsValid,
        tier = state.Tier.ToString(),
        trustedTier = state.TrustedTier.ToString(),
        features = state.Features ?? state.Payload?.AllowedFeatures ?? [],
        expiresAt = state.ExpiresAt ?? state.Payload?.ExpiresAt,
        isExpired = state.IsExpired,
        error = state.Error,
        licenseConfigured = material.LicenseConfigured,
        activationProofPresent = state.ActivationProof is not null || material.ActivationProofConfigured,
        activationJwtPresent = material.ActivationJwtConfigured
    };
}
