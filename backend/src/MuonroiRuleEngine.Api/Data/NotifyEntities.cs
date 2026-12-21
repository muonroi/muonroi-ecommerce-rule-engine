namespace MuonroiRuleEngine.Api.Data;

/// <summary>Honest delivery log for Zalo/Telegram sends:
/// sent (provider accepted) | failed (provider/network error, detail is
/// sanitized, never contains the secret) | outbox (no credential configured,
/// message only recorded in the outbox — not sent anywhere).
/// The credentials themselves live in the existing tenant vault
/// (<see cref="TenantCredential"/> types telegram-bot / zalo-oa, encrypted by
/// VaultCrypto) — there is deliberately no second vault table.</summary>
public sealed class NotifyDelivery
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    /// <summary>telegram | zalo</summary>
    public string Channel { get; set; } = string.Empty;
    /// <summary>sent | failed | outbox</summary>
    public string Status { get; set; } = "outbox";
    public string TargetId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
