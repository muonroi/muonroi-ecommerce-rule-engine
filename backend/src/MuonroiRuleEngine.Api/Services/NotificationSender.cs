using System.Text.Json;
using Muonroi.Integration.Abstractions;
using Muonroi.RuleEngine.Abstractions;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>Outcome of a real notification send attempt. Error text is
/// user-facing Vietnamese and never contains secret values.
/// <paramref name="CheckKind"/> only matters for credential tests and
/// keeps them honest: "live-connection" (SMTP really connected),
/// "live-message" (Slack really received a test message) or
/// "format-only" (http-header: decrypt + format checked, NOTHING was
/// called, so a wrong key still passes — the UI must not present it as
/// a verified connection).</summary>
public sealed record NotificationSendResult(
    bool Success, string? Error, string? CheckKind = null)
{
    public static NotificationSendResult Ok(string? checkKind = null) =>
        new(true, null, checkKind);
    public static NotificationSendResult Fail(string error, string? checkKind = null) =>
        new(false, error, checkKind);

    /// <summary>True only when a live system actually accepted the
    /// credential during the test.</summary>
    public bool Verified => Success && CheckKind is "live-connection" or "live-message";
}

/// <summary>
/// Real email/Slack sending for the notification node and campaigns.
/// Implementations receive the already-decrypted vault values; the values
/// must never be logged or written to run history/outbox.
/// </summary>
public interface INotificationSender
{
    Task<NotificationSendResult> SendEmailAsync(string tenantId, TenantCredential credential,
        IReadOnlyDictionary<string, string> values, string to, string subject, string body,
        CancellationToken ct);
    Task<NotificationSendResult> SendSlackAsync(string tenantId, TenantCredential credential,
        IReadOnlyDictionary<string, string> values, string text, CancellationToken ct);
    /// <summary>Connectivity check for the vault "test" action. For Slack
    /// this sends a real test message (Slack has no test endpoint); for
    /// SMTP it connects (and authenticates when a username is set) without
    /// sending mail.</summary>
    Task<NotificationSendResult> TestAsync(string tenantId, TenantCredential credential,
        IReadOnlyDictionary<string, string> values, CancellationToken ct);
}

/// <summary>
/// Sends through the Muonroi building-block connectors
/// (Muonroi.Integration.Connectors: SmtpConnector type "email",
/// SlackWebhookConnector type "slack", resolved via IConnectorRegistry)
/// instead of hand-rolling SMTP/webhook clients. Vault values are mapped to
/// the connectors' credential keys (smtpHost/smtpPort/smtpUsername/
/// smtpPassword, webhookUrl) at call time only.
/// </summary>
public sealed class MuonroiConnectorNotificationSender(
    IConnectorRegistry registry,
    Muonroi.Logging.Abstractions.IMLog<MuonroiConnectorNotificationSender>? log = null)
    : INotificationSender
{
    public async Task<NotificationSendResult> SendEmailAsync(string tenantId,
        TenantCredential credential, IReadOnlyDictionary<string, string> values,
        string to, string subject, string body, CancellationToken ct)
    {
        IServiceTaskConnector? connector = registry.Resolve("email");
        if (connector is null)
            return NotificationSendResult.Fail("Máy chủ chưa sẵn sàng gửi email (thiếu connector SMTP).");
        string from = values.GetValueOrDefault("fromAddress") ?? "";
        string fromName = values.GetValueOrDefault("fromName") ?? "";
        var context = new ConnectorContext
        {
            Config = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                to,
                from = fromName.Length > 0 ? $"{fromName} <{from}>" : from,
                subject,
                body,
                isHtml = false
            })),
            InputFacts = new FactBag(),
            Credentials = new Dictionary<string, string>
            {
                ["smtpHost"] = values.GetValueOrDefault("host") ?? "",
                ["smtpPort"] = values.GetValueOrDefault("port") ?? "587",
                ["smtpUsername"] = values.GetValueOrDefault("username") ?? "",
                ["smtpPassword"] = values.GetValueOrDefault("password") ?? ""
            },
            TenantId = tenantId,
            CorrelationId = null
        };
        ConnectorResult result = await connector.ExecuteAsync(context, ct);
        // Name/type/recipient only — never host credentials or password.
        log?.Info("Notification email via credential {CredentialName} to {Recipient}: {Success}",
            credential.Name, to, result.Success);
        return result.Success
            ? NotificationSendResult.Ok()
            : NotificationSendResult.Fail(
                $"Gửi email qua SMTP “{credential.Name}” thất bại: {Sanitize(result.ErrorMessage)} " +
                "Hãy kiểm tra máy chủ/cổng/tài khoản SMTP trong mục Kết nối & khoá.");
    }

    public async Task<NotificationSendResult> SendSlackAsync(string tenantId,
        TenantCredential credential, IReadOnlyDictionary<string, string> values,
        string text, CancellationToken ct)
    {
        IServiceTaskConnector? connector = registry.Resolve("slack");
        if (connector is null)
            return NotificationSendResult.Fail("Máy chủ chưa sẵn sàng gửi Slack (thiếu connector Slack).");
        var context = SlackContext(tenantId, values, text);
        ConnectorResult result = await connector.ExecuteAsync(context, ct);
        log?.Info("Notification Slack via credential {CredentialName}: {Success}",
            credential.Name, result.Success);
        return result.Success
            ? NotificationSendResult.Ok()
            : NotificationSendResult.Fail(
                $"Gửi Slack qua “{credential.Name}” thất bại: {Sanitize(result.ErrorMessage)} " +
                "Hãy kiểm tra lại địa chỉ webhook trong mục Kết nối & khoá.");
    }

    public async Task<NotificationSendResult> TestAsync(string tenantId,
        TenantCredential credential, IReadOnlyDictionary<string, string> values,
        CancellationToken ct)
    {
        switch (credential.Type)
        {
            case CredentialVaultService.TypeSmtp:
            {
                IServiceTaskConnector? connector = registry.Resolve("email");
                if (connector is null)
                    return NotificationSendResult.Fail("Máy chủ chưa sẵn sàng kiểm tra SMTP.");
                var context = new ConnectorContext
                {
                    Config = JsonDocument.Parse("{}"),
                    InputFacts = new FactBag(),
                    Credentials = new Dictionary<string, string>
                    {
                        ["smtpHost"] = values.GetValueOrDefault("host") ?? "",
                        ["smtpPort"] = values.GetValueOrDefault("port") ?? "587",
                        ["smtpUsername"] = values.GetValueOrDefault("username") ?? "",
                        ["smtpPassword"] = values.GetValueOrDefault("password") ?? ""
                    },
                    TenantId = tenantId,
                    CorrelationId = null
                };
                bool ok = await connector.TestConnectionAsync(context, ct);
                return ok
                    ? NotificationSendResult.Ok("live-connection")
                    : NotificationSendResult.Fail(
                        $"Không kết nối được tới máy chủ SMTP của “{credential.Name}”. " +
                        "Hãy kiểm tra máy chủ và cổng (thường là 587).", "live-connection");
            }
            case CredentialVaultService.TypeSlackWebhook:
            {
                // Slack has no ping endpoint: a test is a real message.
                NotificationSendResult sent = await SendSlackAsync(tenantId, credential, values,
                    "Muonroi Studio: tin nhắn kiểm tra kết nối Slack thành công.", ct);
                return sent with { CheckKind = "live-message" };
            }
            default:
            {
                // http-header / telegram-bot / zalo-oa: no side-effect-free
                // ping (a Telegram/Zalo test would message a real person —
                // use "Gửi thử" in Kênh thông báo for that), so a test only
                // proves the stored value decrypts and is well-formed.
                string? validation = CredentialVaultService.ValidateValues(
                    credential.Type,
                    values.ToDictionary(kv => kv.Key, kv => (string?)kv.Value),
                    out _);
                return validation is null
                    ? NotificationSendResult.Ok("format-only")
                    : NotificationSendResult.Fail(validation, "format-only");
            }
        }
    }

    private static ConnectorContext SlackContext(string tenantId,
        IReadOnlyDictionary<string, string> values, string text) => new()
    {
        Config = JsonDocument.Parse(JsonSerializer.Serialize(new { text })),
        InputFacts = new FactBag(),
        Credentials = new Dictionary<string, string>
        {
            ["webhookUrl"] = values.GetValueOrDefault("webhookUrl") ?? ""
        },
        TenantId = tenantId,
        CorrelationId = null
    };

    /// <summary>Trim connector errors for display; strip anything URL-like
    /// so a webhook URL can never leak through an error message.</summary>
    public static string Sanitize(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return "lỗi không rõ.";
        string text = System.Text.RegularExpressions.Regex.Replace(
            error, @"https?://\S+", "[địa chỉ đã ẩn]");
        return text.Length <= 300 ? text : text[..300] + "…";
    }
}
