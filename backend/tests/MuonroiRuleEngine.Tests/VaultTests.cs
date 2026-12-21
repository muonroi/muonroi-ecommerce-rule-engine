#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Muonroi.Integration.Abstractions;
using Muonroi.Integration.Connectors.Slack;
using Muonroi.RuleEngine.Abstractions;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Credentials vault + real email/Slack: AES-GCM roundtrip, API never
/// returns secrets, permission 403, tenant isolation, audit without
/// secrets, engine send/fallback via fake sender, Muonroi connectors
/// against stub HTTP / local SMTP server, BCrypt password adoption.
/// </summary>
public sealed class VaultCryptoTests
{
    private static VaultCrypto Crypto(byte fill = 7) =>
        new(Enumerable.Repeat(fill, 32).ToArray());

    [Fact]
    public void EncryptDecrypt_Roundtrip_AndCiphertextHidesPlaintext()
    {
        VaultCrypto crypto = Crypto();
        string encrypted = crypto.Encrypt("default", "smtp", "{\"password\":\"s3cret-value\"}");
        Assert.DoesNotContain("s3cret", encrypted);
        Assert.Equal("{\"password\":\"s3cret-value\"}",
            crypto.Decrypt("default", "smtp", encrypted));
        // Random nonce: same plaintext encrypts differently each time.
        Assert.NotEqual(encrypted, crypto.Encrypt("default", "smtp", "{\"password\":\"s3cret-value\"}"));
    }

    [Fact]
    public void Decrypt_WrongTenantTypeOrKey_Throws()
    {
        VaultCrypto crypto = Crypto();
        string encrypted = crypto.Encrypt("tenant-a", "smtp", "hello");
        Assert.ThrowsAny<CryptographicException>(
            () => crypto.Decrypt("tenant-b", "smtp", encrypted));
        Assert.ThrowsAny<CryptographicException>(
            () => crypto.Decrypt("tenant-a", "slack-webhook", encrypted));
        Assert.ThrowsAny<CryptographicException>(
            () => Crypto(9).Decrypt("tenant-a", "smtp", encrypted));
    }

    [Fact]
    public void PasswordHasher_BCryptNew_LegacyPbkdf2StillVerifies()
    {
        string hash = PasswordHasher.Hash("Demo@12345");
        Assert.StartsWith("$2", hash); // BCrypt from Muonroi.Auth
        Assert.True(PasswordHasher.Verify("Demo@12345", hash));
        Assert.False(PasswordHasher.Verify("wrong", hash));
        Assert.False(PasswordHasher.IsLegacy(hash));

        // Legacy format from before the Muonroi.Auth adoption.
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(
            "Demo@12345", salt, 210_000, HashAlgorithmName.SHA256, 32);
        string legacy = $"pbkdf2-sha256$210000${Convert.ToBase64String(salt)}${Convert.ToBase64String(derived)}";
        Assert.True(PasswordHasher.IsLegacy(legacy));
        Assert.True(PasswordHasher.Verify("Demo@12345", legacy));
        Assert.False(PasswordHasher.Verify("wrong", legacy));
    }
}

public sealed class VaultApiTests(AuthzFactory factory) : IClassFixture<AuthzFactory>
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

    private async Task<string> LoginAsync(string email, string password)
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Post, "/api/auth/login",
            body: new { email, password });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task CreateListTestDelete_NeverReturnsSecret_AuditHasNoSecret()
    {
        string demo = await LoginAsync("demo@muonroi.com", "Demo@12345");
        string secret = "Bearer vault-secret-" + Suffix() + "-wxyz";
        string name = "CRM test " + Suffix();

        HttpResponseMessage created = await SendAsync(
            HttpMethod.Post, "/api/studio/credentials", demo,
            new { name, type = "http-header",
                  values = new { headerName = "Authorization", headerValue = secret } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        string createdBody = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, createdBody);
        JsonElement dto = JsonDocument.Parse(createdBody).RootElement;
        int id = dto.GetProperty("id").GetInt32();
        Assert.Equal("wxyz", dto.GetProperty("last4").GetString());
        Assert.Equal(name, dto.GetProperty("name").GetString());

        // Duplicate name -> 409; invalid Slack URL -> 400 Vietnamese.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(
            HttpMethod.Post, "/api/studio/credentials", demo,
            new { name, type = "http-header",
                  values = new { headerName = "X-Api-Key", headerValue = "abc12345" } })).StatusCode);
        HttpResponseMessage badSlack = await SendAsync(
            HttpMethod.Post, "/api/studio/credentials", demo,
            new { name = "Slack sai " + Suffix(), type = "slack-webhook",
                  values = new { webhookUrl = "https://evil.example.com/hook" } });
        Assert.Equal(HttpStatusCode.BadRequest, badSlack.StatusCode);
        Assert.Contains("hooks.slack.com", await badSlack.Content.ReadAsStringAsync());

        HttpResponseMessage list = await SendAsync(
            HttpMethod.Get, "/api/studio/credentials", demo);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        string listBody = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, listBody);
        Assert.Contains(name, listBody);

        HttpResponseMessage test = await SendAsync(
            HttpMethod.Post, $"/api/studio/credentials/{id}/test", demo, new { });
        Assert.Equal(HttpStatusCode.OK, test.StatusCode);
        JsonElement testBody = await test.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(testBody.GetProperty("ok").GetBoolean());

        // Options dropdown: signed-in sees it, anonymous does not.
        JsonElement options = await (await SendAsync(
            HttpMethod.Get, "/api/ui/options?tenantId=default", demo))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(options.GetProperty("httpCredentials").EnumerateArray(),
            o => o.GetProperty("value").GetString() == id.ToString());
        JsonElement anonOptions = await (await SendAsync(
            HttpMethod.Get, "/api/ui/options?tenantId=default"))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(anonOptions.GetProperty("httpCredentials").EnumerateArray());

        // Audit trail records create/test with name+last4, never the secret.
        HttpResponseMessage audit = await SendAsync(
            HttpMethod.Get, "/api/admin/audit?take=50", demo);
        string auditBody = await audit.Content.ReadAsStringAsync();
        Assert.Contains("credential.create", auditBody);
        Assert.DoesNotContain(secret, auditBody);

        HttpResponseMessage deleted = await SendAsync(
            HttpMethod.Delete, $"/api/studio/credentials/{id}", demo);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(
            HttpMethod.Post, $"/api/studio/credentials/{id}/test", demo, new { })).StatusCode);
    }

    [Fact]
    public async Task Anonymous401_PlainUser403_TenantIsolation()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Get, "/api/studio/credentials")).StatusCode);

        string host = await LoginAsync("host@muonroi.com", "Host@12345");
        string demo = await LoginAsync("demo@muonroi.com", "Demo@12345");

        // Plain tenant User (no credentials.manage) -> 403.
        string userEmail = $"user-{Suffix()}@example.com";
        HttpResponseMessage userCreated = await SendAsync(
            HttpMethod.Post, "/api/admin/users", demo,
            new { email = userEmail, displayName = "Người dùng thường", role = "User" });
        Assert.Equal(HttpStatusCode.Created, userCreated.StatusCode);
        string tempPassword = (await userCreated.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("temporaryPassword").GetString()!;
        string plainUser = await LoginAsync(userEmail, tempPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Get, "/api/studio/credentials", plainUser)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/studio/credentials", plainUser,
            new { name = "X", type = "http-header",
                  values = new { headerName = "Authorization", headerValue = "abc12345" } })).StatusCode);

        // Tenant isolation: credential in default tenant is invisible to a
        // new tenant's admin (list empty, test/delete 404).
        string name = "Isolation " + Suffix();
        HttpResponseMessage created = await SendAsync(
            HttpMethod.Post, "/api/studio/credentials", demo,
            new { name, type = "smtp",
                  values = new { host = "smtp.example.com", port = "587",
                      username = "shop@example.com", password = "smtp-pass-1234",
                      fromAddress = "shop@example.com" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        int id = (await created.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetInt32();

        string tenantId = "shop-" + Suffix();
        string adminEmail = $"admin-{Suffix()}@example.com";
        HttpResponseMessage tenantCreated = await SendAsync(
            HttpMethod.Post, "/api/admin/tenants", host,
            new { tenantId, shopName = "Shop Vault", edition = "Free",
                  adminEmail, adminDisplayName = "Quản trị" });
        Assert.Equal(HttpStatusCode.Created, tenantCreated.StatusCode);
        string adminTemp = (await tenantCreated.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("temporaryPassword").GetString()!;
        string otherAdmin = await LoginAsync(adminEmail, adminTemp);

        JsonElement otherList = await (await SendAsync(
            HttpMethod.Get, "/api/studio/credentials", otherAdmin))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(otherList.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("id").GetInt32() == id);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(
            HttpMethod.Post, $"/api/studio/credentials/{id}/test", otherAdmin, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(
            HttpMethod.Delete, $"/api/studio/credentials/{id}", otherAdmin)).StatusCode);

        // Host admin can target the default tenant explicitly.
        JsonElement hostList = await (await SendAsync(
            HttpMethod.Get, "/api/studio/credentials?tenantId=default", host))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(hostList.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("id").GetInt32() == id);

        await SendAsync(HttpMethod.Delete, $"/api/studio/credentials/{id}", demo);
    }
}

/// <summary>Fake sender capturing sends; used by engine + campaign tests.</summary>
public sealed class FakeNotificationSender : INotificationSender
{
    public List<(string Channel, string To, string Subject, string Body, string CredentialName)> Sent = [];
    public bool FailNext;

    public Task<NotificationSendResult> SendEmailAsync(string tenantId, TenantCredential credential,
        IReadOnlyDictionary<string, string> values, string to, string subject, string body,
        CancellationToken ct)
    {
        if (FailNext) { FailNext = false; return Task.FromResult(
            NotificationSendResult.Fail("Gửi email thất bại (fake).")); }
        Sent.Add(("email", to, subject, body, credential.Name));
        return Task.FromResult(NotificationSendResult.Ok());
    }

    public Task<NotificationSendResult> SendSlackAsync(string tenantId, TenantCredential credential,
        IReadOnlyDictionary<string, string> values, string text, CancellationToken ct)
    {
        Sent.Add(("slack", "", "", text, credential.Name));
        return Task.FromResult(NotificationSendResult.Ok());
    }

    public Task<NotificationSendResult> TestAsync(string tenantId, TenantCredential credential,
        IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        Task.FromResult(NotificationSendResult.Ok());
}

public sealed class VaultEngineTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"muonroi-vault-{Guid.NewGuid():N}.db");
    private readonly AppDbContext _db;
    private readonly CredentialVaultService _vault;
    private readonly FakeNotificationSender _sender = new();

    public VaultEngineTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options;
        _db = new AppDbContext(options);
        _db.Database.EnsureCreated();
        _vault = new CredentialVaultService(_db,
            new VaultCrypto(Enumerable.Repeat((byte)3, 32).ToArray()));
    }

    public void Dispose()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private static WorkflowNode Node(string id, string type, object config) => new()
    {
        Id = id, Type = type, Label = id,
        Config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(config))!
    };

    private static WorkflowGraph Graph(params WorkflowNode[] nodes) => new()
    {
        Workflow = "vault-test",
        Nodes = [.. nodes],
        Edges = nodes.Zip(nodes.Skip(1), (a, b) => new WorkflowEdge { From = a.Id, To = b.Id })
            .ToList()
    };

    private DynamicWorkflowEngine Engine(HttpNodeExecutor? http = null) =>
        new(_db, http, vault: _vault, notificationSender: _sender);

    private static DynamicWorkflowEngine.Context Ctx(bool dryRun = false) => new()
    {
        TenantId = "default", Entity = "customers", Operation = "Campaign", DryRun = dryRun
    };

    [Fact]
    public async Task Notification_EmailRealSend_WhenSmtpCredentialExists()
    {
        await _vault.CreateAsync("default", "SMTP shop", "smtp",
            new() { ["host"] = "smtp.example.com", ["port"] = "587",
                    ["username"] = "shop@example.com", ["password"] = "pw-123456",
                    ["fromAddress"] = "shop@example.com" },
            "demo@muonroi.com", CancellationToken.None);
        WorkflowGraph graph = Graph(
            Node("t", "trigger", new { triggerKind = "manual" }),
            Node("n", "notification", new { channel = "email", subject = "Ưu đãi cho {name}",
                message = "Chào {name}, coupon VIP15!" }),
            Node("e", "end", new { }));
        var record = new Dictionary<string, object?>
            { ["name"] = "An", ["email"] = "an@example.com" };
        GenericRunResult result = await Engine().RunGraphAsync(graph, record, Ctx(), default);
        Assert.Single(_sender.Sent);
        Assert.Equal("an@example.com", _sender.Sent[0].To);
        Assert.Contains("VIP15", _sender.Sent[0].Body);
        Assert.Equal(true, record["notificationSent"]);
        string effect = result.Trace.First(t => t.Type == "notification").EffectText;
        Assert.Contains("Đã gửi email thật", effect);
        Assert.DoesNotContain("pw-123456", effect);
        Assert.Contains(_db.Outbox, o => o.Subject.Contains("đã gửi thật"));
    }

    [Fact]
    public async Task Notification_OutboxFallback_AndDryRunNeverSends()
    {
        WorkflowGraph graph = Graph(
            Node("t", "trigger", new { triggerKind = "manual" }),
            Node("n", "notification", new { channel = "slack", message = "Đơn mới {name}" }),
            Node("e", "end", new { }));
        var record = new Dictionary<string, object?> { ["name"] = "An" };
        GenericRunResult result = await Engine().RunGraphAsync(graph, record, Ctx(), default);
        Assert.Empty(_sender.Sent);
        Assert.Equal(true, record["notificationOutbox"]);
        Assert.Contains("chưa có khoá Slack",
            result.Trace.First(t => t.Type == "notification").EffectText);

        // With a Slack credential, dry-run reports but does not send.
        TenantCredential slack = await _vault.CreateAsync("default", "Slack ops", "slack-webhook",
            new() { ["webhookUrl"] = "https://hooks.slack.com/services/T000/B000/secret1234" },
            "demo@muonroi.com", CancellationToken.None);
        GenericRunResult dry = await Engine().RunGraphAsync(
            graph, new Dictionary<string, object?> { ["name"] = "An" }, Ctx(dryRun: true), default);
        Assert.Empty(_sender.Sent);
        Assert.Contains("Sẽ gửi Slack thật",
            dry.Trace.First(t => t.Type == "notification").EffectText);

        GenericRunResult real = await Engine().RunGraphAsync(
            graph, new Dictionary<string, object?> { ["name"] = "An" }, Ctx(), default);
        Assert.Single(_sender.Sent);
        Assert.Equal("slack", _sender.Sent[0].Channel);
        Assert.DoesNotContain("secret1234",
            real.Trace.First(t => t.Type == "notification").EffectText);
        Assert.Equal(slack.Id, slack.Id); // silence unused warning path
    }

    [Fact]
    public async Task HttpNode_CredentialHeaderApplied_SecretNotInTraceOrHistory()
    {
        TenantCredential credential = await _vault.CreateAsync("default", "CRM key", "http-header",
            new() { ["headerName"] = "Authorization", ["headerValue"] = "Bearer topsecret-9999" },
            "demo@muonroi.com", CancellationToken.None);
        string? seenHeader = null;
        var handler = new StubHandler(req =>
        {
            seenHeader = req.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
        });
        var http = new HttpNodeExecutor(new StubFactory(handler), allowPrivateTargets: false,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        WorkflowGraph graph = Graph(
            Node("t", "trigger", new { triggerKind = "manual" }),
            Node("h", "http-request", new { method = "GET", url = "https://api.example.com/me",
                credentialId = credential.Id.ToString(), continueOnError = true }),
            Node("e", "end", new { }));
        var record = new Dictionary<string, object?>();
        GenericRunResult result = await Engine(http).RunGraphAsync(graph, record, Ctx(), default);
        Assert.Equal("Bearer topsecret-9999", seenHeader);
        string trace = string.Join("\n", result.Trace.Select(t => t.EffectText));
        Assert.Contains("CRM key", trace);
        Assert.DoesNotContain("topsecret", trace);
        Assert.DoesNotContain("topsecret", WorkflowRunService.MaskedJson(record));
    }

    [Fact]
    public async Task HttpNode_MissingCredential_StepErrorExplicit()
    {
        WorkflowGraph graph = Graph(
            Node("t", "trigger", new { triggerKind = "manual" }),
            Node("h", "http-request", new { method = "GET", url = "https://api.example.com/",
                credentialId = "424242", continueOnError = true }),
            Node("e", "end", new { }));
        GenericRunResult result = await Engine().RunGraphAsync(
            graph, new Dictionary<string, object?>(), Ctx(), default);
        var step = result.Trace.First(t => t.Type == "http-request");
        Assert.Equal("error", step.Status);
        Assert.Contains("khoá kết nối", step.EffectText);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}

/// <summary>Muonroi connectors for real: Slack via stub HTTP, SMTP via a
/// minimal local SMTP server (MailKit speaks the real protocol).</summary>
public sealed class MuonroiConnectorTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public string? LastBody;
        public string? LastUrl;
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri!.ToString();
            LastBody = request.Content is null ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task SlackConnector_PostsTextToWebhook()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("ok") });
        var connector = new SlackWebhookConnector(new StubFactory(handler));
        var context = new ConnectorContext
        {
            Config = JsonDocument.Parse("{\"text\":\"Đơn mới từ An\"}"),
            InputFacts = new FactBag(),
            Credentials = new Dictionary<string, string>
                { ["webhookUrl"] = "https://hooks.slack.com/services/T/B/xyz" },
            TenantId = "default", CorrelationId = null
        };
        ConnectorResult result = await connector.ExecuteAsync(context, default);
        Assert.True(result.Success);
        // Connector serializes with default JSON escaping (\u0110…); parse it.
        using JsonDocument payload = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("Đơn mới từ An", payload.RootElement.GetProperty("text").GetString());
        Assert.Equal("https://hooks.slack.com/services/T/B/xyz", handler.LastUrl);
    }

    [Fact]
    public async Task SmtpConnector_SendsThroughLocalSmtpServer()
    {
        using var server = new MiniSmtpServer();
        var sender = new MuonroiConnectorNotificationSender(new SingleRegistry(
            new Muonroi.Integration.Connectors.Email.SmtpConnector()));
        var credential = new TenantCredential
            { Id = 1, TenantId = "default", Name = "SMTP local", Type = "smtp", Last4 = "1234" };
        var values = new Dictionary<string, string>
        {
            ["host"] = "127.0.0.1", ["port"] = server.Port.ToString(),
            ["username"] = "", ["password"] = "",
            ["fromAddress"] = "shop@example.com", ["fromName"] = "Muonroi Store"
        };
        NotificationSendResult result = await sender.SendEmailAsync(
            "default", credential, values, "an@example.com",
            "Ưu đãi VIP", "Chào An, coupon VIP15!", default);
        Assert.True(result.Success, result.Error);
        string received = await server.WaitForMessageAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("an@example.com", received);
        Assert.Contains("VIP15", received);
    }

    private sealed class SingleRegistry(IServiceTaskConnector connector) : IConnectorRegistry
    {
        public IServiceTaskConnector? Resolve(string connectorType) =>
            string.Equals(connectorType, connector.Metadata.Type,
                StringComparison.OrdinalIgnoreCase) ? connector : null;
        public IReadOnlyList<ConnectorMetadata> ListAvailable() => [connector.Metadata];
    }

    /// <summary>Minimal SMTP server: greeting, EHLO, MAIL/RCPT, DATA, QUIT.
    /// Enough for MailKit without STARTTLS/AUTH advertisements.</summary>
    private sealed class MiniSmtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task<string> _message;
        public int Port { get; }

        public MiniSmtpServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _message = Task.Run(AcceptAsync);
        }

        private async Task<string> AcceptAsync()
        {
            using TcpClient client = await _listener.AcceptTcpClientAsync();
            using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var writer = new StreamWriter(stream, Encoding.ASCII) { AutoFlush = true };
            await writer.WriteLineAsync("220 localhost MiniSMTP");
            var data = new StringBuilder();
            bool inData = false;
            while (await reader.ReadLineAsync() is { } line)
            {
                if (inData)
                {
                    if (line == ".")
                    {
                        inData = false;
                        await writer.WriteLineAsync("250 OK queued");
                    }
                    else data.AppendLine(line);
                    continue;
                }
                string verb = line.Split(' ')[0].ToUpperInvariant();
                switch (verb)
                {
                    case "EHLO": case "HELO":
                        await writer.WriteLineAsync("250-localhost");
                        await writer.WriteLineAsync("250 OK");
                        break;
                    case "MAIL": case "RCPT": case "RSET":
                        data.AppendLine(line);
                        await writer.WriteLineAsync("250 OK");
                        break;
                    case "DATA":
                        inData = true;
                        await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                        break;
                    case "QUIT":
                        await writer.WriteLineAsync("221 Bye");
                        return data.ToString();
                    default:
                        await writer.WriteLineAsync("250 OK");
                        break;
                }
            }
            return data.ToString();
        }

        public async Task<string> WaitForMessageAsync(TimeSpan timeout)
        {
            Task completed = await Task.WhenAny(_message, Task.Delay(timeout));
            Assert.Same(_message, completed);
            return await _message;
        }

        public void Dispose() => _listener.Stop();
    }
}

/// <summary>Campaign sends real email when SMTP credential exists (fake
/// sender substituted in DI), outbox note otherwise.</summary>
public sealed class CampaignVaultFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"muonroi-campaign-{Guid.NewGuid():N}.db");
    public FakeNotificationSender Sender { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
        builder.UseSetting("Schedule:Enabled", "false");
        builder.UseSetting("ApiKey", "test-api-key");
        builder.UseEnvironment("Development");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<INotificationSender>();
            services.AddSingleton<INotificationSender>(Sender);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }
}

public sealed class CampaignVaultTests(CampaignVaultFactory factory)
    : IClassFixture<CampaignVaultFactory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new WebApplicationFactoryClientOptions { HandleCookies = false });

    [Fact]
    public async Task Campaign_OutboxWithoutSmtp_RealEmailWithSmtp()
    {
        HttpResponseMessage login = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        string token = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;

        async Task<JsonElement> RunCampaignAsync()
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/studio/campaigns/run");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = JsonContent.Create(new
            {
                tenantId = "default",
                graph = StudioDefaults.CampaignTemplate()
            });
            HttpResponseMessage res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadFromJsonAsync<JsonElement>();
        }

        JsonElement before = await RunCampaignAsync();
        Assert.Equal(0, before.GetProperty("sentReal").GetInt32());
        Assert.Contains("chưa có khoá email SMTP", before.GetProperty("note").GetString());
        Assert.Empty(factory.Sender.Sent);

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/studio/credentials"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = JsonContent.Create(new
            {
                name = "SMTP campaign", type = "smtp",
                values = new { host = "smtp.example.com", port = "587",
                    username = "shop@example.com", password = "pw-123456",
                    fromAddress = "shop@example.com" }
            });
            HttpResponseMessage res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        }

        JsonElement after = await RunCampaignAsync();
        Assert.True(after.GetProperty("sentReal").GetInt32() >= 1);
        Assert.Contains("gửi thật", after.GetProperty("note").GetString());
        Assert.NotEmpty(factory.Sender.Sent);
        Assert.All(factory.Sender.Sent, s => Assert.Equal("email", s.Channel));
    }
}
