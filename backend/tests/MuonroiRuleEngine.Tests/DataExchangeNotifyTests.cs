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

/// <summary>P1/P2: Excel/CSV import-export + notification channels
/// (Email/Gmail, Slack, Telegram, Zalo with auto-refresh).
/// Provider HTTP/SMTP calls are faked at the handler/sender level;
/// everything else (auth, tenant pinning, vault encryption, token
/// rotation persistence, outbox honesty) is real.</summary>
public sealed class DataExchangeNotifyTests(DataExchangeNotifyTests.Factory factory)
    : IClassFixture<DataExchangeNotifyTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    public sealed class FakeProviderHandler : HttpMessageHandler
    {
        public List<(string Host, string? AccessTokenHeader, string Body)> Calls = [];
        public List<(string Host, string? SecretKeyHeader, string Body)> OAuthCalls = [];
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            string? token = request.Headers.TryGetValues("access_token", out var v) ? v.First() : null;
            string host = request.RequestUri!.Host;
            lock (Calls) Calls.Add((host, token, body));
            if (host == "oauth.zaloapp.com")
            {
                string? secretKey = request.Headers.TryGetValues("secret_key", out var sk)
                    ? sk.First() : null;
                lock (OAuthCalls) OAuthCalls.Add((host, secretKey, body));
                return Json("""{"access_token":"zalo-access-moi-9999","refresh_token":"zalo-refresh-moi-8888","expires_in":90000}""");
            }
            if (host == "hooks.slack.com")
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("ok", Encoding.UTF8, "text/plain") };
            if (host.Contains("telegram"))
                return Json("""{"ok":true,"result":{"message_id":1}}""");
            // Zalo OA send: the "expired" token is rejected, any other works.
            return token == "zalo-access-cu-1111"
                ? Json("""{"error":-216,"message":"Access token expired"}""")
                : Json("""{"error":0,"message":"Success"}""");

            static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
            { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    public sealed class FakeGmailSender : IGmailSmtpSender
    {
        public List<(string From, string AppPassword, string To, string Body)> Sent = [];
        public Task SendAsync(string fromEmail, string appPassword, string toEmail,
            string subject, string body, CancellationToken ct)
        {
            lock (Sent) Sent.Add((fromEmail, appPassword, toEmail, body));
            return Task.CompletedTask;
        }
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public FakeProviderHandler Provider { get; } = new();
        public FakeGmailSender Gmail { get; } = new();
        private readonly string _dbPath =
            Path.Combine(Path.GetTempPath(), $"muonroi-test-{Guid.NewGuid():N}.db");
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
            builder.UseSetting("Schedule:Enabled", "false");
            builder.UseSetting("Credentials:EncryptionKey", "test-vault-key-0123456789abcdef");
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(NotifyChannelService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Provider);
                services.AddSingleton<IGmailSmtpSender>(Gmail);
            });
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { File.Delete(_dbPath); } catch { /* best effort */ }
        }
    }

    private async Task<HttpRequestMessage> AuthedAsync(HttpMethod method, string url)
    {
        HttpResponseMessage login = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        JsonElement body = await login.Content.ReadFromJsonAsync<JsonElement>();
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return req;
    }

    /// <summary>Connection keys are a Pro-plan feature (public pricing);
    /// simulated upgrade so credential saves are allowed in tests.</summary>
    private async Task UpgradeToProAsync()
    {
        using HttpRequestMessage upgrade = await AuthedAsync(HttpMethod.Post, "/api/billing/change-plan");
        upgrade.Content = JsonContent.Create(new { plan = "Pro" });
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(upgrade)).StatusCode);
    }

    private async Task<JsonElement> ImportAsync(string entity, byte[] bytes, string fileName)
    {
        using HttpRequestMessage req = await AuthedAsync(HttpMethod.Post, $"/api/data/{entity}/import");
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", fileName);
        req.Content = form;
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task ImportCsv_Products_PartialSuccess_RowErrorsVietnamese_AndDedupeBySku()
    {
        string csv = "Tên sản phẩm,SKU,Giá,Tồn kho,Danh mục\n" +
                     "Áo thun P1,AO-P1,199.000,50,fashion\n" +
                     ",AO-P2,100000,5,general\n" +
                     "Quần jean P1,AO-P3,-5000,5,fashion\n" +
                     "Mũ P1,AO-P4,abc,5,general\n";
        JsonElement r = await ImportAsync("products", Encoding.UTF8.GetBytes(csv), "sp.csv");
        Assert.Equal(4, r.GetProperty("totalRows").GetInt32());
        Assert.Equal(1, r.GetProperty("created").GetInt32());
        Assert.Equal(3, r.GetProperty("failed").GetInt32());
        var errors = r.GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal(3, errors[0].GetProperty("row").GetInt32());
        Assert.Contains("Thiếu tên sản phẩm", errors[0].GetProperty("message").GetString());
        Assert.Contains("không được âm", errors[1].GetProperty("message").GetString());
        Assert.Contains("không phải số", errors[2].GetProperty("message").GetString());

        // Re-import same SKU with a new price → update, not duplicate.
        string csv2 = "name,sku,price,stock,category\nÁo thun P1 mới,AO-P1,179000,40,thời trang\n";
        JsonElement r2 = await ImportAsync("products", Encoding.UTF8.GetBytes(csv2), "sp2.csv");
        Assert.Equal(0, r2.GetProperty("created").GetInt32());
        Assert.Equal(1, r2.GetProperty("updated").GetInt32());
    }

    [Fact]
    public async Task ImportXlsx_Customers_SemicolonCsv_AndTemplateRoundTrip()
    {
        byte[] xlsx = TabularData.WriteXlsx("customers",
            ["Tên khách", "Email", "Hạng", "Tổng đã chi", "Ngày từ đơn cuối"],
            [["Khách P1", "p1@example.com", "gold", "1500000", "10"],
             ["Khách lỗi", "khong-phai-email", "vip", "0", "0"]]);
        JsonElement r = await ImportAsync("customers", xlsx, "kh.xlsx");
        Assert.Equal(1, r.GetProperty("created").GetInt32());
        Assert.Equal(1, r.GetProperty("failed").GetInt32());
        Assert.Contains("chưa đúng định dạng",
            r.GetProperty("errors")[0].GetProperty("message").GetString());

        // Vietnamese Excel semicolon CSV.
        string csv = "Tên khách;Email;Hạng;Tổng đã chi;Ngày từ đơn cuối\nKhách P2;p2@example.com;bạc;2.500.000;5\n";
        JsonElement r2 = await ImportAsync("customers", Encoding.UTF8.GetBytes(csv), "kh.csv");
        Assert.Equal(1, r2.GetProperty("created").GetInt32());

        // Template download parses back through the importer.
        using HttpRequestMessage req = await AuthedAsync(HttpMethod.Get, "/api/data/products/template?format=xlsx");
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        byte[] template = await res.Content.ReadAsByteArrayAsync();
        JsonElement r3 = await ImportAsync("products", template, "mau.xlsx");
        Assert.Equal(0, r3.GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task ExportCsv_HasBomAndImportedRows_AnonymousAndCrossTenantRefused()
    {
        await ImportAsync("products",
            Encoding.UTF8.GetBytes("name,sku,price,stock,category\nGiày P1,GIAY-P1,499000,9,fashion\n"),
            "sp.csv");
        using HttpRequestMessage req = await AuthedAsync(HttpMethod.Get, "/api/data/products/export");
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        byte[] bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.Equal(0xEF, bytes[0]); // UTF-8 BOM for Excel
        Assert.Contains("Giày P1", Encoding.UTF8.GetString(bytes));

        // Anonymous: refused (fresh client — _client carries the login
        // session cookie, so reusing it would not be anonymous at all).
        using HttpClient anonClient = factory.CreateClient(
            new WebApplicationFactoryClientOptions { HandleCookies = false });
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonClient.GetAsync("/api/data/products/export")).StatusCode);
        using HttpRequestMessage cross = await AuthedAsync(
            HttpMethod.Get, "/api/data/products/export?tenantId=shop-khac");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(cross)).StatusCode);
    }

    [Fact]
    public async Task Import_OversizeAndWrongExtension_Refused()
    {
        using HttpRequestMessage req = await AuthedAsync(HttpMethod.Post, "/api/data/products/import");
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(new byte[DataExchangeService.MaxFileBytes + 1]), "file", "big.csv");
        req.Content = form;
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("quá lớn", await res.Content.ReadAsStringAsync());

        using HttpRequestMessage req2 = await AuthedAsync(HttpMethod.Post, "/api/data/products/import");
        var form2 = new MultipartFormDataContent();
        form2.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("x")), "file", "sp.xls");
        req2.Content = form2;
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(req2)).StatusCode);
    }

    [Fact]
    public async Task Notify_NoCredential_OutboxHonest_ThenRealSendWithVaultSecretNeverReturned()
    {
        // Clean slate (shared class DB; another test may have saved a
        // Telegram key first): no credential → outbox, said plainly.
        for (int i = 0; i < 5; i++)
        {
            using HttpRequestMessage del = await AuthedAsync(
                HttpMethod.Delete, "/api/notify-channels/telegram");
            JsonElement d = await (await _client.SendAsync(del))
                .Content.ReadFromJsonAsync<JsonElement>();
            if (!d.GetProperty("removed").GetBoolean()) break;
        }
        int callsBefore = factory.Provider.Calls.Count;
        using HttpRequestMessage send1 = await AuthedAsync(HttpMethod.Post, "/api/notify-channels/telegram/send");
        send1.Content = JsonContent.Create(new { message = "Đơn mới P1" });
        JsonElement r1 = await (await _client.SendAsync(send1)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("outbox", r1.GetProperty("status").GetString());
        Assert.Contains("chưa gửi thật", r1.GetProperty("message").GetString());
        Assert.Equal(callsBefore, factory.Provider.Calls.Count);

        // Khoá kết nối thuộc gói Pro theo bảng giá: nâng cấp giả lập trước.
        using HttpRequestMessage upgrade = await AuthedAsync(HttpMethod.Post, "/api/billing/change-plan");
        upgrade.Content = JsonContent.Create(new { plan = "Pro" });
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(upgrade)).StatusCode);

        // Save credential → response carries only the masked hint.
        const string secret = "123456789:AAE-test-secret-token-xyz9";
        using HttpRequestMessage save = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/telegram");
        save.Content = JsonContent.Create(new { secret, targetId = "424242" });
        HttpResponseMessage saveRes = await _client.SendAsync(save);
        string saveBody = await saveRes.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, saveRes.StatusCode);
        Assert.DoesNotContain(secret, saveBody);
        Assert.Contains("••••xyz9", saveBody);

        using HttpRequestMessage status = await AuthedAsync(HttpMethod.Get, "/api/notify-channels");
        string statusBody = await (await _client.SendAsync(status)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, statusBody);
        Assert.Contains("BotFather", statusBody); // step-by-step guide present

        // Send now → real provider call, status sent, secret not in response/deliveries.
        using HttpRequestMessage send2 = await AuthedAsync(HttpMethod.Post, "/api/notify-channels/telegram/send");
        send2.Content = JsonContent.Create(new { message = "Đơn mới P1 (thật)" });
        HttpResponseMessage sendRes = await _client.SendAsync(send2);
        string sendBody = await sendRes.Content.ReadAsStringAsync();
        Assert.Contains("\"sent\"", sendBody);
        Assert.DoesNotContain(secret, sendBody);
        Assert.Contains(factory.Provider.Calls, c => c.Host.Contains("telegram"));

        using HttpRequestMessage deliveries = await AuthedAsync(HttpMethod.Get, "/api/notify-channels/deliveries");
        string deliveriesBody = await (await _client.SendAsync(deliveries)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, deliveriesBody);
        Assert.Contains("sent", deliveriesBody);

        // Zalo: token travels in access_token header to openapi.zalo.me.
        using HttpRequestMessage saveZ = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/zalo");
        saveZ.Content = JsonContent.Create(new { secret = "zalo-oa-token-abcdef1234", targetId = "998877" });
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(saveZ)).StatusCode);
        using HttpRequestMessage sendZ = await AuthedAsync(HttpMethod.Post, "/api/notify-channels/zalo/send");
        sendZ.Content = JsonContent.Create(new { message = "Xin chào từ Muonroi" });
        JsonElement rz = await (await _client.SendAsync(sendZ)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sent", rz.GetProperty("status").GetString());
        Assert.Contains(factory.Provider.Calls,
            c => c.Host == "openapi.zalo.me" && c.AccessTokenHeader == "zalo-oa-token-abcdef1234");
    }

    [Fact]
    public async Task ImportCsv_Orders_PartialSuccess_VietnameseStatus_DedupeByCode()
    {
        string csv = "Mã đơn,Khách hàng,Tổng tiền,Số lượng,Trạng thái\n" +
                     "DH-P2-001,Nguyễn Văn A,540.000,2,đã thanh toán\n" +
                     "DH-P2-002,,100000,1,new\n" +
                     "DH-P2-003,Trần B,-5000,1,paid\n" +
                     "DH-P2-004,Lê C,200000,0,paid\n" +
                     "DH-P2-005,Phạm D,300000,1,đang bay\n" +
                     ",Không Mã,150000,,chờ duyệt\n";
        JsonElement r = await ImportAsync("orders", Encoding.UTF8.GetBytes(csv), "don.csv");
        Assert.Equal(6, r.GetProperty("totalRows").GetInt32());
        Assert.Equal(2, r.GetProperty("created").GetInt32());
        Assert.Equal(4, r.GetProperty("failed").GetInt32());
        var errors = r.GetProperty("errors").EnumerateArray().ToList();
        Assert.Equal(3, errors[0].GetProperty("row").GetInt32());
        Assert.Contains("Thiếu tên khách hàng", errors[0].GetProperty("message").GetString());
        Assert.Contains("không được âm", errors[1].GetProperty("message").GetString());
        Assert.Contains("số nguyên lớn hơn 0", errors[2].GetProperty("message").GetString());
        Assert.Contains("Trạng thái 'đang bay' chưa đúng", errors[3].GetProperty("message").GetString());
        Assert.Contains("đơn hàng", r.GetProperty("message").GetString());

        // Re-import same mã đơn → update, not duplicate; status VN → canonical.
        string csv2 = "code,customerName,total,quantity,status\nDH-P2-001,Nguyễn Văn A,590000,3,đã giao\n";
        JsonElement r2 = await ImportAsync("orders", Encoding.UTF8.GetBytes(csv2), "don2.csv");
        Assert.Equal(0, r2.GetProperty("created").GetInt32());
        Assert.Equal(1, r2.GetProperty("updated").GetInt32());

        // Export carries mã đơn + canonical status and re-imports cleanly.
        using HttpRequestMessage req = await AuthedAsync(HttpMethod.Get, "/api/data/orders/export");
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        string exported = Encoding.UTF8.GetString(await res.Content.ReadAsByteArrayAsync());
        Assert.Contains("Mã đơn", exported);
        Assert.Contains("DH-P2-001", exported);
        Assert.Contains("shipped", exported);
        Assert.Contains("pending-approval", exported); // chờ duyệt mapped
    }

    [Fact]
    public async Task ImportOrders_TemplateRoundTrip_FormulaInjectionEscaped_TenantPinned()
    {
        // Template (xlsx + csv) downloads and imports back with no failures.
        foreach (string format in new[] { "xlsx", "csv" })
        {
            using HttpRequestMessage req = await AuthedAsync(
                HttpMethod.Get, $"/api/data/orders/template?format={format}");
            HttpResponseMessage res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("don-hang", res.Content.Headers.ContentDisposition?.FileName ?? "");
            JsonElement r = await ImportAsync("orders",
                await res.Content.ReadAsByteArrayAsync(), $"mau-don.{format}");
            Assert.Equal(0, r.GetProperty("failed").GetInt32());
        }

        // Formula-injection cell is stored as text and escaped on export.
        string csv = "Mã đơn,Khách hàng,Tổng tiền,Số lượng,Trạng thái\n" +
                     "DH-P2-FX,=2+5+cmd|' /C calc'!A0,100000,1,new\n";
        JsonElement fx = await ImportAsync("orders", Encoding.UTF8.GetBytes(csv), "fx.csv");
        Assert.Equal(1, fx.GetProperty("created").GetInt32());
        using HttpRequestMessage exp = await AuthedAsync(HttpMethod.Get, "/api/data/orders/export");
        string exported = Encoding.UTF8.GetString(
            await (await _client.SendAsync(exp)).Content.ReadAsByteArrayAsync());
        Assert.Contains("'=2+5", exported);
        Assert.DoesNotContain(",=2+5", exported);

        // Anonymous refused; signed-in user cannot import into another tenant.
        using var anon = new MultipartFormDataContent();
        anon.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "don.csv");
        using HttpClient anonClient = factory.CreateClient(
            new WebApplicationFactoryClientOptions { HandleCookies = false });
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonClient.PostAsync("/api/data/orders/import", anon)).StatusCode);
        using HttpRequestMessage cross = await AuthedAsync(
            HttpMethod.Post, "/api/data/orders/import?tenantId=shop-khac");
        var crossForm = new MultipartFormDataContent();
        crossForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "don.csv");
        cross.Content = crossForm;
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(cross)).StatusCode);
    }

    [Fact]
    public async Task ImportOrders_Over1000Rows_RefusedVietnamese()
    {
        var sb = new StringBuilder("Mã đơn,Khách hàng,Tổng tiền,Số lượng,Trạng thái\n");
        for (int i = 0; i < DataExchangeService.MaxRows + 1; i++)
            sb.Append($"DH-LIM-{i},Khách {i},1000,1,new\n");
        using HttpRequestMessage req = await AuthedAsync(HttpMethod.Post, "/api/data/orders/import");
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(sb.ToString())), "file", "don.csv");
        req.Content = form;
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("vượt giới hạn 1000 dòng", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task EmailGmail_GuideHasStepsAndLinks_AppPasswordValidated_SendReal()
    {
        await UpgradeToProAsync();
        using HttpRequestMessage status = await AuthedAsync(HttpMethod.Get, "/api/notify-channels");
        string statusBody = await (await _client.SendAsync(status)).Content.ReadAsStringAsync();
        foreach (string ch in new[] { "email", "slack", "telegram", "zalo" })
            Assert.Contains($"\"channel\":\"{ch}\"", statusBody);
        // Gmail guide: 2-step verification first, then app password, with links.
        Assert.Contains("myaccount.google.com/security", statusBody);
        Assert.Contains("myaccount.google.com/apppasswords", statusBody);
        Assert.Contains("xác minh 2 bước", statusBody);
        Assert.Contains("16 ký tự", statusBody);

        // A normal Gmail password (not 16 chars) is refused with guidance.
        using HttpRequestMessage bad = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/email");
        bad.Content = JsonContent.Create(new { secret = "matkhau-gmail-thuong", targetId = "shopcuaban@gmail.com" });
        HttpResponseMessage badRes = await _client.SendAsync(bad);
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
        Assert.Contains("16 ký tự", await badRes.Content.ReadAsStringAsync());

        // App password pasted with spaces (as Google shows it) is accepted,
        // stored without spaces, and never returned.
        using HttpRequestMessage save = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/email");
        save.Content = JsonContent.Create(new { secret = "abcd efgh ijkl mnop", targetId = "shopcuaban@gmail.com" });
        HttpResponseMessage saveRes = await _client.SendAsync(save);
        string saveBody = await saveRes.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, saveRes.StatusCode);
        Assert.DoesNotContain("abcdefghijklmnop", saveBody);
        Assert.Contains("••••mnop", saveBody);

        using HttpRequestMessage send = await AuthedAsync(HttpMethod.Post, "/api/notify-channels/email/send");
        send.Content = JsonContent.Create(new { message = "Đơn mới qua Gmail", targetId = "khach@example.com" });
        JsonElement r = await (await _client.SendAsync(send)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sent", r.GetProperty("status").GetString());
        Assert.Contains(factory.Gmail.Sent, m =>
            m.From == "shopcuaban@gmail.com" && m.To == "khach@example.com" &&
            m.AppPassword == "abcdefghijklmnop" && m.Body.Contains("Đơn mới"));
    }

    [Fact]
    public async Task Slack_WebhookValidated_SendReal_TelegramAndSlackInWorkflowDropdown()
    {
        await UpgradeToProAsync();
        using HttpRequestMessage bad = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/slack");
        bad.Content = JsonContent.Create(new { secret = "https://example.com/hook", targetId = "#don-hang" });
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(bad)).StatusCode);

        const string webhook = "https://hooks.slack.com/services/T000/B000/secretXYZ9";
        using HttpRequestMessage save = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/slack");
        save.Content = JsonContent.Create(new { secret = webhook, targetId = "#don-hang" });
        string saveBody = await (await _client.SendAsync(save)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(webhook, saveBody);
        Assert.Contains("••••XYZ9", saveBody);

        using HttpRequestMessage send = await AuthedAsync(HttpMethod.Post, "/api/notify-channels/slack/send");
        send.Content = JsonContent.Create(new { message = "Đơn lớn cần xử lý" });
        JsonElement r = await (await _client.SendAsync(send)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sent", r.GetProperty("status").GetString());
        Assert.Contains(factory.Provider.Calls,
            c => c.Host == "hooks.slack.com" && c.Body.Contains("Đơn lớn"));

        // Workflow notification dropdown "Kênh gửi" (contract source of
        // truth) lists Gmail (SMTP)/Slack/Telegram/Zalo OA/SMS. Telegram
        // and Zalo are real channels — their labels must not claim
        // "hộp thư đi" (only SMS is outbox-only).
        NodeCatalog.ConfigField channel = NodeCatalog.Find("notification")!
            .Config.First(f => f.Key == "channel");
        Assert.Equal("Kênh gửi", channel.LabelVi);
        Assert.Equal(new[] { "email", "slack", "telegram", "zalo", "sms" },
            channel.Options!.Select(o => o.Value).ToArray());
        Assert.Equal("Gmail (SMTP)",
            channel.Options!.First(o => o.Value == "email").LabelVi);
        foreach (string real in new[] { "telegram", "zalo" })
            Assert.DoesNotContain("hộp thư đi",
                channel.Options!.First(o => o.Value == real).LabelVi);
        Assert.Contains("hộp thư đi",
            channel.Options!.First(o => o.Value == "sms").LabelVi);
    }

    [Fact]
    public async Task Zalo_ExpiredAccessToken_AutoRefreshedRotatedAndRetried()
    {
        await UpgradeToProAsync();
        using HttpRequestMessage del = await AuthedAsync(HttpMethod.Delete, "/api/notify-channels/zalo");
        await _client.SendAsync(del);

        // Refresh token alone is not enough: Zalo's API also needs App ID +
        // Secret Key, and the error must say so.
        using HttpRequestMessage incomplete = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/zalo");
        incomplete.Content = JsonContent.Create(new
        { secret = "", targetId = "998877", refreshToken = "zalo-refresh-cu-7777" });
        HttpResponseMessage incompleteRes = await _client.SendAsync(incomplete);
        Assert.Equal(HttpStatusCode.BadRequest, incompleteRes.StatusCode);
        Assert.Contains("App ID", await incompleteRes.Content.ReadAsStringAsync());

        // Expired access token + full refresh trio.
        using HttpRequestMessage save = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/zalo");
        save.Content = JsonContent.Create(new
        {
            secret = "zalo-access-cu-1111", targetId = "998877",
            refreshToken = "zalo-refresh-cu-7777", appId = "1234567890",
            appSecret = "zalo-app-secret-5555"
        });
        HttpResponseMessage saveRes = await _client.SendAsync(save);
        string saveBody = await saveRes.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, saveRes.StatusCode);
        Assert.Contains("\"hasRefreshToken\":true", saveBody);
        Assert.Contains("••••7777", saveBody);
        Assert.DoesNotContain("zalo-refresh-cu-7777", saveBody);
        Assert.DoesNotContain("zalo-app-secret-5555", saveBody);

        int oauthBefore = factory.Provider.OAuthCalls.Count;
        using HttpRequestMessage send = await AuthedAsync(HttpMethod.Post, "/api/notify-channels/zalo/send");
        send.Content = JsonContent.Create(new { message = "Đơn mới qua Zalo" });
        JsonElement r = await (await _client.SendAsync(send)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sent", r.GetProperty("status").GetString());
        Assert.Contains("tự gia hạn", r.GetProperty("message").GetString());

        // Refresh went to Zalo OAuth with secret_key header + refresh grant,
        // and the retry used the renewed access token.
        Assert.Equal(oauthBefore + 1, factory.Provider.OAuthCalls.Count);
        var oauth = factory.Provider.OAuthCalls[^1];
        Assert.Equal("zalo-app-secret-5555", oauth.SecretKeyHeader);
        Assert.Contains("grant_type=refresh_token", oauth.Body);
        Assert.Contains("refresh_token=zalo-refresh-cu-7777", oauth.Body);
        Assert.Contains("app_id=1234567890", oauth.Body);
        Assert.Contains(factory.Provider.Calls,
            c => c.Host == "openapi.zalo.me" && c.AccessTokenHeader == "zalo-access-moi-9999");

        // Rotated refresh token persisted (hint changed), secrets never shown.
        using HttpRequestMessage status = await AuthedAsync(HttpMethod.Get, "/api/notify-channels");
        string statusBody = await (await _client.SendAsync(status)).Content.ReadAsStringAsync();
        Assert.Contains("••••8888", statusBody);
        Assert.DoesNotContain("zalo-access-moi-9999", statusBody);
        Assert.DoesNotContain("zalo-refresh-moi-8888", statusBody);
        Assert.DoesNotContain("zalo-app-secret-5555", statusBody);

        // Saving only the trio (no access token) renews immediately on save.
        using HttpRequestMessage del2 = await AuthedAsync(HttpMethod.Delete, "/api/notify-channels/zalo");
        await _client.SendAsync(del2);
        using HttpRequestMessage saveTrio = await AuthedAsync(HttpMethod.Put, "/api/notify-channels/zalo");
        saveTrio.Content = JsonContent.Create(new
        {
            secret = "", targetId = "998877",
            refreshToken = "zalo-refresh-khac-6666", appId = "1234567890",
            appSecret = "zalo-app-secret-5555"
        });
        string trioBody = await (await _client.SendAsync(saveTrio)).Content.ReadAsStringAsync();
        Assert.Contains("••••9999", trioBody); // renewed access token hint
    }


    [Fact]
    public void ZaloCredential_ValidateValues_KeepsRefreshTrio_PartialTrioRefused()
    {
        // Saving at Kết nối & khoá goes through ValidateValues: the
        // refresh trio must survive (it was silently dropped before, so
        // auto-renewal could never work for keys saved there).
        string? error = CredentialVaultService.ValidateValues(
            CredentialVaultService.TypeZaloOa,
            new Dictionary<string, string?>
            {
                ["accessToken"] = "zalo-access-12345678",
                ["refreshToken"] = "zalo-refresh-12345678",
                ["appId"] = "1234567890",
                ["appSecret"] = "zalo-secret-12345678",
                ["targetId"] = "998877"
            }, out Dictionary<string, string> values);
        Assert.Null(error);
        Assert.Equal("zalo-refresh-12345678", values["refreshToken"]);
        Assert.Equal("1234567890", values["appId"]);
        Assert.Equal("zalo-secret-12345678", values["appSecret"]);
        Assert.Equal("998877", values["targetId"]);

        // Trio alone (no access token yet) is accepted: first send renews.
        Assert.Null(CredentialVaultService.ValidateValues(
            CredentialVaultService.TypeZaloOa,
            new Dictionary<string, string?>
            {
                ["accessToken"] = "",
                ["refreshToken"] = "zalo-refresh-12345678",
                ["appId"] = "1234567890",
                ["appSecret"] = "zalo-secret-12345678",
                ["targetId"] = "998877"
            }, out Dictionary<string, string> trioOnly));
        Assert.False(trioOnly.ContainsKey("accessToken"));

        // Partial trio is refused in Vietnamese naming all three parts.
        string? partial = CredentialVaultService.ValidateValues(
            CredentialVaultService.TypeZaloOa,
            new Dictionary<string, string?>
            {
                ["accessToken"] = "zalo-access-12345678",
                ["refreshToken"] = "zalo-refresh-12345678",
                ["targetId"] = "998877"
            }, out _);
        Assert.NotNull(partial);
        Assert.Contains("App ID", partial);
        Assert.Contains("Secret Key", partial);
    }

    private async Task<JsonElement> ManualRunNotificationAsync(string channel)
    {
        using HttpRequestMessage run = await AuthedAsync(
            HttpMethod.Post, "/api/studio/runs/manual");
        run.Content = JsonContent.Create(new
        {
            tenantId = "default",
            name = $"P3 kênh {channel} " + Guid.NewGuid().ToString("N")[..8],
            graph = JsonDocument.Parse($$"""
            {
              "workflow": "p3-channel-{{channel}}",
              "metadata": { "templateType": "automation" },
              "nodes": [
                { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
                  "config": { "triggerKind": "manual" } },
                { "id": "notify", "type": "notification", "label": "Thông báo", "order": 2,
                  "config": { "channel": "{{channel}}",
                              "message": "Đơn mới từ {name}: {total}" } },
                { "id": "end", "type": "end", "label": "Kết thúc", "order": 3, "config": {} }
              ],
              "edges": [
                { "from": "start", "to": "notify", "kind": "dependsOn" },
                { "from": "notify", "to": "end", "kind": "dependsOn" }
              ]
            }
            """).RootElement,
            record = new { name = "An Nguyen", total = 600000 }
        });
        HttpResponseMessage res = await _client.SendAsync(run);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task WorkflowNotification_TelegramAndZalo_OutboxHonestWithoutKey_SentWithKey()
    {
        await UpgradeToProAsync();
        foreach (string channel in new[] { "telegram", "zalo" })
        {
            // Remove every saved key of this channel (other tests in this
            // class may have saved one; delete is one row at a time).
            for (int i = 0; i < 5; i++)
            {
                using HttpRequestMessage del = await AuthedAsync(
                    HttpMethod.Delete, $"/api/notify-channels/{channel}");
                JsonElement d = await (await _client.SendAsync(del))
                    .Content.ReadFromJsonAsync<JsonElement>();
                if (!d.GetProperty("removed").GetBoolean()) break;
            }

            // No key → workflow step records outbox and says so plainly;
            // provider is never called.
            int callsBefore = factory.Provider.Calls.Count;
            JsonElement outboxRun = await ManualRunNotificationAsync(channel);
            JsonElement outboxRecord = outboxRun.GetProperty("record");
            Assert.Equal(channel,
                outboxRecord.GetProperty("notificationChannel").GetString());
            Assert.False(outboxRecord.GetProperty("notificationSent").GetBoolean());
            Assert.True(outboxRecord.GetProperty("notificationOutbox").GetBoolean());
            string outboxEffect = outboxRun.GetProperty("trace").EnumerateArray()
                .First(s => s.GetProperty("type").GetString() == "notification")
                .GetProperty("effectText").GetString()!;
            Assert.Contains("chưa gửi thật", outboxEffect);
            Assert.Contains("Kết nối & khoá", outboxEffect);
            Assert.Equal(callsBefore, factory.Provider.Calls.Count);

            // Save the vault key (as at Kết nối & khoá) → next run sends
            // for real through the mocked provider.
            using HttpRequestMessage save = await AuthedAsync(
                HttpMethod.Put, $"/api/notify-channels/{channel}");
            save.Content = channel == "telegram"
                ? JsonContent.Create(new
                    { secret = "123456789:AAE-p3-test-token-4242", targetId = "424242" })
                : JsonContent.Create(new
                    { secret = "zalo-oa-token-p3-12345678", targetId = "998877" });
            Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(save)).StatusCode);

            JsonElement sentRun = await ManualRunNotificationAsync(channel);
            JsonElement sentRecord = sentRun.GetProperty("record");
            Assert.True(sentRecord.GetProperty("notificationSent").GetBoolean());
            Assert.False(sentRecord.GetProperty("notificationOutbox").GetBoolean());
            string sentEffect = sentRun.GetProperty("trace").EnumerateArray()
                .First(s => s.GetProperty("type").GetString() == "notification")
                .GetProperty("effectText").GetString()!;
            Assert.Contains("Đã gửi thật", sentEffect);
            Assert.Contains(factory.Provider.Calls, c =>
                (channel == "telegram"
                    ? c.Host.Contains("telegram") && c.Body.Contains("424242")
                    : c.Host == "openapi.zalo.me" &&
                      c.AccessTokenHeader == "zalo-oa-token-p3-12345678") &&
                c.Body.Contains("An Nguyen"));
        }
    }


    [Fact]
    public async Task CredentialsPage_ZaloTrioOnlySave_RenewsAndReplaces_GmailTestSendDefaultsToShopInbox()
    {
        await UpgradeToProAsync();
        // Clean slate for zalo + email channel keys.
        foreach (string channel in new[] { "zalo", "email" })
            for (int i = 0; i < 5; i++)
            {
                using HttpRequestMessage del = await AuthedAsync(
                    HttpMethod.Delete, $"/api/notify-channels/{channel}");
                JsonElement d = await (await _client.SendAsync(del))
                    .Content.ReadFromJsonAsync<JsonElement>();
                if (!d.GetProperty("removed").GetBoolean()) break;
            }

        // Save Zalo at Kết nối & khoá with ONLY the refresh trio + user id:
        // access token is renewed on save, trio persisted, secrets hidden.
        using HttpRequestMessage create = await AuthedAsync(
            HttpMethod.Post, "/api/studio/credentials");
        create.Content = JsonContent.Create(new
        {
            name = "Zalo OA của shop",
            type = "zalo-oa",
            values = new
            {
                accessToken = "",
                refreshToken = "zalo-refresh-tu-ket-noi-3333",
                appId = "1234567890",
                appSecret = "zalo-app-secret-5555",
                targetId = "998877"
            }
        });
        HttpResponseMessage createRes = await _client.SendAsync(create);
        string createBody = await createRes.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        Assert.DoesNotContain("zalo-refresh-tu-ket-noi-3333", createBody);
        Assert.Contains("\"last4\":\"9999\"", createBody); // renewed access token hint

        using HttpRequestMessage status = await AuthedAsync(
            HttpMethod.Get, "/api/notify-channels");
        string statusBody = await (await _client.SendAsync(status))
            .Content.ReadAsStringAsync();
        Assert.Contains("••••8888", statusBody); // rotated refresh persisted

        // Saving Zalo again replaces the one channel key (no pile-up).
        using HttpRequestMessage create2 = await AuthedAsync(
            HttpMethod.Post, "/api/studio/credentials");
        create2.Content = JsonContent.Create(new
        {
            name = "Zalo OA mới",
            type = "zalo-oa",
            values = new
            {
                accessToken = "zalo-access-thay-the-2222",
                refreshToken = "",
                appId = "",
                appSecret = "",
                targetId = "112233"
            }
        });
        Assert.Equal(HttpStatusCode.Created,
            (await _client.SendAsync(create2)).StatusCode);
        using HttpRequestMessage list = await AuthedAsync(
            HttpMethod.Get, "/api/studio/credentials");
        JsonElement items = (await (await _client.SendAsync(list))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items");
        Assert.Single(items.EnumerateArray(),
            i => i.GetProperty("type").GetString() == "zalo-oa");

        // Gmail (SMTP) key created at Kết nối & khoá (fromAddress, no
        // targetId): test-send without a recipient goes to the shop inbox.
        using HttpRequestMessage createMail = await AuthedAsync(
            HttpMethod.Post, "/api/studio/credentials");
        createMail.Content = JsonContent.Create(new
        {
            name = "Gmail của shop",
            type = "smtp",
            values = new
            {
                host = "smtp.gmail.com", port = "587",
                username = "shopcuaban@gmail.com",
                password = "abcdefghijklmnop",
                fromAddress = "shopcuaban@gmail.com", fromName = "Shop"
            }
        });
        Assert.Equal(HttpStatusCode.Created,
            (await _client.SendAsync(createMail)).StatusCode);
        using HttpRequestMessage sendMail = await AuthedAsync(
            HttpMethod.Post, "/api/notify-channels/email/send");
        sendMail.Content = JsonContent.Create(
            new { message = "Gửi thử Gmail mặc định" });
        JsonElement mailResult = await (await _client.SendAsync(sendMail))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sent", mailResult.GetProperty("status").GetString());
        Assert.Contains(factory.Gmail.Sent, m =>
            m.To == "shopcuaban@gmail.com" &&
            m.Body.Contains("Gửi thử Gmail mặc định"));
    }

    [Fact]
    public void TabularData_NumberParsing_VietnameseFormats()
    {
        Assert.True(TabularData.TryParseNumber("1.500.000", out decimal a) && a == 1500000m);
        Assert.True(TabularData.TryParseNumber("1.500.000,50", out decimal b) && b == 1500000.50m);
        Assert.True(TabularData.TryParseNumber("99.5", out decimal c) && c == 99.5m);
        Assert.True(TabularData.TryParseNumber("199,5", out decimal d) && d == 199.5m);
        Assert.False(TabularData.TryParseNumber("abc", out _));
    }

    [Fact]
    public async Task DowngradeToFree_RuntimeDoesNotUseSuspendedKey_OutboxHonest()
    {
        // P3 tích hợp: khoá tạo khi Pro, hạ về Miễn phí thì runtime không
        // được gửi bằng khoá đã tạm ngưng — chỉ ghi hộp thư đi và nói rõ.
        await UpgradeToProAsync();
        using HttpRequestMessage save = await AuthedAsync(
            HttpMethod.Put, "/api/notify-channels/telegram");
        save.Content = JsonContent.Create(new
            { secret = "123456789:AAE-suspended-test", targetId = "424242" });
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(save)).StatusCode);

        using HttpRequestMessage downgrade = await AuthedAsync(
            HttpMethod.Post, "/api/billing/change-plan");
        downgrade.Content = JsonContent.Create(new { plan = "Free" });
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(downgrade)).StatusCode);
        try
        {
            using HttpRequestMessage status = await AuthedAsync(
                HttpMethod.Get, "/api/notify-channels");
            JsonElement channels = (await (await _client.SendAsync(status))
                .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("channels");
            JsonElement telegram = channels.EnumerateArray()
                .First(c => c.GetProperty("channel").GetString() == "telegram");
            Assert.True(telegram.GetProperty("configured").GetBoolean());
            Assert.True(telegram.GetProperty("suspended").GetBoolean());

            int callsBefore = factory.Provider.Calls.Count;
            using HttpRequestMessage send = await AuthedAsync(
                HttpMethod.Post, "/api/notify-channels/telegram/send");
            send.Content = JsonContent.Create(new { message = "Đơn mới khi Free" });
            JsonElement r = await (await _client.SendAsync(send))
                .Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("outbox", r.GetProperty("status").GetString());
            Assert.Contains("tạm ngưng do gói", r.GetProperty("message").GetString());
            Assert.Contains("chưa gửi thật", r.GetProperty("message").GetString());
            Assert.Equal(callsBefore, factory.Provider.Calls.Count);
        }
        finally
        {
            await UpgradeToProAsync();
        }
    }
}
