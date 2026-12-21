using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.Integration.Abstractions;
using Muonroi.Secrets.Secrets;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// AES-256-GCM encryption for vault credential values. The 32-byte key comes
/// from configuration <c>Vault:Key</c> (env <c>Vault__Key</c>, base64),
/// resolved through Muonroi.Secrets <see cref="ISecretProvider"/>. Without a
/// configured key a fixed development key is derived and a warning is logged
/// (demo only — set Vault__Key anywhere real credentials live; rotating the
/// key makes existing credentials unreadable, so re-create them after).
/// Wire format: base64(nonce[12] || tag[16] || ciphertext). The tenant id +
/// credential type are bound as GCM associated data, so a ciphertext copied
/// to another tenant/type row does not decrypt.
/// Note: Muonroi.Core MCryptographyExtension is AES-CBC without
/// authentication, so it is deliberately not used for the vault.
/// </summary>
public sealed class VaultCrypto
{
    private readonly byte[] _key;

    /// <summary>True when Vault:Key was configured (false = dev fallback key).</summary>
    public bool KeyConfigured { get; }

    public VaultCrypto(ISecretProvider secrets,
        Muonroi.Logging.Abstractions.IMLog<VaultCrypto>? log = null)
    {
        string? configured = secrets.GetSecret("Vault:Key");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                byte[] key = Convert.FromBase64String(configured.Trim());
                if (key.Length == 32)
                {
                    _key = key;
                    KeyConfigured = true;
                    return;
                }
                log?.Warn("Vault:Key is set but is not base64 for 32 bytes; " +
                          "falling back to the development vault key. Generate one " +
                          "with: openssl rand -base64 32");
            }
            catch (FormatException)
            {
                log?.Warn("Vault:Key is not valid base64; falling back to the " +
                          "development vault key. Generate one with: openssl rand -base64 32");
            }
        }
        else
        {
            log?.Warn("Vault:Key (env Vault__Key) is not configured; credentials are " +
                      "encrypted with a fixed development key. Set Vault__Key to " +
                      "base64 of 32 random bytes before storing real secrets.");
        }
        _key = SHA256.HashData(Encoding.UTF8.GetBytes("muonroi-studio-dev-vault-key"));
    }

    /// <summary>Test/direct constructor with an explicit 32-byte key.</summary>
    public VaultCrypto(byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("Vault key must be 32 bytes.", nameof(key));
        _key = key;
        KeyConfigured = true;
    }

    public string Encrypt(string tenantId, string type, string plaintext)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = Encoding.UTF8.GetBytes(plaintext);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        using var gcm = new AesGcm(_key, tag.Length);
        gcm.Encrypt(nonce, plain, cipher, tag, AssociatedData(tenantId, type));
        byte[] packed = new byte[nonce.Length + tag.Length + cipher.Length];
        nonce.CopyTo(packed, 0);
        tag.CopyTo(packed, nonce.Length);
        cipher.CopyTo(packed, nonce.Length + tag.Length);
        return Convert.ToBase64String(packed);
    }

    /// <summary>Decrypt; throws <see cref="CryptographicException"/> on a
    /// wrong key / tampered / cross-tenant ciphertext.</summary>
    public string Decrypt(string tenantId, string type, string encrypted)
    {
        byte[] packed = Convert.FromBase64String(encrypted);
        if (packed.Length < 12 + 16)
            throw new CryptographicException("Vault ciphertext is too short.");
        byte[] nonce = packed[..12];
        byte[] tag = packed[12..28];
        byte[] cipher = packed[28..];
        byte[] plain = new byte[cipher.Length];
        using var gcm = new AesGcm(_key, tag.Length);
        gcm.Decrypt(nonce, cipher, tag, plain, AssociatedData(tenantId, type));
        return Encoding.UTF8.GetString(plain);
    }

    private static byte[] AssociatedData(string tenantId, string type) =>
        Encoding.UTF8.GetBytes($"muonroi-vault:{tenantId}:{type}");
}

/// <summary>
/// Per-tenant credentials vault. Metadata (name/type/last4) lives in
/// <see cref="TenantCredential"/>; the secret values are a JSON dictionary
/// encrypted with <see cref="VaultCrypto"/> and never leave the server:
/// API DTOs expose name/type/last4/created only, logs and audit entries
/// carry name/type/last4 only.
///
/// The service implements Muonroi's <see cref="IConnectorCredentialStore"/>
/// contract so the building-block connectors/ecosystem consume the same
/// store. Muonroi.Integration.Persistence's EfConnectorCredentialStore is
/// not used directly: it has no name/type/last4 metadata or listing, its
/// DataProtection key ring is not persisted by default (credentials would
/// become unreadable on redeploy), its registration is Npgsql-only, and
/// GetAsync does not scope the row lookup by tenant. See
/// docs/BUILDING-BLOCK-ADOPTION.md.
/// </summary>
public sealed class CredentialVaultService(AppDbContext db, VaultCrypto crypto)
    : IConnectorCredentialStore
{
    public const string TypeHttpHeader = "http-header";
    public const string TypeSmtp = "smtp";
    public const string TypeSlackWebhook = "slack-webhook";
    public const string TypeTelegramBot = "telegram-bot";
    public const string TypeZaloOa = "zalo-oa";
    public static readonly string[] Types =
        [TypeHttpHeader, TypeSmtp, TypeSlackWebhook, TypeTelegramBot, TypeZaloOa];

    public bool KeyConfigured => crypto.KeyConfigured;

    /// <summary>True when the shop exists and is on Free: existing
    /// connection keys are suspended (kept, viewable/deletable,
    /// auto-reactivate on Pro) and the runtime must not use them — callers
    /// fall back to the honest outbox. A tenant with no Shop row was never
    /// downgraded, so its keys are not suspended.</summary>
    public async Task<bool> IsSuspendedByPlanAsync(string tenantId, CancellationToken ct)
    {
        string? edition = await db.Shops.AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .Select(s => s.Edition).FirstOrDefaultAsync(ct);
        return edition is not null && !BillingService.IsProOrAbove(edition);
    }

    public static string TypeLabelVi(string type) => type switch
    {
        TypeHttpHeader => "Khoá API (header HTTP)",
        TypeSmtp => "Gmail (SMTP)",
        TypeSlackWebhook => "Slack webhook",
        TypeTelegramBot => "Telegram bot",
        TypeZaloOa => "Zalo OA",
        _ => type
    };

    /// <summary>The value whose last 4 characters are shown as a hint.</summary>
    public static string PrimarySecret(string type, IReadOnlyDictionary<string, string> values) =>
        type switch
        {
            TypeHttpHeader => values.GetValueOrDefault("headerValue") ?? "",
            TypeSmtp => values.GetValueOrDefault("password") ?? "",
            TypeSlackWebhook => values.GetValueOrDefault("webhookUrl") ?? "",
            TypeTelegramBot => values.GetValueOrDefault("botToken") ?? "",
            TypeZaloOa => values.GetValueOrDefault("accessToken") ?? "",
            _ => values.Values.FirstOrDefault() ?? ""
        };

    public static string Last4Of(string secret) =>
        secret.Length <= 4 ? "••••" : secret[^4..];

    /// <summary>Validate + normalize user-entered values per type.
    /// Returns a Vietnamese error, or null and the cleaned dictionary.</summary>
    public static string? ValidateValues(string type,
        IReadOnlyDictionary<string, string?> input,
        out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>();
        string Get(string key) => (input.GetValueOrDefault(key) ?? "").Trim();
        switch (type)
        {
            case TypeHttpHeader:
            {
                string headerName = Get("headerName");
                if (headerName.Length == 0) headerName = "Authorization";
                if (!headerName.All(c => char.IsLetterOrDigit(c) || c == '-'))
                    return "Tên header chỉ gồm chữ, số và dấu gạch ngang (ví dụ Authorization hoặc X-Api-Key).";
                string headerValue = Get("headerValue");
                if (headerValue.Length == 0)
                    return "Hãy nhập giá trị khoá (ví dụ Bearer abc123… hoặc khoá API của bạn).";
                if (headerValue.Contains('\n') || headerValue.Contains('\r'))
                    return "Giá trị khoá không được chứa ký tự xuống dòng.";
                values["headerName"] = headerName;
                values["headerValue"] = headerValue;
                return null;
            }
            case TypeSmtp:
            {
                string host = Get("host");
                if (host.Length == 0) return "Hãy nhập máy chủ SMTP (ví dụ smtp.gmail.com).";
                string portText = Get("port");
                if (portText.Length == 0) portText = "587";
                if (!int.TryParse(portText, out int port) || port is < 1 or > 65535)
                    return "Cổng SMTP phải là số từ 1 đến 65535 (thường là 587 hoặc 465).";
                string from = Get("fromAddress");
                if (from.Length == 0 || !from.Contains('@'))
                    return "Hãy nhập địa chỉ email gửi đi hợp lệ (ví dụ shop@congty.vn).";
                values["host"] = host;
                values["port"] = port.ToString();
                values["username"] = Get("username");
                values["password"] = input.GetValueOrDefault("password") ?? "";
                values["fromAddress"] = from;
                values["fromName"] = Get("fromName");
                return null;
            }
            case TypeSlackWebhook:
            {
                string url = Get("webhookUrl");
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                    uri.Scheme != "https" ||
                    !(uri.Host.Equals("hooks.slack.com", StringComparison.OrdinalIgnoreCase) ||
                      uri.Host.EndsWith(".slack.com", StringComparison.OrdinalIgnoreCase)))
                    return "Địa chỉ Slack webhook phải bắt đầu bằng https://hooks.slack.com/services/… " +
                           "(lấy trong Slack: Apps → Incoming Webhooks).";
                values["webhookUrl"] = url;
                return null;
            }
            case TypeTelegramBot:
            {
                string secret = Get("botToken");
                if (secret.Length < 8)
                    return "Bot token chưa đúng — token Telegram trông như 123456789:AAE… (lấy từ @BotFather).";
                string targetId = Get("targetId");
                if (targetId.Length == 0)
                    return "Thiếu Chat ID — nhắn /start cho bot rồi lấy chat id (xem hướng dẫn từng bước ở mục Kết nối & khoá).";
                values["botToken"] = secret;
                values["targetId"] = targetId;
                return null;
            }
            case TypeZaloOa:
            {
                // Zalo OA: access token + User ID, plus the refresh trio
                // (refresh token + App ID + Secret Key) for auto-renewal.
                // The trio must be complete when any part is supplied —
                // Zalo's refresh API needs all three (same rule as
                // NotifyChannelService.SaveCredentialAsync). A complete
                // trio alone is enough: the access token is renewed on
                // first send. Previously these fields were silently
                // dropped here, so a key saved at Kết nối & khoá could
                // never auto-refresh.
                string secret = Get("accessToken");
                string refreshToken = Get("refreshToken");
                string appId = Get("appId");
                string appSecret = Get("appSecret");
                bool trioComplete = refreshToken.Length > 0 &&
                    appId.Length > 0 && appSecret.Length > 0;
                bool trioPartial = !trioComplete &&
                    (refreshToken.Length > 0 || appId.Length > 0 || appSecret.Length > 0);
                if (trioPartial)
                    return "Để tự gia hạn access token Zalo cần đủ 3 thứ cùng lúc: Refresh token, " +
                           "App ID và Secret Key của ứng dụng Zalo (API của Zalo yêu cầu cả ba). " +
                           "Thiếu một trong ba thì hệ thống không gia hạn thay bạn được — " +
                           "hãy bổ sung đủ rồi lưu lại.";
                if (secret.Length == 0 && !trioComplete)
                    return "Hãy dán Access token của OA, hoặc dán đủ Refresh token + App ID + " +
                           "Secret Key để hệ thống tự lấy access token (xem hướng dẫn từng bước " +
                           "ở mục Kết nối & khoá).";
                if (secret.Length > 0 && secret.Length < 8)
                    return "Access token Zalo OA quá ngắn — hãy dán nguyên token lấy từ trang quản trị Zalo OA.";
                string targetId = Get("targetId");
                if (targetId.Length == 0)
                    return "Thiếu User ID người nhận trên Zalo OA (xem hướng dẫn từng bước ở mục Kết nối & khoá).";
                if (secret.Length > 0) values["accessToken"] = secret;
                if (trioComplete)
                {
                    values["refreshToken"] = refreshToken;
                    values["appId"] = appId;
                    values["appSecret"] = appSecret;
                }
                values["targetId"] = targetId;
                return null;
            }
            default:
                return "Loại khoá kết nối không được hỗ trợ.";
        }
    }

    public async Task<List<TenantCredential>> ListAsync(string tenantId, CancellationToken ct) =>
        await db.TenantCredentials.AsNoTracking()
            .Where(c => c.TenantId == tenantId)
            .OrderBy(c => c.Type).ThenBy(c => c.Name)
            .ToListAsync(ct);

    public async Task<TenantCredential?> FindAsync(
        string tenantId, int id, CancellationToken ct) =>
        await db.TenantCredentials.AsNoTracking()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == id, ct);

    /// <summary>First credential of a type for the tenant (campaign /
    /// notification auto-pick when the node selects none).</summary>
    public async Task<TenantCredential?> FirstOfTypeAsync(
        string tenantId, string type, CancellationToken ct) =>
        await db.TenantCredentials.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.Type == type)
            .OrderBy(c => c.Id)
            .FirstOrDefaultAsync(ct);

    public async Task<TenantCredential> CreateAsync(string tenantId, string name, string type,
        Dictionary<string, string> values, string createdByEmail, CancellationToken ct)
    {
        var credential = new TenantCredential
        {
            TenantId = tenantId,
            Name = name,
            Type = type,
            EncryptedValues = crypto.Encrypt(tenantId, type, JsonSerializer.Serialize(values)),
            Last4 = Last4Of(PrimarySecret(type, values)),
            CreatedByEmail = createdByEmail
        };
        db.TenantCredentials.Add(credential);
        await db.SaveChangesAsync(ct);
        return credential;
    }

    /// <summary>Create or replace the tenant's credential of a type
    /// (notify channels keep exactly one Telegram / one Zalo OA key).</summary>
    public async Task<TenantCredential> UpsertByTypeAsync(string tenantId, string name,
        string type, Dictionary<string, string> values, string createdByEmail,
        CancellationToken ct)
    {
        TenantCredential? existing = await db.TenantCredentials
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Type == type, ct);
        if (existing is null)
            return await CreateAsync(tenantId, name, type, values, createdByEmail, ct);
        existing.Name = name;
        existing.EncryptedValues = crypto.Encrypt(tenantId, type, JsonSerializer.Serialize(values));
        existing.Last4 = Last4Of(PrimarySecret(type, values));
        existing.CreatedByEmail = createdByEmail;
        existing.CreatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return existing;
    }

    public async Task<bool> DeleteAsync(string tenantId, int id, CancellationToken ct)
    {
        TenantCredential? credential = await db.TenantCredentials
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == id, ct);
        if (credential is null) return false;
        db.TenantCredentials.Remove(credential);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Decrypted values for server-side use only. Returns null when
    /// the credential is missing, belongs to another tenant, or cannot be
    /// decrypted (vault key changed) — callers surface a friendly error.</summary>
    public Dictionary<string, string>? TryGetValues(TenantCredential credential)
    {
        try
        {
            string json = crypto.Decrypt(
                credential.TenantId, credential.Type, credential.EncryptedValues);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    public async Task<(TenantCredential Credential, Dictionary<string, string> Values)?>
        ResolveAsync(string tenantId, int id, string expectedType, CancellationToken ct)
    {
        TenantCredential? credential = await FindAsync(tenantId, id, ct);
        if (credential is null || credential.Type != expectedType) return null;
        Dictionary<string, string>? values = TryGetValues(credential);
        return values is null ? null : (credential, values);
    }

    // ── IConnectorCredentialStore (Muonroi.Integration.Abstractions) ────────
    // credentialId is the vault row id as a string. GetAsync is tenant-scoped:
    // a credential from another tenant resolves to an empty dictionary.

    public async Task<IReadOnlyDictionary<string, string>> GetAsync(
        string credentialId, string? tenantId, CancellationToken ct)
    {
        if (!int.TryParse(credentialId, out int id) || string.IsNullOrWhiteSpace(tenantId))
            return new Dictionary<string, string>();
        TenantCredential? credential = await FindAsync(tenantId, id, ct);
        if (credential is null) return new Dictionary<string, string>();
        // Suspended by plan (Free): connectors get nothing, like no key.
        if (await IsSuspendedByPlanAsync(tenantId, ct))
            return new Dictionary<string, string>();
        return TryGetValues(credential) ?? new Dictionary<string, string>();
    }

    public async Task SaveAsync(string credentialId, string? tenantId,
        Dictionary<string, string> values, CancellationToken ct)
    {
        string tenant = string.IsNullOrWhiteSpace(tenantId) ? "default" : tenantId;
        if (int.TryParse(credentialId, out int id))
        {
            TenantCredential? existing = await db.TenantCredentials
                .FirstOrDefaultAsync(c => c.TenantId == tenant && c.Id == id, ct);
            if (existing is not null)
            {
                existing.EncryptedValues = crypto.Encrypt(
                    tenant, existing.Type, JsonSerializer.Serialize(values));
                existing.Last4 = Last4Of(PrimarySecret(existing.Type, values));
                await db.SaveChangesAsync(ct);
                return;
            }
        }
        // New connector credential without Studio metadata: name = id,
        // type from values["__type"] when it is a known vault type.
        string type = values.GetValueOrDefault("__type") is { } t && Types.Contains(t)
            ? t : TypeHttpHeader;
        await CreateAsync(tenant, credentialId, type, values, "connector-store", ct);
    }

    public async Task DeleteAsync(string credentialId, string? tenantId, CancellationToken ct)
    {
        if (int.TryParse(credentialId, out int id) && !string.IsNullOrWhiteSpace(tenantId))
            await DeleteAsync(tenantId, id, ct);
    }
}
