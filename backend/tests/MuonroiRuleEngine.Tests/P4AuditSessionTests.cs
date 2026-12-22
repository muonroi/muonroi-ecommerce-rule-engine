#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P4 nhánh A (blind vòng 5):
///  1. Audit hiện đúng ở trang Nhật ký: GET /api/studio/logs (API trang
///     Nhật ký hệ thống đọc) phải chứa mọi hành động chính — tạo/thu hồi
///     khoá API, lưu/kiểm tra khoá kết nối, gửi email/Slack/Telegram/Zalo
///     thành công + thất bại (kể cả Slack no_team), nâng/hạ gói, chặn
///     quota/gói Pro, xuất bản quy trình — nhãn tiếng Việt, không lộ
///     secret. Trước P4 các dòng này chỉ nằm ở bảng AuditLogs mà trang
///     Nhật ký không đọc (trang chỉ đọc ring buffer bộ nhớ), và
///     lưu/gửi kênh thông báo không ghi audit nào cả.
///  2. Cách ly phiên dùng thử: đăng xuất xoá shop khách + thu hồi token
///     ở server; token/cookie cũ chết (401), lần Dùng thử sau tạo shop
///     mới khác mã. Tài khoản thật đăng xuất cũng thu hồi token cũ.
/// Provider HTTP/SMTP được giả lập ở handler/sender; còn lại là thật.
/// </summary>
public sealed class P4AuditSessionTests(P4AuditSessionTests.Factory factory)
    : IClassFixture<P4AuditSessionTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new WebApplicationFactoryClientOptions { HandleCookies = false });

    public sealed class FakeProviderHandler : HttpMessageHandler
    {
        /// <summary>Slack trả lỗi no_team cho tới khi test bật cờ này.</summary>
        public volatile bool SlackOk;
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            string host = request.RequestUri!.Host;
            if (host == "hooks.slack.com")
                return Task.FromResult(SlackOk
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("ok", Encoding.UTF8, "text/plain") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound)
                        { Content = new StringContent("no_team", Encoding.UTF8, "text/plain") });
            if (host.Contains("telegram"))
                return Task.FromResult(Json("""{"ok":true,"result":{"message_id":1}}"""));
            // Zalo OA send.
            return Task.FromResult(Json("""{"error":0,"message":"Success"}"""));

            static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
            { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    public sealed class FakeGmailSender : IGmailSmtpSender
    {
        public Task SendAsync(string fromEmail, string appPassword, string toEmail,
            string subject, string body, CancellationToken ct) => Task.CompletedTask;
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public FakeProviderHandler Provider { get; } = new();
        private readonly string _dbPath =
            Path.Combine(Path.GetTempPath(), $"muonroi-p4-{Guid.NewGuid():N}.db");
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
            builder.UseSetting("Schedule:Enabled", "false");
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(NotifyChannelService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Provider);
                services.AddSingleton<IGmailSmtpSender>(new FakeGmailSender());
            });
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { File.Delete(_dbPath); } catch { /* best effort */ }
        }
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw,
        HttpResponseHeaders Headers)> SendAsync(
        HttpMethod method, string url, object? body = null, string? token = null,
        string? cookie = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (cookie is not null) req.Headers.Add("Cookie", cookie);
        HttpResponseMessage res = await _client.SendAsync(req);
        string raw = await res.Content.ReadAsStringAsync();
        JsonElement parsed = string.IsNullOrWhiteSpace(raw)
            ? default : JsonDocument.Parse(raw).RootElement.Clone();
        return (res.StatusCode, parsed, raw, res.Headers);
    }

    private async Task<(string Token, string TenantId, string Cookie)> GuestAsync()
    {
        var (status, body, _, headers) = await SendAsync(
            HttpMethod.Post, "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        string setCookie = headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith("muonroi_session="));
        string cookie = setCookie.Split(';')[0];
        return (body.GetProperty("token").GetString()!,
            body.GetProperty("user").GetProperty("tenantId").GetString()!,
            cookie);
    }

    private async Task<JsonElement> LogsAsync(string token, string query = "take=200")
    {
        var (status, body, _, _) = await SendAsync(
            HttpMethod.Get, $"/api/studio/logs?{query}", token: token);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    private static List<JsonElement> AuditEntries(JsonElement logs) =>
        logs.GetProperty("entries").EnumerateArray()
            .Where(e => e.GetProperty("source").GetString() == "audit")
            .ToList();

    private static bool HasAction(List<JsonElement> entries, string action,
        string? messageContains = null) =>
        entries.Any(e => e.GetProperty("action").GetString() == action &&
            (messageContains is null ||
             (e.GetProperty("message").GetString() ?? "")
                .Contains(messageContains, StringComparison.OrdinalIgnoreCase)));

    [Fact]
    public async Task NhatKy_ShowsFullAuditTrail_VietnameseLabels_NoSecrets()
    {
        factory.Provider.SlackOk = false;
        var (token, tenantId, _) = await GuestAsync();

        // Free: tạo khoá API bị chặn gói Pro -> audit plan.gate_blocked.
        var (gateStatus, _, _, _) = await SendAsync(HttpMethod.Post,
            "/api/api-keys", new { name = "Khoá P4" }, token);
        Assert.Equal(HttpStatusCode.Forbidden, gateStatus);

        // Nâng Pro (giả lập).
        var (upStatus, _, _, _) = await SendAsync(HttpMethod.Post,
            "/api/billing/change-plan", new { plan = "Pro" }, token);
        Assert.Equal(HttpStatusCode.OK, upStatus);

        // Tạo + thu hồi khoá API.
        var (keyStatus, keyBody, _, _) = await SendAsync(HttpMethod.Post,
            "/api/api-keys", new { name = "Khoá P4" }, token);
        Assert.Equal(HttpStatusCode.Created, keyStatus);
        string rawApiKey = keyBody.GetProperty("apiKey").GetString()!;
        int keyId = keyBody.GetProperty("id").GetInt32();
        var (revokeStatus, _, _, _) = await SendAsync(HttpMethod.Delete,
            $"/api/api-keys/{keyId}", token: token);
        Assert.Equal(HttpStatusCode.OK, revokeStatus);

        // Lưu khoá Slack rồi gửi: lần 1 Slack trả no_team (thất bại),
        // lần 2 thành công. Cả hai phải có trong Nhật ký.
        const string slackSecret = "https://hooks.slack.com/services/T1/B1/slacksecret1234";
        var (slackSave, _, _, _) = await SendAsync(HttpMethod.Put,
            "/api/notify-channels/slack",
            new { secret = slackSecret, targetId = "#don-hang" }, token);
        Assert.Equal(HttpStatusCode.OK, slackSave);
        var (slackFail, slackFailBody, _, _) = await SendAsync(HttpMethod.Post,
            "/api/notify-channels/slack/send", new { message = "Đơn mới P4" }, token);
        Assert.Equal(HttpStatusCode.OK, slackFail);
        Assert.Equal("failed", slackFailBody.GetProperty("status").GetString());
        factory.Provider.SlackOk = true;
        var (_, slackOkBody, _, _) = await SendAsync(HttpMethod.Post,
            "/api/notify-channels/slack/send", new { message = "Đơn mới P4" }, token);
        Assert.Equal("sent", slackOkBody.GetProperty("status").GetString());

        // Email (Gmail app password) lưu + gửi thành công.
        var (mailSave, _, _, _) = await SendAsync(HttpMethod.Put,
            "/api/notify-channels/email",
            new { secret = "abcd efgh ijkl mnop", targetId = "shop-p4@gmail.com" }, token);
        Assert.Equal(HttpStatusCode.OK, mailSave);
        var (_, mailSend, _, _) = await SendAsync(HttpMethod.Post,
            "/api/notify-channels/email/send",
            new { message = "Đơn mới P4", targetId = "khach@example.com" }, token);
        Assert.Equal("sent", mailSend.GetProperty("status").GetString());

        // Telegram lưu + gửi thành công.
        const string telegramSecret = "123456789:AAE-telegram-secret-7777";
        var (tgSave, _, _, _) = await SendAsync(HttpMethod.Put,
            "/api/notify-channels/telegram",
            new { secret = telegramSecret, targetId = "998877" }, token);
        Assert.Equal(HttpStatusCode.OK, tgSave);
        var (_, tgSend, _, _) = await SendAsync(HttpMethod.Post,
            "/api/notify-channels/telegram/send", new { message = "Đơn mới P4" }, token);
        Assert.Equal("sent", tgSend.GetProperty("status").GetString());

        // Zalo OA lưu + gửi thành công.
        const string zaloSecret = "zalo-access-secret-5555";
        var (zaloSave, _, _, _) = await SendAsync(HttpMethod.Put,
            "/api/notify-channels/zalo",
            new { secret = zaloSecret, targetId = "zalo-user-1" }, token);
        Assert.Equal(HttpStatusCode.OK, zaloSave);
        var (_, zaloSend, _, _) = await SendAsync(HttpMethod.Post,
            "/api/notify-channels/zalo/send", new { message = "Đơn mới P4" }, token);
        Assert.Equal("sent", zaloSend.GetProperty("status").GetString());

        // Khoá kết nối http-header: tạo + kiểm tra (định dạng).
        const string headerSecret = "header-secret-value-wxyz";
        var (credStatus, credBody, _, _) = await SendAsync(HttpMethod.Post,
            "/api/studio/credentials",
            new
            {
                name = "Khoá đối tác P4", type = "http-header",
                values = new { headerName = "X-Api-Key", headerValue = headerSecret }
            }, token);
        Assert.Equal(HttpStatusCode.Created, credStatus);
        int credId = credBody.GetProperty("id").GetInt32();
        var (testStatus, _, _, _) = await SendAsync(HttpMethod.Post,
            $"/api/studio/credentials/{credId}/test", new { }, token);
        Assert.Equal(HttpStatusCode.OK, testStatus);

        // Xuất bản quy trình.
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        JsonElement crudGraph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "crud")
            .GetProperty("graph").Clone();
        string wfName = "Quy trình P4 " + Guid.NewGuid().ToString("N")[..8];
        var (pubStatus, _, _, _) = await SendAsync(HttpMethod.Post,
            "/api/studio/workflows",
            new { tenantId, name = wfName, status = "published", graph = crudGraph },
            token);
        Assert.Equal(HttpStatusCode.Created, pubStatus);

        // Hạ về Miễn phí rồi tạo quy trình tới khi chạm quota -> chặn.
        var (downStatus, _, _, _) = await SendAsync(HttpMethod.Post,
            "/api/billing/change-plan", new { plan = "Free" }, token);
        Assert.Equal(HttpStatusCode.OK, downStatus);
        HttpStatusCode? blocked = null;
        for (int i = 0; i < 10 && blocked is null; i++)
        {
            var (st, _, _, _) = await SendAsync(HttpMethod.Post,
                "/api/studio/workflows",
                new
                {
                    tenantId,
                    name = "Quota P4 " + Guid.NewGuid().ToString("N")[..8],
                    status = "draft",
                    graph = crudGraph
                }, token);
            if (st == HttpStatusCode.Forbidden) blocked = st;
            else Assert.Equal(HttpStatusCode.Created, st);
        }
        Assert.Equal(HttpStatusCode.Forbidden, blocked);

        // ── Trang Nhật ký (GET /api/studio/logs) phải hiện đủ ──
        JsonElement logs = await LogsAsync(token);
        List<JsonElement> audit = AuditEntries(logs);
        Assert.True(HasAction(audit, "demo.session.create"), "thiếu tạo phiên dùng thử");
        Assert.True(HasAction(audit, "plan.gate_blocked"), "thiếu chặn gói Pro");
        Assert.True(HasAction(audit, "billing.change_plan", "Nâng gói"), "thiếu nâng gói");
        Assert.True(HasAction(audit, "billing.change_plan", "Hạ gói"), "thiếu hạ gói");
        Assert.True(HasAction(audit, "apikey.create", "Khoá P4"), "thiếu tạo khoá API");
        Assert.True(HasAction(audit, "apikey.revoke", "Khoá P4"), "thiếu thu hồi khoá API");
        Assert.True(HasAction(audit, "credential.save", "Slack"), "thiếu lưu khoá Slack");
        Assert.True(HasAction(audit, "credential.save", "Gmail"), "thiếu lưu khoá Gmail");
        Assert.True(HasAction(audit, "credential.save", "Telegram"), "thiếu lưu khoá Telegram");
        Assert.True(HasAction(audit, "credential.save", "Zalo"), "thiếu lưu khoá Zalo");
        Assert.True(HasAction(audit, "credential.create", "Khoá đối tác P4"),
            "thiếu tạo khoá kết nối");
        Assert.True(HasAction(audit, "credential.test", "Khoá đối tác P4"),
            "thiếu kiểm tra khoá kết nối");
        Assert.True(HasAction(audit, "notify.failed", "no_team"),
            "thiếu gửi Slack thất bại no_team");
        Assert.True(HasAction(audit, "notify.sent", "Slack"), "thiếu gửi Slack thành công");
        Assert.True(HasAction(audit, "notify.sent", "Gmail"), "thiếu gửi email thành công");
        Assert.True(HasAction(audit, "notify.sent", "Telegram"),
            "thiếu gửi Telegram thành công");
        Assert.True(HasAction(audit, "notify.sent", "Zalo"), "thiếu gửi Zalo thành công");
        Assert.True(HasAction(audit, "workflow.publish", wfName),
            "thiếu xuất bản quy trình");
        Assert.True(HasAction(audit, "quota.blocked"), "thiếu chặn quota");

        // Nhãn tiếng Việt + mức Warning cho dòng bị chặn/thất bại.
        Assert.All(audit, e =>
            Assert.False(string.IsNullOrWhiteSpace(
                e.GetProperty("actionLabelVi").GetString())));
        Assert.Contains(audit, e =>
            e.GetProperty("action").GetString() == "notify.failed" &&
            e.GetProperty("level").GetString() == "Warning" &&
            e.GetProperty("actionLabelVi").GetString() == "Gửi thông báo thất bại");
        Assert.Contains(audit, e =>
            e.GetProperty("action").GetString() == "quota.blocked" &&
            e.GetProperty("level").GetString() == "Warning");

        // Không secret nào lọt vào Nhật ký (chỉ tên/last4).
        string logsRaw = logs.GetRawText();
        foreach (string secret in new[]
                 {
                     rawApiKey, slackSecret, "slacksecret1234",
                     "abcdefghijklmnop", telegramSecret, zaloSecret, headerSecret
                 })
            Assert.DoesNotContain(secret, logsRaw);
        Assert.Contains("••••1234", logsRaw); // last4 Slack được phép hiện

        // Tìm kiếm theo nhãn tiếng Việt + lọc mức Warning hoạt động.
        JsonElement byLabel = await LogsAsync(token,
            "take=50&q=" + Uri.EscapeDataString("gửi thông báo thất bại"));
        Assert.True(HasAction(AuditEntries(byLabel), "notify.failed", "no_team"));
        JsonElement warnings = await LogsAsync(token, "take=200&level=Warning");
        Assert.All(warnings.GetProperty("entries").EnumerateArray(), e =>
            Assert.Equal("Warning", e.GetProperty("level").GetString()));
        Assert.True(HasAction(AuditEntries(warnings), "quota.blocked"));

        // Cách ly tenant: khách khác không thấy audit của shop này.
        var (otherToken, _, _) = await GuestAsync();
        JsonElement otherLogs = await LogsAsync(otherToken,
            "take=50&q=" + Uri.EscapeDataString(wfName));
        Assert.Equal(0, otherLogs.GetProperty("count").GetInt32());

        // Nhật ký quản trị cũng có nhãn tiếng Việt.
        var (adminStatus, adminAudit, _, _) = await SendAsync(HttpMethod.Get,
            "/api/admin/audit?take=50&q=notify.failed", token: token);
        Assert.Equal(HttpStatusCode.OK, adminStatus);
        Assert.Contains(adminAudit.EnumerateArray(), e =>
            e.GetProperty("actionLabelVi").GetString() == "Gửi thông báo thất bại");
    }

    [Fact]
    public async Task GuestLogout_DeletesShop_OldTokenAndCookieDead_NextGuestNewShop()
    {
        var (token1, tenant1, cookie1) = await GuestAsync();

        // Phiên sống: /me bằng token và bằng cookie đều được.
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", token: token1)).Status);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", cookie: cookie1)).Status);

        // Đăng xuất kèm cả Bearer + cookie như trình duyệt thật.
        var (logoutStatus, logoutBody, _, logoutHeaders) = await SendAsync(
            HttpMethod.Post, "/api/auth/logout", new { }, token1, cookie1);
        Assert.Equal(HttpStatusCode.OK, logoutStatus);
        Assert.True(logoutBody.GetProperty("guestSessionDeleted").GetBoolean());
        string clearCookie = logoutHeaders.GetValues("Set-Cookie")
            .First(c => c.StartsWith("muonroi_session="));
        Assert.Contains("expires=", clearCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", clearCookie, StringComparison.OrdinalIgnoreCase);

        // Token cũ + cookie cũ đều chết ở server (landing không hồi sinh).
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", token: token1)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", cookie: cookie1)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Get, "/api/studio/logs?take=5",
                token: token1)).Status);

        // Dùng thử lần sau: shop mới khác mã, phiên mới sống.
        var (token2, tenant2, _) = await GuestAsync();
        Assert.NotEqual(tenant1, tenant2);
        var (meStatus, meBody, _, _) = await SendAsync(
            HttpMethod.Get, "/api/auth/me", token: token2);
        Assert.Equal(HttpStatusCode.OK, meStatus);
        Assert.Equal(tenant2,
            meBody.GetProperty("user").GetProperty("tenantId").GetString());

        // Đăng xuất lần hai (đã chết) vẫn 200 — idempotent.
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Post, "/api/auth/logout",
                new { }, token1, cookie1)).Status);
    }

    [Fact]
    public async Task RegularUserLogout_RevokesOldToken_ReloginWorks()
    {
        var (loginStatus, loginBody, _, _) = await SendAsync(HttpMethod.Post,
            "/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        Assert.Equal(HttpStatusCode.OK, loginStatus);
        string token = loginBody.GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", token: token)).Status);

        var (logoutStatus, logoutBody, _, _) = await SendAsync(
            HttpMethod.Post, "/api/auth/logout", new { }, token);
        Assert.Equal(HttpStatusCode.OK, logoutStatus);
        Assert.False(logoutBody.GetProperty("guestSessionDeleted").GetBoolean());

        // Token giữ lại (shell storage) không dùng được nữa.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", token: token)).Status);

        // Đăng nhập lại cấp token mới dùng bình thường.
        var (reloginStatus, reloginBody, _, _) = await SendAsync(HttpMethod.Post,
            "/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        Assert.Equal(HttpStatusCode.OK, reloginStatus);
        string newToken = reloginBody.GetProperty("token").GetString()!;
        Assert.NotEqual(token, newToken);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", token: newToken)).Status);
    }
}
