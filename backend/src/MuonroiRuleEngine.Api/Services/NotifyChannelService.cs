using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Zalo OA / Telegram notification channels (P1), integrated into the
/// existing tenant credentials vault: secrets are stored as
/// TenantCredential rows of type telegram-bot / zalo-oa, AES-256-GCM
/// encrypted by VaultCrypto (Vault__Key) via CredentialVaultService — the
/// same vault as http-header/smtp/slack-webhook, not a second one. Values:
/// { botToken|accessToken, targetId }. Secrets are never returned, logged,
/// or put in run history: the Telegram token travels in the request URL
/// path, so URLs are never logged and provider error text is scrubbed.
/// Without a credential the message is recorded in the outbox only and the
/// result says so — nothing pretends to have been sent.
/// </summary>
public sealed class NotifyChannelService(
    AppDbContext db, CredentialVaultService vault, IHttpClientFactory httpFactory,
    Muonroi.Logging.Abstractions.IMLog<NotifyChannelService> log)
{
    public const string HttpClientName = "notify-channels";
    public static readonly string[] Channels = ["telegram", "zalo"];

    public sealed record ChannelStatus(
        string Channel, bool Configured, string? SecretHint, string? TargetId,
        DateTime? UpdatedAt, string Guide);
    public sealed record SendResult(
        string Channel, string Status, string Message, string? Detail);

    private bool _tablesEnsured;

    public static string VaultType(string channel) => channel == "telegram"
        ? CredentialVaultService.TypeTelegramBot : CredentialVaultService.TypeZaloOa;

    // ── Vault (existing CredentialVaultService) ─────────────────────────────

    public async Task<IReadOnlyList<ChannelStatus>> StatusAsync(string tenantId, CancellationToken ct)
    {
        await EnsureTablesAsync(ct);
        var result = new List<ChannelStatus>();
        foreach (string ch in Channels)
        {
            TenantCredential? c = await vault.FirstOfTypeAsync(tenantId, VaultType(ch), ct);
            Dictionary<string, string>? values = c is null ? null : vault.TryGetValues(c);
            result.Add(new ChannelStatus(ch, c is not null,
                c is null ? null : "••••" + c.Last4,
                values?.GetValueOrDefault("targetId"), c?.CreatedAt, Guide(ch)));
        }
        return result;
    }

    public async Task<ChannelStatus> SaveCredentialAsync(
        string tenantId, string channel, string secret, string targetId, CancellationToken ct)
    {
        channel = NormalizeChannel(channel);
        secret = secret.Trim();
        targetId = targetId.Trim();
        string type = VaultType(channel);
        var input = new Dictionary<string, string?>
        {
            [channel == "telegram" ? "botToken" : "accessToken"] = secret,
            ["targetId"] = targetId
        };
        string? error = CredentialVaultService.ValidateValues(type, input,
            out Dictionary<string, string> values);
        if (error is not null) throw new FormatException(error);
        await EnsureTablesAsync(ct);
        TenantCredential saved = await vault.UpsertByTypeAsync(
            tenantId, channel == "telegram" ? "Telegram" : "Zalo OA", type, values,
            "notify-channels", ct);
        log.Info("Notify credential saved for tenant {TenantId} channel {Channel} (hint {Hint})",
            tenantId, channel, "••••" + saved.Last4);
        return new ChannelStatus(channel, true, "••••" + saved.Last4, targetId,
            saved.CreatedAt, Guide(channel));
    }

    public async Task<bool> DeleteCredentialAsync(string tenantId, string channel, CancellationToken ct)
    {
        channel = NormalizeChannel(channel);
        TenantCredential? existing = await vault.FirstOfTypeAsync(tenantId, VaultType(channel), ct);
        return existing is not null && await vault.DeleteAsync(tenantId, existing.Id, ct);
    }

    // ── Send ─────────────────────────────────────────────────────────────────

    /// <summary>Send for real when a credential exists; otherwise outbox-only.
    /// Always records a NotifyDelivery + an outbox entry (no secret inside).</summary>
    public async Task<SendResult> SendAsync(
        string tenantId, string channel, string message, string? targetOverride,
        CancellationToken ct)
    {
        channel = NormalizeChannel(channel);
        message = message.Trim();
        if (message.Length == 0)
            throw new FormatException("Nội dung thông báo đang trống.");
        if (message.Length > 4000) message = message[..4000];
        await EnsureTablesAsync(ct);
        TenantCredential? cred = await vault.FirstOfTypeAsync(tenantId, VaultType(channel), ct);
        Dictionary<string, string>? values = cred is null ? null : vault.TryGetValues(cred);
        string label = channel == "telegram" ? "Telegram" : "Zalo OA";
        string target = string.IsNullOrWhiteSpace(targetOverride)
            ? values?.GetValueOrDefault("targetId") ?? "" : targetOverride.Trim();

        SendResult result;
        string? secret = values?.GetValueOrDefault(
            channel == "telegram" ? "botToken" : "accessToken");
        if (cred is null || secret is null || target.Length == 0)
        {
            string why = cred is null
                ? $"Chưa cấu hình khoá {label} cho shop này"
                : secret is null
                    ? $"Khoá {label} đã lưu không giải mã được (Vault__Key của máy chủ đã đổi) — hãy nhập lại khoá"
                    : $"Chưa có người nhận {label}";
            result = new SendResult(channel, "outbox",
                $"{why} nên thông báo chỉ được ghi vào hộp thư đi, chưa gửi thật. " +
                "Mở mục Kênh thông báo để cấu hình khoá rồi gửi thử lại.", null);
        }
        else
        {
            result = channel == "telegram"
                ? await SendTelegramAsync(secret, target, message, ct)
                : await SendZaloAsync(secret, target, message, ct);
        }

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

    private async Task<SendResult> SendTelegramAsync(
        string botToken, string chatId, string message, CancellationToken ct)
    {
        // Token is in the URL path by Telegram design — never log this URL.
        string url = $"https://api.telegram.org/bot{botToken}/sendMessage";
        try
        {
            using HttpClient client = httpFactory.CreateClient(HttpClientName);
            using var content = new StringContent(
                JsonSerializer.Serialize(new { chat_id = chatId, text = message }),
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
            }), Encoding.UTF8, "application/json");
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
                "Zalo OA từ chối gửi. Access token Zalo hết hạn sau khoảng 1 giờ " +
                "(cần refresh token để gia hạn) và người nhận phải từng nhắn tin cho OA — " +
                "kiểm tra lại token/User ID rồi thử lại.",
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
        if (!Channels.Contains(c))
            throw new FormatException("Kênh thông báo chưa đúng. Chọn telegram hoặc zalo.");
        return c;
    }

    public static string Guide(string channel) => channel == "telegram"
        ? "1) Mở Telegram, tìm @BotFather, gửi /newbot và đặt tên bot. " +
          "2) BotFather trả về bot token dạng 123456789:AAE… — dán vào ô Bot token. " +
          "3) Mở bot vừa tạo, bấm Start (gửi /start) để bot được phép nhắn cho bạn. " +
          "4) Lấy Chat ID: mở https://api.telegram.org/bot<TOKEN>/getUpdates trên trình duyệt, " +
          "tìm \"chat\":{\"id\":…} — số đó là Chat ID (nhóm thì thêm bot vào nhóm rồi làm tương tự, id nhóm bắt đầu bằng -100). " +
          "5) Dán Chat ID, bấm Lưu khoá rồi Gửi thử."
        : "1) Tạo/đăng nhập Zalo Official Account tại oa.zalo.me và xác thực OA. " +
          "2) Vào developers.zalo.me → tạo ứng dụng, liên kết OA, lấy Access Token của OA " +
          "(mục OA API / quyền gửi tin nhắn chăm sóc khách hàng). Lưu ý: access token hết hạn sau khoảng 1 giờ, " +
          "cần dùng refresh token để gia hạn định kỳ. " +
          "3) Người nhận phải từng nhắn tin/Quan tâm OA; lấy User ID của họ trong trang quản trị OA " +
          "(mục Người dùng / hội thoại) hoặc qua API danh sách người theo dõi. " +
          "4) Dán Access Token + User ID, bấm Lưu khoá rồi Gửi thử.";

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
