using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Signed webhooks (the recommended way to call a webhook-trigger):
///
///   X-Muonroi-Timestamp: &lt;unix seconds when the request was sent&gt;
///   X-Muonroi-Signature: sha256=&lt;hex HMAC-SHA256(secret,
///                                     timestamp + "." + rawBody)&gt;
///
/// The timestamp must be within ±5 minutes of server time and each
/// signature may be used only once inside that window, so a captured
/// request cannot be replayed. Senders must sign every attempt with a
/// fresh timestamp (a retry re-signed later is a new signature).
///
/// The legacy shared-secret header X-Webhook-Secret is still accepted for
/// senders that cannot sign, but it proves nothing about the body and has
/// no replay protection — docs/WEBHOOK-SECURITY.md tells integrators to
/// prefer the signature. When a signature header is present it must
/// verify; a bad signature is never downgraded to the legacy check.
///
/// Replay memory is per-process: correct for the single-instance demo
/// deployment. A multi-instance deployment must move
/// <see cref="WebhookReplayCache"/> to shared storage (Redis/DB) — the
/// interface is intentionally tiny for that swap.
/// </summary>
public static class WebhookSignature
{
    public const string TimestampHeader = "X-Muonroi-Timestamp";
    public const string SignatureHeader = "X-Muonroi-Signature";
    public const string LegacySecretHeader = "X-Webhook-Secret";

    /// <summary>Accepted clock skew / replay window, in seconds.</summary>
    public const int ToleranceSeconds = 300;

    public static string Sign(string secret, long timestampSeconds, string rawBody)
    {
        byte[] mac = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(
                timestampSeconds.ToString(CultureInfo.InvariantCulture) + "." + rawBody));
        return "sha256=" + Convert.ToHexString(mac).ToLowerInvariant();
    }

    public enum Verdict { Ok, MissingTimestamp, StaleTimestamp, BadSignature, Replay }

    /// <summary>Verify a signed request. <paramref name="now"/> is injected
    /// so tests can pin the clock; production passes UtcNow.</summary>
    public static Verdict Verify(
        string secret, string? timestampHeader, string? signatureHeader,
        string rawBody, DateTimeOffset now, WebhookReplayCache replayCache,
        string scope)
    {
        if (!long.TryParse(timestampHeader, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out long timestamp))
            return Verdict.MissingTimestamp;
        long nowSeconds = now.ToUnixTimeSeconds();
        if (Math.Abs(nowSeconds - timestamp) > ToleranceSeconds)
            return Verdict.StaleTimestamp;

        string expected = Sign(secret, timestamp, rawBody);
        string provided = (signatureHeader ?? "").Trim();
        bool match = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(provided.ToLowerInvariant())),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
        if (!match) return Verdict.BadSignature;

        // Only a *valid* signature enters the replay cache, so attackers
        // cannot poison it with garbage to block the real sender.
        return replayCache.TryRecord(scope + ":" + expected, now)
            ? Verdict.Ok
            : Verdict.Replay;
    }

    /// <summary>Constant-time legacy shared-secret comparison (digests, so
    /// neither length nor a matching prefix leaks through timing).</summary>
    public static bool LegacySecretMatches(string secret, string? provided) =>
        !string.IsNullOrEmpty(provided) &&
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(provided)),
            SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}

/// <summary>Seen-signature memory for replay rejection. Entries expire
/// after twice the tolerance window (a signature older than that is
/// stale anyway). Bounded: expired entries are swept on insert.</summary>
public sealed class WebhookReplayCache
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new();

    /// <summary>True the first time a signature is recorded, false on replay.</summary>
    public bool TryRecord(string signatureKey, DateTimeOffset now)
    {
        if (_seen.Count > 4096)
        {
            DateTimeOffset cutoff = now.AddSeconds(-2 * WebhookSignature.ToleranceSeconds);
            foreach (KeyValuePair<string, DateTimeOffset> entry in _seen)
                if (entry.Value < cutoff)
                    _seen.TryRemove(entry.Key, out _);
        }
        return _seen.TryAdd(signatureKey, now);
    }
}
