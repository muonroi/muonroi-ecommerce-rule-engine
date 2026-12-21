#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P1 security/credibility batch:
///  - no real-looking webhook-secret placeholder in the UI contract,
///  - workflow secrets masked in every DTO (JSON view/export path),
///    mask round-trips on save, clones never inherit secrets,
///  - signed webhooks (HMAC + timestamp + replay rejection) with the
///    legacy X-Webhook-Secret header still working,
///  - credential test distinguishes format-only from live verification,
///  - ApiKey probe distinguishes not-configured / valid / invalid,
///  - /api/info only advertises /swagger when it is actually served.
/// AuthzFactory sets ApiKey=test-api-key and runs Development.
/// </summary>
public sealed class P1SecurityTests(AuthzFactory factory) : IClassFixture<AuthzFactory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new WebApplicationFactoryClientOptions { HandleCookies = false });

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8];

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string? token = null, object? body = null)
    {
        using var req = new HttpRequestMessage(method, path);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await _client.SendAsync(req);
    }

    private async Task<string> DemoAsync()
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Post, "/api/auth/login",
            body: new { email = "demo@muonroi.com", password = "Demo@12345" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
    }

    private static JsonElement Graph(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement WebhookGraph(string secret) => Graph($$"""
    {
      "workflow": "p1-webhook",
      "metadata": { "templateType": "automation" },
      "nodes": [
        { "id": "hook", "type": "webhook-trigger", "label": "Nhận webhook", "order": 1,
          "config": { "secret": "{{secret}}" } },
        { "id": "notify", "type": "notification", "label": "Thông báo", "order": 2,
          "config": { "channel": "email", "message": "Đơn mới từ {name}" } },
        { "id": "end", "type": "end", "label": "Kết thúc", "order": 3, "config": {} }
      ],
      "edges": [
        { "from": "hook", "to": "notify", "kind": "dependsOn" },
        { "from": "notify", "to": "end", "kind": "dependsOn" }
      ]
    }
    """);

    private async Task<(JsonElement Saved, string Raw)> SaveAsync(
        string demo, string name, JsonElement graph, string status = "published")
    {
        HttpResponseMessage res = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows", demo,
            new { tenantId = "default", name, status, graph });
        string raw = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.Created,
            $"save failed {(int)res.StatusCode}: {raw}");
        return (JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    [Fact]
    public async Task Contract_NoRealLookingWebhookSecretPlaceholder()
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Get, "/api/ui/contract");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        string raw = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("whsec_", raw);

        JsonElement secretField = JsonDocument.Parse(raw).RootElement
            .GetProperty("nodes").EnumerateArray()
            .First(n => n.GetProperty("type").GetString() == "webhook-trigger")
            .GetProperty("config").EnumerateArray()
            .First(f => f.GetProperty("key").GetString() == "secret");
        Assert.True(secretField.GetProperty("secret").GetBoolean());
        // No example that looks like a usable key.
        Assert.True(!secretField.TryGetProperty("example", out JsonElement example)
                    || example.ValueKind == JsonValueKind.Null
                    || string.IsNullOrEmpty(example.GetString()));
        string vi = secretField.GetProperty("description")
            .GetProperty("vi").GetString()!;
        Assert.Contains("<khoá-bí-mật-của-bạn>", vi);
        Assert.Contains("X-Muonroi-Signature", vi);
    }

    [Fact]
    public async Task WorkflowSecret_MaskedInDto_SaveMaskKeepsSecret_CloneClears()
    {
        string demo = await DemoAsync();
        string secret = "p1-secret-" + Guid.NewGuid().ToString("N");
        string name = "P1 mask " + Suffix();

        (JsonElement saved, string raw) = await SaveAsync(demo, name, WebhookGraph(secret));
        Assert.DoesNotContain(secret, raw);
        Assert.Contains(GraphSecretRedactor.Mask, raw);
        int id = saved.GetProperty("id").GetInt32();
        string webhookPath = saved.GetProperty("webhookPath").GetString()!;

        // Get + list (the JSON view/export source) never carry the secret.
        string getRaw = await (await SendAsync(
            HttpMethod.Get, $"/api/studio/workflows/{id}", demo))
            .Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, getRaw);
        string listRaw = await (await SendAsync(
            HttpMethod.Get, "/api/studio/workflows", demo))
            .Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, listRaw);

        // Saving the masked graph back (unrelated edit) keeps the secret:
        // the legacy header with the original secret still runs.
        JsonElement maskedGraph = JsonDocument.Parse(getRaw).RootElement
            .GetProperty("graph").Clone();
        await SaveAsync(demo, name, maskedGraph);
        using (var req = new HttpRequestMessage(HttpMethod.Post, webhookPath))
        {
            req.Headers.Add("X-Webhook-Secret", secret);
            req.Content = JsonContent.Create(new { name = "An" });
            Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(req)).StatusCode);
        }

        // Clone: no inherited secret, response says so, copy graph is empty.
        HttpResponseMessage dup = await SendAsync(
            HttpMethod.Post, $"/api/studio/workflows/{id}/duplicate", demo, new { });
        string dupRaw = await dup.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Created, dup.StatusCode);
        Assert.DoesNotContain(secret, dupRaw);
        JsonElement copy = JsonDocument.Parse(dupRaw).RootElement;
        Assert.True(copy.GetProperty("secretCleared").GetBoolean());
        string copySecret = copy.GetProperty("graph").GetProperty("nodes")
            .EnumerateArray()
            .First(n => n.GetProperty("type").GetString() == "webhook-trigger")
            .GetProperty("config").GetProperty("secret").GetString()!;
        Assert.Equal("", copySecret);
    }

    [Fact]
    public async Task HttpHeaderLiteral_MaskedInDto_EnvRefAndCredentialIdKept()
    {
        string demo = await DemoAsync();
        string literal = "Bearer p1-literal-" + Suffix();
        JsonElement graph = Graph($$$"""
        {
          "workflow": "p1-http",
          "metadata": { "templateType": "automation" },
          "nodes": [
            { "id": "hook", "type": "webhook-trigger", "label": "Nhận webhook", "order": 1,
              "config": { "secret": "" } },
            { "id": "call", "type": "http-request", "label": "Gọi API", "order": 2,
              "config": { "method": "GET", "url": "https://api.example.com/orders",
                          "credentialId": "7",
                          "headers": "Authorization: {{{literal}}}\nX-Trace: {{env:TRACE_ID}}" } },
            { "id": "end", "type": "end", "label": "Kết thúc", "order": 3, "config": {} }
          ],
          "edges": [
            { "from": "hook", "to": "call", "kind": "dependsOn" },
            { "from": "call", "to": "end", "kind": "dependsOn" }
          ]
        }
        """);
        (_, string raw) = await SaveAsync(
            demo, "P1 headers " + Suffix(), graph, status: "draft");
        Assert.DoesNotContain(literal, raw);
        Assert.Contains("Authorization: " + GraphSecretRedactor.Mask, raw);
        // Template refs and credential ids are not secret material.
        Assert.Contains("{{env:TRACE_ID}}", raw);
        Assert.Contains("\"credentialId\":\"7\"", raw.Replace(" ", ""));
    }

    [Fact]
    public async Task WebhookHmac_ValidRuns_ReplayStaleBadRejected_LegacyStillWorks()
    {
        string demo = await DemoAsync();
        string secret = "p1-hmac-" + Guid.NewGuid().ToString("N");
        (JsonElement saved, _) = await SaveAsync(
            demo, "P1 hmac " + Suffix(), WebhookGraph(secret));
        string webhookPath = saved.GetProperty("webhookPath").GetString()!;
        const string body = "{\"name\":\"An\",\"total\":600}";

        async Task<HttpResponseMessage> PostSigned(long timestamp, string signature)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, webhookPath);
            req.Headers.Add(WebhookSignature.TimestampHeader,
                timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
            req.Headers.Add(WebhookSignature.SignatureHeader, signature);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return await _client.SendAsync(req);
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string signature = WebhookSignature.Sign(secret, now, body);

        // Valid signature runs; the exact same delivery replayed is refused.
        Assert.Equal(HttpStatusCode.OK, (await PostSigned(now, signature)).StatusCode);
        HttpResponseMessage replay = await PostSigned(now, signature);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Contains("replay", await replay.Content.ReadAsStringAsync());

        // Stale timestamp (correctly signed) is refused.
        long stale = now - WebhookSignature.ToleranceSeconds - 60;
        HttpResponseMessage staleRes = await PostSigned(
            stale, WebhookSignature.Sign(secret, stale, body));
        Assert.Equal(HttpStatusCode.Unauthorized, staleRes.StatusCode);
        Assert.Contains("5 phút", await staleRes.Content.ReadAsStringAsync());

        // Bad signature is refused even with a valid legacy header present
        // (no downgrade).
        using (var req = new HttpRequestMessage(HttpMethod.Post, webhookPath))
        {
            req.Headers.Add(WebhookSignature.TimestampHeader,
                now.ToString(System.Globalization.CultureInfo.InvariantCulture));
            req.Headers.Add(WebhookSignature.SignatureHeader,
                WebhookSignature.Sign("wrong-secret", now, body));
            req.Headers.Add("X-Webhook-Secret", secret);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await _client.SendAsync(req)).StatusCode);
        }

        // Missing timestamp with a signature is refused.
        using (var req = new HttpRequestMessage(HttpMethod.Post, webhookPath))
        {
            req.Headers.Add(WebhookSignature.SignatureHeader, signature);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await _client.SendAsync(req)).StatusCode);
        }

        // Legacy header still works for senders that cannot sign.
        using (var req = new HttpRequestMessage(HttpMethod.Post, webhookPath))
        {
            req.Headers.Add("X-Webhook-Secret", secret);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            HttpResponseMessage legacy = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
            Assert.DoesNotContain(secret,
                await legacy.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task CredentialTest_HttpHeaderFakeKey_FormatOnlyNotVerified()
    {
        string demo = await DemoAsync();
        HttpResponseMessage created = await SendAsync(
            HttpMethod.Post, "/api/studio/credentials", demo,
            new
            {
                name = "P1 fake key " + Suffix(), type = "http-header",
                values = new
                {
                    headerName = "Authorization",
                    headerValue = "Bearer definitely-not-a-real-key-" + Suffix()
                }
            });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        int id = (await created.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetInt32();
        try
        {
            HttpResponseMessage test = await SendAsync(
                HttpMethod.Post, $"/api/studio/credentials/{id}/test", demo, new { });
            Assert.Equal(HttpStatusCode.OK, test.StatusCode);
            JsonElement result = await test.Content.ReadFromJsonAsync<JsonElement>();
            // Format is fine, but nothing was called: a fake key must not
            // be reported as a verified connection.
            Assert.True(result.GetProperty("ok").GetBoolean());
            Assert.False(result.GetProperty("verified").GetBoolean());
            Assert.Equal("format-only",
                result.GetProperty("checkKind").GetString());
            Assert.Contains("chưa chứng thực",
                result.GetProperty("message").GetString());
        }
        finally
        {
            await SendAsync(HttpMethod.Delete, $"/api/studio/credentials/{id}", demo);
        }
    }

    [Fact]
    public async Task ApiKeyProbe_DistinguishesValidAndInvalid()
    {
        async Task<JsonElement> Probe(string? key)
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get, "/api/studio/api-key/status");
            if (key is not null) req.Headers.Add("X-Api-Key", key);
            HttpResponseMessage res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadFromJsonAsync<JsonElement>();
        }

        JsonElement valid = await Probe("test-api-key"); // AuthzFactory ApiKey
        Assert.True(valid.GetProperty("configured").GetBoolean());
        Assert.True(valid.GetProperty("valid").GetBoolean());

        JsonElement fake = await Probe("fake-key-" + Suffix());
        Assert.True(fake.GetProperty("configured").GetBoolean());
        Assert.False(fake.GetProperty("valid").GetBoolean());
        Assert.Contains("từ chối", fake.GetProperty("note").GetString());

        JsonElement none = await Probe(null);
        Assert.True(none.GetProperty("configured").GetBoolean());
        Assert.False(none.GetProperty("valid").GetBoolean());
    }

    [Fact]
    public async Task ApiInfo_AdvertisesApiDocs_SwaggerOnlyWhenServed()
    {
        // Development (AuthzFactory): Swagger is served, so it is listed.
        JsonElement dev = await (await SendAsync(HttpMethod.Get, "/api/info"))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("/api-docs.html", dev.GetProperty("apiDocs").GetString());
        Assert.Equal("/swagger", dev.GetProperty("swagger").GetString());

        // Production: Swagger is off (MSEC004) and must not be advertised.
        using var prod = new ProductionFactory();
        using HttpClient client = prod.CreateClient(
            new WebApplicationFactoryClientOptions { HandleCookies = false });
        JsonElement info = await (await client.GetAsync("/api/info"))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("/api-docs.html", info.GetProperty("apiDocs").GetString());
        Assert.Equal(JsonValueKind.Null, info.GetProperty("swagger").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync("/swagger")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await client.GetAsync("/api-docs.html")).StatusCode);
    }

    private sealed class ProductionFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath = Path.Combine(
            Path.GetTempPath(), $"muonroi-p1-prod-{Guid.NewGuid():N}.db");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
            builder.UseSetting("Schedule:Enabled", "false");
            builder.UseSetting("ApiKey", "p1-prod-api-key");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { File.Delete(_dbPath); } catch { /* best effort */ }
        }
    }
}
