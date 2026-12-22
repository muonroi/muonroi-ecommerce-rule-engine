using System.Net.Mail;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Notification channels (Email/Gmail, Slack, Telegram, Zalo OA) integrated
/// into the existing tenant credentials vault: one TenantCredential row per
/// channel type (smtp / slack-webhook / telegram-bot / zalo-oa),
/// AES-256-GCM encrypted by VaultCrypto via CredentialVaultService — the
/// same vault as http-header, not a second one. Email (Gmail app password)
/// is stored as an smtp credential (smtp.gmail.com) and Slack as a
/// slack-webhook credential, so workflow notification nodes auto-pick them.
/// Zalo values additionally carry refreshToken/appId/appSecret/
/// accessTokenExpiresAt for automatic access-token renewal.
/// Secrets are never returned, logged, or put in run history: the Telegram
/// token and Slack webhook URL travel in request URLs, so URLs are never
/// logged and provider error text is scrubbed. Without a credential the
/// message is recorded in the outbox only and the result says so.
///
/// Zalo: the OA access token is short-lived (Zalo reports expires_in,
/// roughly a day). With a refresh token + App ID + Secret Key saved, an
/// expired/rejected access token is renewed automatically via
/// POST https://oauth.zaloapp.com/v4/oa/access_token
/// (grant_type=refresh_token, secret_key header) and the send retried once.
/// Refresh tokens are single-use and rotate: the new pair is persisted
/// immediately. Honest limits: a refresh token lives about 3 months, so a
/// shop that never sends for longer must re-authorize the OA; refresh is
/// serialized per process, so multi-instance could still race.
/// </summary>
public sealed class NotifyChannelService(
    AppDbContext db, CredentialVaultService vault, IHttpClientFactory httpFactory,
    Muonroi.Logging.Abstractions.IMLog<NotifyChannelService> log,
    IGmailSmtpSender gmail)
{
    public const string HttpClientName = "notify-channels";
    public static readonly string[] Channels = ["email", "slack", "telegram", "zalo"];

    private static readonly JsonSerializerOptions PayloadJson =
        new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public sealed record ChannelStatus(
        string Channel, bool Configured, string? SecretHint, string? TargetId,
        DateTime? UpdatedAt, string Guide,
        bool HasRefreshToken = false, string? RefreshHint = null,
        string? AppId = null, DateTime? AccessTokenExpiresAt = null,
        bool Suspended = false);
    public sealed record SendResult(
        string Channel, string Status, string Message, string? Detail);

    private static readonly SemaphoreSlim ZaloRefreshLock = new(1, 1);
    private bool _tablesEnsured;

    public static string VaultType(string channel) => channel switch
    {
        "email" => CredentialVaultService.TypeSmtp,
        "slack" => CredentialVaultService.TypeSlackWebhook,
        "telegram" => CredentialVaultService.TypeTelegramBot,
        _ => CredentialVaultService.TypeZaloOa
    };

    private static string Label(string channel) => channel switch
    {
        "email" => "Gmail (SMTP)",
        "slack" => "Slack",
        "telegram" => "Telegram",
        _ => "Zalo OA"
    };

    private static string SecretKey(string channel) => channel switch
    {
        "email" => "password",
        "slack" => "webhookUrl",
        "telegram" => "botToken",
        _ => "accessToken"
    };

    // ── Vault (existing CredentialVaultService) ─────────────────────────────

    public async Task<IReadOnlyList<ChannelStatus>> StatusAsync(string tenantId, CancellationToken ct)
    {
        await EnsureTablesAsync(ct);
        bool suspended = await vault.IsSuspendedByPlanAsync(tenantId, ct);
        var result = new List<ChannelStatus>();
        foreach (string ch in Channels)
        {
            TenantCredential? c = await vault.FirstOfTypeAsync(tenantId, VaultType(ch), ct);
            Dictionary<string, string>? values = c is null ? null : vault.TryGetValues(c);
            result.Add(ToStatus(ch, c, values, suspended && c is not null));
        }
        return result;
    }

    private static ChannelStatus ToStatus(
        string channel, TenantCredential? c, Dictionary<string, string>? values,
        bool suspended = false)
    {
        string? refresh = values?.GetValueOrDefault("refreshToken");
        DateTime? expires = null;
        if (values?.GetValueOrDefault("accessTokenExpiresAt") is { Length: > 0 } raw &&
            DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsed))
            expires = parsed;
        return new ChannelStatus(channel, c is not null,
            c is null ? null : "••••" + c.Last4,
            values?.GetValueOrDefault("targetId") ??
                (channel == "email" ? values?.GetValueOrDefault("fromAddress") : null),
            c?.CreatedAt, Guide(channel),
            !string.IsNullOrEmpty(refresh),
            string.IsNullOrEmpty(refresh) ? null : "••••" + refresh[^Math.Min(4, refresh.Length)..],
            values?.GetValueOrDefault("appId"), expires, suspended);
    }

    /// <summary>Audit row for connection-key save/delete and external
    /// sends (P4-A): name/last4 + outcome only, never secret values.
    /// Written to the same AuditLogs table the Nhật ký page now merges,
    /// so a Slack "no_team" failure is visible there, not only in the
    /// delivery log. Caller saves (or this helper's row rides the same
    /// SaveChanges as the delivery/outbox rows).</summary>
    private void AddAudit(string tenantId, string actorEmail, int actorUserId,
        string action, string targetId, string details) =>
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorUserId,
            ActorEmail = actorEmail ?? string.Empty,
            Action = action,
            TargetType = "Credential",
            TargetId = targetId,
            TenantId = tenantId,
            Details = AuditService.SanitizeDetails(details)
        });

    /// <summary>Save (or update) the vault entry for one channel. Blank
    /// secret fields keep the previously saved value. Zalo refresh fields
    /// must be supplied together (refresh token + App ID + Secret Key).</summary>
    public async Task<ChannelStatus> SaveCredentialAsync(
        string tenantId, string channel, string secret, string targetId,
        CancellationToken ct, string? refreshToken = null, string? appId = null,
        string? appSecret = null, string actorEmail = "", int actorUserId = 0)
    {
        channel = NormalizeChannel(channel);
        secret = (secret ?? "").Trim();
        targetId = (targetId ?? "").Trim();
        refreshToken = (refreshToken ?? "").Trim();
        appId = (appId ?? "").Trim();
        appSecret = (appSecret ?? "").Trim();
        // Gmail app passwords are shown as 4 groups of 4; spaces are cosmetic.
        if (channel == "email") secret = secret.Replace(" ", "");
        await EnsureTablesAsync(ct);
        string type = VaultType(channel);
        TenantCredential? existing = await vault.FirstOfTypeAsync(tenantId, type, ct);
        Dictionary<string, string> values =
            (existing is null ? null : vault.TryGetValues(existing)) ?? [];
        bool hasSavedSecret = values.GetValueOrDefault(SecretKey(channel)) is { Length: > 0 };

        Validate(channel, secret, targetId, hasSavedSecret);
        if (channel == "zalo")
            ValidateZaloRefreshTrio(secret, refreshToken, appId, appSecret, values);

        if (secret.Length > 0)
        {
            values[SecretKey(channel)] = secret;
            if (channel == "zalo") values.Remove("accessTokenExpiresAt");
        }
        values["targetId"] = targetId;
        if (channel == "email")
        {
            values["host"] = "smtp.gmail.com";
            values["port"] = "587";
            values["username"] = targetId;
            values["fromAddress"] = targetId;
            values["fromName"] = values.GetValueOrDefault("fromName") ?? "";
        }
        if (channel == "zalo")
        {
            if (refreshToken.Length > 0) values["refreshToken"] = refreshToken;
            if (appSecret.Length > 0) values["appSecret"] = appSecret;
            if (appId.Length > 0) values["appId"] = appId;
        }
        TenantCredential saved = await vault.UpsertByTypeAsync(
            tenantId, Label(channel), type, values, "notify-channels", ct);
        log.Info("Notify credential saved for tenant {TenantId} channel {Channel} (hint {Hint})",
            tenantId, channel, "••••" + saved.Last4);

        // Zalo saved with only a refresh trio (no access token pasted):
        // renew right away so the shop knows the trio works.
        if (channel == "zalo" && secret.Length == 0 &&
            values.GetValueOrDefault("refreshToken") is { Length: > 0 })
        {
            string? error = await TryRefreshZaloAsync(tenantId, ct);
            if (error is not null)
            {
                // The key WAS saved — audit must say so even though the
                // immediate token renewal failed.
                AddAudit(tenantId, actorEmail, actorUserId, "credential.save",
                    saved.Id.ToString(),
                    $"Lưu khoá {Label(channel)} “{saved.Name}” (••••{saved.Last4}) " +
                    "nhưng chưa gia hạn được access token Zalo.");
                await db.SaveChangesAsync(ct);
                throw new FormatException(
                    "Đã lưu thông tin Zalo nhưng chưa gia hạn được access token: " + error +
                    " Kiểm tra lại Refresh token / App ID / Secret Key rồi lưu lại.");
            }
            saved = await vault.FirstOfTypeAsync(tenantId, type, ct) ?? saved;
            values = vault.TryGetValues(saved) ?? values;
        }
        AddAudit(tenantId, actorEmail, actorUserId, "credential.save",
            saved.Id.ToString(),
            $"Lưu khoá {Label(channel)} “{saved.Name}” (••••{saved.Last4}).");
        await db.SaveChangesAsync(ct);
        return ToStatus(channel, saved, values,
            await vault.IsSuspendedByPlanAsync(tenantId, ct));
    }

    private static void Validate(string channel, string secret, string targetId,
        bool hasSavedSecret)
    {
        switch (channel)
        {
            case "email":
                if (!IsEmail(targetId))
                    throw new FormatException(
                        "Thiếu địa chỉ Gmail gửi đi (ví dụ shopcuaban@gmail.com) — " +
                        "đây là hộp thư sẽ đứng tên gửi thông báo.");
                if (secret.Length == 0 && !hasSavedSecret)
                    throw new FormatException(
                        "Thiếu mật khẩu ứng dụng Gmail (app password) — mã 16 ký tự " +
                        "tạo ở myaccount.google.com/apppasswords sau khi bật xác minh " +
                        "2 bước (xem hướng dẫn từng bước). Đừng dán mật khẩu đăng nhập Gmail.");
                if (secret.Length > 0 && secret.Length != 16)
                    throw new FormatException(
                        "Mật khẩu ứng dụng Gmail phải gồm đúng 16 ký tự (Google hiển thị " +
                        "thành 4 nhóm, dán có dấu cách cũng được). Mã bạn dán có " +
                        $"{secret.Length} ký tự — có thể bạn đã dán nhầm mật khẩu đăng " +
                        "nhập Gmail. Tạo mã tại myaccount.google.com/apppasswords.");
                break;
            case "slack":
                if (secret.Length == 0 && !hasSavedSecret)
                    throw new FormatException(
                        "Thiếu Slack webhook URL — địa chỉ dạng " +
                        "https://hooks.slack.com/services/… lấy khi tạo Incoming " +
                        "Webhook cho kênh Slack (xem hướng dẫn từng bước).");
                if (secret.Length > 0 &&
                    !secret.StartsWith("https://hooks.slack.com/", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException(
                        "Slack webhook URL chưa đúng — phải bắt đầu bằng " +
                        "https://hooks.slack.com/services/… Hãy sao chép nguyên địa chỉ " +
                        "Slack cấp khi tạo Incoming Webhook.");
                break;
            case "telegram":
                if (secret.Length == 0 && !hasSavedSecret)
                    throw new FormatException(
                        "Thiếu bot token — token Telegram trông như 123456789:AAE… " +
                        "(lấy từ @BotFather, xem hướng dẫn từng bước).");
                if (secret.Length > 0 && secret.Length < 8)
                    throw new FormatException(
                        "Bot token chưa đúng — token Telegram trông như 123456789:AAE… (lấy từ @BotFather).");
                if (targetId.Length == 0)
                    throw new FormatException(
                        "Thiếu Chat ID — nhắn /start cho bot rồi lấy chat id (xem hướng dẫn từng bước).");
                break;
            case "zalo":
                if (targetId.Length == 0)
                    throw new FormatException(
                        "Thiếu User ID người nhận trên Zalo OA (xem hướng dẫn từng bước).");
                if (secret.Length > 0 && secret.Length < 8)
                    throw new FormatException(
                        "Access token Zalo OA quá ngắn — hãy dán nguyên token lấy từ trang quản trị Zalo OA.");
                break;
        }
    }

    private static void ValidateZaloRefreshTrio(string secret, string refreshToken,
        string appId, string appSecret, Dictionary<string, string> values)
    {
        bool anyNew = refreshToken.Length > 0 || appId.Length > 0 || appSecret.Length > 0;
        bool completeAfterSave =
            (refreshToken.Length > 0 || values.GetValueOrDefault("refreshToken") is { Length: > 0 }) &&
            (appId.Length > 0 || values.GetValueOrDefault("appId") is { Length: > 0 }) &&
            (appSecret.Length > 0 || values.GetValueOrDefault("appSecret") is { Length: > 0 });
        if (anyNew && !completeAfterSave)
            throw new FormatException(
                "Để tự gia hạn access token Zalo cần đủ 3 thứ cùng lúc: Refresh token, " +
                "App ID và Secret Key của ứng dụng Zalo (API của Zalo yêu cầu cả ba). " +
                "Thiếu một trong ba thì hệ thống không gia hạn thay bạn được — " +
                "hãy bổ sung đủ rồi lưu lại.");
        bool noAccessAnywhere = secret.Length == 0 &&
            values.GetValueOrDefault("accessToken") is not { Length: > 0 };
        if (noAccessAnywhere && !completeAfterSave)
            throw new FormatException(
                "Hãy dán Access token của OA, hoặc dán đủ Refresh token + App ID + " +
                "Secret Key để hệ thống tự lấy access token (xem hướng dẫn từng bước).");
    }

    private static bool IsEmail(string value)
    {
        try { return new MailAddress(value).Address == value; }
        catch (FormatException) { return false; }
    }

    public async Task<bool> DeleteCredentialAsync(string tenantId, string channel,
        CancellationToken ct, string actorEmail = "", int actorUserId = 0)
    {
        channel = NormalizeChannel(channel);
        TenantCredential? existing = await vault.FirstOfTypeAsync(tenantId, VaultType(channel), ct);
        if (existing is null || !await vault.DeleteAsync(tenantId, existing.Id, ct))
            return false;
        AddAudit(tenantId, actorEmail, actorUserId, "credential.delete",
            existing.Id.ToString(),
            $"Xoá khoá {Label(channel)} “{existing.Name}” (••••{existing.Last4}).");
        await db.SaveChangesAsync(ct);
        return true;
    }

    // ── Send ─────────────────────────────────────────────────────────────────

    /// <summary>Send for real when a credential exists; otherwise outbox-only.
    /// Always records a NotifyDelivery + an outbox entry (no secret inside).
    /// targetOverride: email recipient / explicit test target; empty means
    /// the vault's saved destination.</summary>
    public async Task<SendResult> SendAsync(
        string tenantId, string channel, string message, string? targetOverride,
        CancellationToken ct, string actorEmail = "", int actorUserId = 0)
    {
        channel = NormalizeChannel(channel);
        message = message.Trim();
        if (message.Length == 0)
            throw new FormatException("Nội dung thông báo đang trống.");
        if (message.Length > 4000) message = message[..4000];
        await EnsureTablesAsync(ct);
        TenantCredential? cred = await vault.FirstOfTypeAsync(tenantId, VaultType(channel), ct);
        Dictionary<string, string>? values = cred is null ? null : vault.TryGetValues(cred);
        string label = Label(channel);
        string target = string.IsNullOrWhiteSpace(targetOverride)
            ? values?.GetValueOrDefault("targetId") ??
              // Gmail (SMTP) key created at Kết nối & khoá carries
              // fromAddress instead of targetId: test-send defaults to
              // the shop's own Gmail.
              (channel == "email" ? values?.GetValueOrDefault("fromAddress") : null) ?? ""
            : targetOverride.Trim();
        if (channel == "slack" && target.Length == 0) target = "Slack";

        SendResult result;
        // Downgraded to Free after saving the key: the key is suspended, so
        // runtime must not send with it — outbox only, said plainly.
        bool suspended = cred is not null &&
            await vault.IsSuspendedByPlanAsync(tenantId, ct);
        string? secret = values?.GetValueOrDefault(SecretKey(channel));
        bool canZaloRefresh = channel == "zalo" && values is not null &&
            values.GetValueOrDefault("refreshToken") is { Length: > 0 } &&
            values.GetValueOrDefault("appSecret") is { Length: > 0 } &&
            values.GetValueOrDefault("appId") is { Length: > 0 };
        if (suspended)
        {
            result = new SendResult(channel, "outbox",
                $"Khoá {label} đang tạm ngưng do gói Miễn phí nên thông báo chỉ " +
                "được ghi vào hộp thư đi, chưa gửi thật. Khoá vẫn còn nguyên — " +
                "nâng Pro ở mục Gói & thanh toán là khoá tự dùng lại, không cần tạo mới.",
                null);
        }
        else if (cred is null || values is null ||
            (string.IsNullOrEmpty(secret) && !canZaloRefresh) || target.Length == 0)
        {
            string why = cred is null
                ? $"Chưa cấu hình khoá {label} cho shop này"
                : values is null || (string.IsNullOrEmpty(secret) && !canZaloRefresh)
                    ? $"Khoá {label} đã lưu không giải mã được (Vault__Key của máy chủ đã đổi) — hãy nhập lại khoá"
                    : $"Chưa có người nhận {label}";
            result = new SendResult(channel, "outbox",
                $"{why} nên thông báo chỉ được ghi vào hộp thư đi, chưa gửi thật. " +
                "Mở mục Kết nối & khoá để cấu hình khoá rồi gửi thử lại.", null);
        }
        else
        {
            result = channel switch
            {
                "email" => await SendEmailAsync(
                    values.GetValueOrDefault("fromAddress") ?? values["targetId"],
                    secret!, target, message, ct),
                "slack" => await SendSlackAsync(secret!, message, ct),
                "telegram" => await SendTelegramAsync(secret!, target, message, ct),
                _ => await SendZaloWithRefreshAsync(tenantId, values, secret, target, message, ct)
            };
        }

        // Audit every external send outcome (sent/failed/outbox) in the
        // same SaveChanges as delivery+outbox — including provider errors
        // like Slack no_team (Detail is already secret-scrubbed). Covers
        // both the Gửi thử button and workflow notification steps.
        string auditAction = result.Status switch
        {
            "sent" => "notify.sent",
            "failed" => "notify.failed",
            _ => "notify.outbox"
        };
        string keyHint = cred is null ? "" : $" qua khoá “{cred.Name}” (••••{cred.Last4})";
        AddAudit(tenantId, actorEmail, actorUserId, auditAction,
            cred?.Id.ToString() ?? channel,
            $"{label}{keyHint}: {result.Message}" +
            (string.IsNullOrWhiteSpace(result.Detail)
                ? "" : $" Chi tiết lỗi: {result.Detail}"));
        db.NotifyDeliveries.Add(new NotifyDelivery
        {
            TenantId = tenantId, Channel = channel, Status = result.Status,
            TargetId = target, Message = message, Detail = result.Detail
        });
        db.Outbox.Add(new OutboxEntry
        {
            TenantId = tenantId, Kind = "notification", Recipient = target,
            Subject = $"[{label}] " + (result.Status switch
            {
                "sent" => "Đã gửi thật",
                "failed" => "Gửi thất bại",
                _ => "Chưa gửi (hộp thư đi)"
            }),
            Body = message
        });
        await db.SaveChangesAsync(ct);
        return result;
    }

    public async Task<IReadOnlyList<NotifyDelivery>> RecentDeliveriesAsync(
        string tenantId, int take, CancellationToken ct)
    {
        await EnsureTablesAsync(ct);
        return await db.NotifyDeliveries.AsNoTracking()
            .Where(d => d.TenantId == tenantId)
            .OrderByDescending(d => d.Id).Take(Math.Clamp(take, 1, 100)).ToListAsync(ct);
    }

    private async Task<SendResult> SendEmailAsync(
        string fromEmail, string appPassword, string toEmail, string message,
        CancellationToken ct)
    {
        if (!IsEmail(toEmail))
            return new SendResult("email", "failed",
                $"Địa chỉ email người nhận “{toEmail}” chưa đúng định dạng nên chưa gửi được. " +
                "Kiểm tra trường email của khách/đơn rồi thử lại.", null);
        try
        {
            await gmail.SendAsync(fromEmail, appPassword, toEmail,
                "[Muonroi] Thông báo từ shop của bạn", message, ct);
            return new SendResult("email", "sent",
                $"Đã gửi thật qua Gmail từ {fromEmail} tới {toEmail} — kiểm tra hộp thư đến (cả mục Spam lần đầu).",
                null);
        }
        catch (Exception ex) when (ex is SmtpException or InvalidOperationException
                                       or TaskCanceledException or TimeoutException)
        {
            return new SendResult("email", "failed",
                "Gmail từ chối gửi. Thường là do mật khẩu ứng dụng sai/đã bị thu hồi " +
                "(đổi mật khẩu Gmail sẽ huỷ mọi app password) hoặc chưa bật xác minh 2 bước. " +
                "Tạo app password mới theo hướng dẫn ở mục Kết nối & khoá rồi lưu lại.",
                Scrub(ex.Message, appPassword));
        }
    }

    private async Task<SendResult> SendSlackAsync(
        string webhookUrl, string message, CancellationToken ct)
    {
        // The webhook URL itself is the secret — never log it.
        try
        {
            using HttpClient client = httpFactory.CreateClient(HttpClientName);
            using var content = new StringContent(
                JsonSerializer.Serialize(new { text = message }, PayloadJson),
                Encoding.UTF8, "application/json");
            using HttpResponseMessage res = await client.PostAsync(webhookUrl, content, ct);
            string body = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode && body.Trim() == "ok")
                return new SendResult("slack", "sent",
                    "Đã gửi thật vào kênh Slack — kiểm tra kênh Slack của đội bạn.", null);
            return new SendResult("slack", "failed",
                "Slack từ chối gửi. Webhook URL có thể đã bị xoá/thu hồi hoặc kênh đích " +
                "không còn tồn tại — tạo Incoming Webhook mới rồi dán lại ở mục Kết nối & khoá.",
                Scrub($"HTTP {(int)res.StatusCode}: {body.Trim()}", webhookUrl));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new SendResult("slack", "failed",
                "Không gọi được máy chủ Slack (mạng/timeout). Thông báo đã ghi vào hộp thư đi để gửi lại sau.",
                Scrub(ex.Message, webhookUrl));
        }
    }

    private async Task<SendResult> SendTelegramAsync(
        string botToken, string chatId, string message, CancellationToken ct)
    {
        // Token is in the URL path by Telegram design — never log this URL.
        string url = $"https://api.telegram.org/bot{botToken}/sendMessage";
        try
        {
            using HttpClient client = httpFactory.CreateClient(HttpClientName);
            using var content = new StringContent(
                JsonSerializer.Serialize(new { chat_id = chatId, text = message }, PayloadJson),
                Encoding.UTF8, "application/json");
            using HttpResponseMessage res = await client.PostAsync(url, content, ct);
            string body = await res.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(body);
            if (res.IsSuccessStatusCode &&
                doc.RootElement.TryGetProperty("ok", out JsonElement ok) && ok.GetBoolean())
                return new SendResult("telegram", "sent",
                    "Đã gửi thật qua Telegram — kiểm tra ứng dụng Telegram của người nhận.", null);
            string description = doc.RootElement.TryGetProperty("description", out JsonElement d)
                ? d.GetString() ?? "" : "";
            return new SendResult("telegram", "failed",
                "Telegram từ chối gửi. Kiểm tra lại bot token và Chat ID " +
                "(người nhận phải nhắn /start cho bot trước).",
                Scrub($"HTTP {(int)res.StatusCode}: {description}", botToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new SendResult("telegram", "failed",
                "Không gọi được máy chủ Telegram (mạng/timeout). Thông báo đã ghi vào hộp thư đi để gửi lại sau.",
                Scrub(ex.Message, botToken));
        }
    }

    /// <summary>Zalo send with automatic access-token renewal: refresh first
    /// when the known expiry has passed, otherwise send and — if Zalo rejects
    /// the call — refresh once and retry once.</summary>
    private async Task<SendResult> SendZaloWithRefreshAsync(
        string tenantId, Dictionary<string, string> values, string? accessToken,
        string userId, string message, CancellationToken ct)
    {
        bool canRefresh = values.GetValueOrDefault("refreshToken") is { Length: > 0 } &&
                          values.GetValueOrDefault("appSecret") is { Length: > 0 } &&
                          values.GetValueOrDefault("appId") is { Length: > 0 };
        bool knownExpired = values.GetValueOrDefault("accessTokenExpiresAt") is { Length: > 0 } raw &&
            DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime expiry) &&
            expiry <= DateTime.UtcNow.AddMinutes(5);
        if ((string.IsNullOrEmpty(accessToken) || knownExpired) && canRefresh)
        {
            string? error = await TryRefreshZaloAsync(tenantId, ct);
            if (error is null)
            {
                TenantCredential? cred = await vault.FirstOfTypeAsync(
                    tenantId, CredentialVaultService.TypeZaloOa, ct);
                accessToken = (cred is null ? null : vault.TryGetValues(cred))
                    ?.GetValueOrDefault("accessToken");
            }
            else if (string.IsNullOrEmpty(accessToken))
                return new SendResult("zalo", "failed",
                    "Chưa gửi được qua Zalo OA vì không gia hạn được access token: " + error,
                    null);
        }
        if (string.IsNullOrEmpty(accessToken))
            return new SendResult("zalo", "failed",
                "Khoá Zalo OA đã lưu không giải mã được (Vault__Key của máy chủ đã đổi) — " +
                "hãy nhập lại khoá ở mục Kết nối & khoá.", null);

        SendResult first = await SendZaloAsync(accessToken, userId, message, ct);
        if (first.Status == "sent" || !canRefresh) return first;

        string? refreshError = await TryRefreshZaloAsync(tenantId, ct, force: true);
        if (refreshError is not null)
            return first with
            {
                Message = first.Message + " Hệ thống đã thử tự gia hạn access token " +
                          "nhưng không được: " + refreshError
            };
        TenantCredential? renewed = await vault.FirstOfTypeAsync(
            tenantId, CredentialVaultService.TypeZaloOa, ct);
        string? renewedToken = (renewed is null ? null : vault.TryGetValues(renewed))
            ?.GetValueOrDefault("accessToken");
        if (string.IsNullOrEmpty(renewedToken)) return first;
        SendResult retry = await SendZaloAsync(renewedToken, userId, message, ct);
        return retry.Status == "sent"
            ? retry with
            {
                Message = "Access token Zalo đã hết hạn nên hệ thống tự gia hạn " +
                          "(refresh token mới đã được lưu) và gửi lại thành công — " +
                          "kiểm tra Zalo của người nhận."
            }
            : retry;
    }

    /// <summary>Renew now (e.g. right after saving a trio-only Zalo key at
    /// Kết nối &amp; khoá). Null = renewed (or still valid).</summary>
    public Task<string?> RefreshZaloAccessTokenAsync(string tenantId, CancellationToken ct) =>
        TryRefreshZaloAsync(tenantId, ct);

    /// <summary>Renew the Zalo access token from the stored refresh trio and
    /// persist the rotated pair in the vault. Returns null on success,
    /// otherwise a Vietnamese explanation (secrets scrubbed). Serialized per
    /// process because refresh tokens are single-use.</summary>
    private async Task<string?> TryRefreshZaloAsync(
        string tenantId, CancellationToken ct, bool force = false)
    {
        await ZaloRefreshLock.WaitAsync(ct);
        try
        {
            // Re-read inside the lock: another send may have just rotated.
            TenantCredential? cred = await vault.FirstOfTypeAsync(
                tenantId, CredentialVaultService.TypeZaloOa, ct);
            Dictionary<string, string>? values =
                cred is null ? null : vault.TryGetValues(cred);
            string? refreshToken = values?.GetValueOrDefault("refreshToken");
            string? appSecret = values?.GetValueOrDefault("appSecret");
            string? appId = values?.GetValueOrDefault("appId");
            if (values is null || string.IsNullOrEmpty(refreshToken) ||
                string.IsNullOrEmpty(appSecret) || string.IsNullOrEmpty(appId))
                return "thiếu Refresh token / App ID / Secret Key trong két (hoặc khoá " +
                       "mã hoá của máy chủ đã đổi) nên không gia hạn được.";
            if (!force && values.GetValueOrDefault("accessTokenExpiresAt") is { Length: > 0 } raw &&
                DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out DateTime expiry) &&
                expiry > DateTime.UtcNow.AddMinutes(5) &&
                values.GetValueOrDefault("accessToken") is { Length: > 0 })
                return null; // someone else just renewed; do not burn the token

            using HttpClient client = httpFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "https://oauth.zaloapp.com/v4/oa/access_token");
            request.Headers.Add("secret_key", appSecret);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["app_id"] = appId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            });
            using HttpResponseMessage res = await client.SendAsync(request, ct);
            string body = await res.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            string? newAccess = root.TryGetProperty("access_token", out JsonElement a)
                ? a.GetString() : null;
            if (!res.IsSuccessStatusCode || string.IsNullOrEmpty(newAccess))
            {
                string detail = root.TryGetProperty("error_description", out JsonElement ed)
                    ? ed.GetString() ?? ""
                    : root.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "" : "";
                log.Warn("Zalo token refresh failed for tenant {TenantId}: HTTP {Status} {Detail}",
                    tenantId, (int)res.StatusCode,
                    Scrub(Scrub(detail, refreshToken), appSecret));
                return "Zalo từ chối gia hạn (refresh token có thể đã hết hạn khoảng " +
                       "3 tháng, đã dùng rồi, hoặc App ID/Secret Key chưa khớp). Hãy cấp " +
                       "quyền lại cho OA ở developers.zalo.me, lấy bộ token mới rồi dán " +
                       "lại ở mục Kết nối & khoá.";
            }
            values["accessToken"] = newAccess;
            if (root.TryGetProperty("refresh_token", out JsonElement r) &&
                r.GetString() is { Length: > 0 } newRefresh)
                values["refreshToken"] = newRefresh;
            if (root.TryGetProperty("expires_in", out JsonElement e) &&
                e.ValueKind == JsonValueKind.Number)
                values["accessTokenExpiresAt"] = DateTime.UtcNow
                    .AddSeconds(e.GetDouble()).ToString("o",
                        System.Globalization.CultureInfo.InvariantCulture);
            else values.Remove("accessTokenExpiresAt");
            TenantCredential saved = await vault.UpsertByTypeAsync(
                tenantId, "Zalo OA", CredentialVaultService.TypeZaloOa, values,
                "notify-channels", ct);
            log.Info("Zalo access token refreshed for tenant {TenantId} (hint {Hint})",
                tenantId, "••••" + saved.Last4);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
                                       or JsonException)
        {
            return "không gọi được máy chủ Zalo để gia hạn (mạng/timeout) — thử gửi lại sau.";
        }
        finally
        {
            ZaloRefreshLock.Release();
        }
    }

    private async Task<SendResult> SendZaloAsync(
        string accessToken, string userId, string message, CancellationToken ct)
    {
        // Zalo OA customer-service message API (v3.0). Token goes in a header.
        const string url = "https://openapi.zalo.me/v3.0/oa/message/cs";
        try
        {
            using HttpClient client = httpFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("access_token", accessToken);
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                recipient = new { user_id = userId },
                message = new { text = message }
            }, PayloadJson), Encoding.UTF8, "application/json");
            using HttpResponseMessage res = await client.SendAsync(request, ct);
            string body = await res.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(body);
            int error = doc.RootElement.TryGetProperty("error", out JsonElement e) &&
                        e.ValueKind == JsonValueKind.Number ? e.GetInt32() : -1;
            if (res.IsSuccessStatusCode && error == 0)
                return new SendResult("zalo", "sent",
                    "Đã gửi thật qua Zalo OA — kiểm tra Zalo của người nhận.", null);
            string detail = doc.RootElement.TryGetProperty("message", out JsonElement m)
                ? m.GetString() ?? "" : "";
            return new SendResult("zalo", "failed",
                "Zalo OA từ chối gửi. Access token Zalo hết hạn sau khoảng 1 ngày " +
                "(đã lưu Refresh token + App ID + Secret Key thì hệ thống tự gia hạn) " +
                "và người nhận phải từng nhắn tin cho OA gần đây — kiểm tra lại " +
                "token/User ID ở mục Kết nối & khoá rồi thử lại.",
                Scrub($"HTTP {(int)res.StatusCode}, error {error}: {detail}", accessToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new SendResult("zalo", "failed",
                "Không gọi được máy chủ Zalo (mạng/timeout). Thông báo đã ghi vào hộp thư đi để gửi lại sau.",
                Scrub(ex.Message, accessToken));
        }
    }

    private static string Scrub(string text, string secret) =>
        secret.Length >= 4 ? text.Replace(secret, "•••", StringComparison.Ordinal) : text;

    public static string NormalizeChannel(string channel)
    {
        string c = channel.Trim().ToLowerInvariant();
        if (c == "gmail") c = "email";
        if (!Channels.Contains(c))
            throw new FormatException(
                "Kênh thông báo chưa đúng. Chọn email, slack, telegram hoặc zalo.");
        return c;
    }

    public static string Guide(string channel) => channel switch
    {
        "email" =>
            "Gửi email bằng chính hộp thư Gmail của shop (không cần dịch vụ email riêng). " +
            "Bước 1 — Bật xác minh 2 bước: mở https://myaccount.google.com/security , " +
            "đăng nhập đúng Gmail của shop, vào mục “Xác minh 2 bước” (2-Step Verification) " +
            "và bật theo hướng dẫn (xác nhận bằng điện thoại). Chưa bật bước này thì Google " +
            "không cho tạo mật khẩu ứng dụng. " +
            "Bước 2 — Tạo mật khẩu ứng dụng: mở https://myaccount.google.com/apppasswords , " +
            "đặt tên dễ nhớ (ví dụ “Muonroi Studio”), bấm Tạo. Google hiện mã 16 ký tự " +
            "(4 nhóm cách nhau dấu cách) và chỉ hiện một lần — sao chép ngay. Đây không phải " +
            "mật khẩu đăng nhập Gmail; đừng dán mật khẩu đăng nhập vào đây. " +
            "Bước 3 — Dán vào Muonroi: ở mục Kết nối & khoá này, nhập địa chỉ Gmail của shop " +
            "vào ô “Địa chỉ Gmail gửi đi”, dán mã 16 ký tự vào ô “Mật khẩu ứng dụng”, bấm " +
            "Lưu khoá rồi Gửi thử (email thử gửi về chính hộp thư của shop, kiểm tra cả Spam). " +
            "Lưu ý: đổi mật khẩu Gmail sẽ huỷ mọi mật khẩu ứng dụng — khi đó tạo mã mới và dán lại. " +
            "Gmail công ty (Google Workspace) có thể bị quản trị viên khoá tính năng này; " +
            "nếu không thấy trang mật khẩu ứng dụng, hãy hỏi quản trị viên hoặc dùng Gmail thường của shop.",
        "slack" =>
            "1) Mở https://api.slack.com/apps , đăng nhập workspace Slack của đội bạn, " +
            "bấm Create New App → From scratch, đặt tên (ví dụ “Muonroi thông báo”). " +
            "2) Trong ứng dụng vừa tạo, mở mục Incoming Webhooks và bật Activate Incoming Webhooks. " +
            "3) Bấm Add New Webhook to Workspace, chọn kênh Slack sẽ nhận thông báo (ví dụ #don-hang), bấm Allow. " +
            "4) Slack cấp một địa chỉ dạng https://hooks.slack.com/services/… — sao chép nguyên địa chỉ đó. " +
            "Địa chỉ này chính là khoá bí mật: ai có nó cũng đăng được vào kênh, đừng chia sẻ công khai. " +
            "5) Dán vào ô Slack webhook URL ở mục Kết nối & khoá này, ghi tên kênh để dễ nhớ, " +
            "bấm Lưu khoá rồi Gửi thử. Quy trình chọn kênh Slack sẽ đăng vào đúng kênh đó.",
        "telegram" =>
            "1) Mở Telegram, tìm @BotFather (https://t.me/BotFather), gửi /newbot và đặt tên bot. " +
            "2) BotFather trả về bot token dạng 123456789:AAE… — dán vào ô Bot token. " +
            "3) Mở bot vừa tạo, bấm Start (gửi /start) để bot được phép nhắn cho bạn. " +
            "4) Lấy Chat ID: mở https://api.telegram.org/bot<TOKEN>/getUpdates trên trình duyệt, " +
            "tìm \"chat\":{\"id\":…} — số đó là Chat ID (nhóm thì thêm bot vào nhóm rồi làm tương tự, id nhóm bắt đầu bằng -100). " +
            "5) Dán Chat ID, bấm Lưu khoá rồi Gửi thử. Quy trình chọn kênh Telegram sẽ nhắn tới Chat ID này.",
        _ =>
            "1) Tạo/đăng nhập Zalo Official Account tại https://oa.zalo.me và xác thực OA. " +
            "2) Vào https://developers.zalo.me → tạo ứng dụng, liên kết OA, cấp quyền gửi tin nhắn " +
            "chăm sóc khách hàng, rồi lấy bộ thông tin: Access Token, Refresh Token, App ID và Secret Key của ứng dụng. " +
            "3) Dán cả 4 thứ vào các ô Zalo ở mục Kết nối & khoá này. Access token chỉ sống khoảng 1 ngày, " +
            "nhưng khi đã có Refresh token + App ID + Secret Key, hệ thống tự gia hạn access token khi hết hạn " +
            "và tự lưu refresh token mới (mỗi refresh token chỉ dùng được một lần) — bạn không phải dán lại hằng ngày. " +
            "Giới hạn thật: refresh token hết hạn sau khoảng 3 tháng; nếu shop không gửi Zalo trong thời gian dài hơn thế, " +
            "bạn cần cấp quyền lại cho OA và dán bộ token mới. " +
            "4) Người nhận phải từng nhắn tin/Quan tâm OA và còn trong cửa sổ chăm sóc khách hàng của Zalo; " +
            "lấy User ID của họ trong trang quản trị OA (mục Người dùng / hội thoại). " +
            "5) Dán User ID, bấm Lưu khoá rồi Gửi thử."
    };

    /// <summary>Create the delivery-log table on existing DBs (EnsureCreated
    /// does not add tables; SeedData also ensures it at startup).
    /// Idempotent; provider-aware like SeedData.</summary>
    private async Task EnsureTablesAsync(CancellationToken ct)
    {
        if (_tablesEnsured) return;
        bool postgres = db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
        string id = postgres ? "\"Id\" SERIAL PRIMARY KEY" : "\"Id\" INTEGER PRIMARY KEY AUTOINCREMENT";
        string dt = postgres ? "TIMESTAMP" : "TEXT";
#pragma warning disable EF1002 // internal constant DDL, no user input
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "NotifyDeliveries" (
                {id}, "TenantId" TEXT NOT NULL, "Channel" TEXT NOT NULL,
                "Status" TEXT NOT NULL, "TargetId" TEXT NOT NULL,
                "Message" TEXT NOT NULL, "Detail" TEXT NULL, "CreatedAt" {dt} NOT NULL);
            CREATE INDEX IF NOT EXISTS "IX_NotifyDeliveries_Tenant_Created"
                ON "NotifyDeliveries" ("TenantId", "CreatedAt");
            """, ct);
#pragma warning restore EF1002
        _tablesEnsured = true;
    }
}
