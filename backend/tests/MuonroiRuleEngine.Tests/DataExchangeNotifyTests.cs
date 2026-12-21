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

/// <summary>P1: Excel/CSV import-export + Zalo/Telegram channels.
/// The provider HTTP call is faked at the handler level; everything else
/// (auth, tenant pinning, vault encryption, outbox honesty) is real.</summary>
public sealed class DataExchangeNotifyTests(DataExchangeNotifyTests.Factory factory)
    : IClassFixture<DataExchangeNotifyTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    public sealed class FakeProviderHandler : HttpMessageHandler
    {
        public List<(string Host, string? AccessTokenHeader, string Body)> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            string? token = request.Headers.TryGetValues("access_token", out var v) ? v.First() : null;
            lock (Calls) Calls.Add((request.RequestUri!.Host, token, body));
            string json = request.RequestUri.Host.Contains("telegram")
                ? """{"ok":true,"result":{"message_id":1}}"""
                : """{"error":0,"message":"Success"}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        public FakeProviderHandler Provider { get; } = new();
        private readonly string _dbPath =
            Path.Combine(Path.GetTempPath(), $"muonroi-test-{Guid.NewGuid():N}.db");
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
            builder.UseSetting("Schedule:Enabled", "false");
            builder.UseSetting("Vault:Key", "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY="); // existing vault (VaultCrypto), no second vault
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(NotifyChannelService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Provider));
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

        // Anonymous: refused (fresh client without the login cookie).
        // Signed-in asking for another tenant: refused.
        using HttpClient anon = factory.CreateClient(
            new WebApplicationFactoryClientOptions { HandleCookies = false });
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.GetAsync("/api/data/products/export")).StatusCode);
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
        // No credential yet → outbox, said plainly, nothing sent to provider.
        int callsBefore = factory.Provider.Calls.Count;
        using HttpRequestMessage send1 = await AuthedAsync(HttpMethod.Post, "/api/notify-channels/telegram/send");
        send1.Content = JsonContent.Create(new { message = "Đơn mới P1" });
        JsonElement r1 = await (await _client.SendAsync(send1)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("outbox", r1.GetProperty("status").GetString());
        Assert.Contains("chưa gửi thật", r1.GetProperty("message").GetString());
        Assert.Equal(callsBefore, factory.Provider.Calls.Count);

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
    public void TabularData_NumberParsing_VietnameseFormats()
    {
        Assert.True(TabularData.TryParseNumber("1.500.000", out decimal a) && a == 1500000m);
        Assert.True(TabularData.TryParseNumber("1.500.000,50", out decimal b) && b == 1500000.50m);
        Assert.True(TabularData.TryParseNumber("99.5", out decimal c) && c == 99.5m);
        Assert.True(TabularData.TryParseNumber("199,5", out decimal d) && d == 199.5m);
        Assert.False(TabularData.TryParseNumber("abc", out _));
    }
}
