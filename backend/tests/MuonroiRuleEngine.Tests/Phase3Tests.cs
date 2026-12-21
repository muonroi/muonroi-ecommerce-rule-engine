#pragma warning disable MBB001, MBB002 // tests: direct DateTime/JsonSerializer use
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>Phase 3 unit tests: cron, SSRF guard, HTTP node, AI builder stub.</summary>
public sealed class Phase3UnitTests
{
    [Theory]
    [InlineData("*/15 * * * *", "2026-12-21T03:07:00Z", "2026-12-21T03:15:00Z")] // every 15 min
    [InlineData("0 9 * * *", "2026-12-21T01:00:00Z", "2026-12-21T02:00:00Z")]    // 09:00 Bangkok = 02:00Z
    [InlineData("0 9 * * *", "2026-12-21T03:00:00Z", "2026-12-22T02:00:00Z")]    // next day
    [InlineData("30 8 * * 1", "2026-12-21T02:00:00Z", "2026-12-28T01:30:00Z")]   // Mondays 08:30 Bangkok
    [InlineData("0 0 1 * *", "2026-12-21T00:00:00Z", "2026-12-31T17:00:00Z")]    // 1st 00:00 Bangkok
    [InlineData("0 9-17/2 * * *", "2026-12-21T03:30:00Z", "2026-12-21T04:00:00Z")] // range+step: 11:00 Bangkok
    public void Cron_NextOccurrence(string cron, string from, string expected)
    {
        Assert.True(CronSchedule.TryParse(cron, out CronSchedule? schedule, out _));
        DateTime? next = schedule!.NextOccurrenceUtc(DateTime.Parse(from).ToUniversalTime());
        Assert.Equal(DateTime.Parse(expected).ToUniversalTime(), next);
    }

    [Theory]
    [InlineData("")]
    [InlineData("* * * *")]
    [InlineData("61 * * * *")]
    [InlineData("0 25 * * *")]
    [InlineData("abc * * * *")]
    [InlineData("*/0 * * * *")]
    public void Cron_Invalid_Rejected(string cron) =>
        Assert.False(CronSchedule.TryParse(cron, out _, out string? error), error);

    [Fact]
    public void Cron_FromChoices_MatchesUi()
    {
        Assert.Equal("*/30 * * * *", CronSchedule.FromChoices("everyMinutes", 30, null, null));
        Assert.Equal("0 9 * * *", CronSchedule.FromChoices("daily", null, "09:00", null));
        Assert.Equal("30 8 * * 1", CronSchedule.FromChoices("weekly", null, "08:30", 1));
        Assert.Contains("hằng ngày lúc 09:00",
            CronSchedule.DescribeChoices("daily", null, "09:00", null));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.16.1.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)] // cloud metadata
    [InlineData("100.64.1.1", false)]      // CGNAT
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Ssrf_PublicAddressCheck(string ip, bool expected) =>
        Assert.Equal(expected, HttpNodeExecutor.IsPublicAddress(IPAddress.Parse(ip)));

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpNodeExecutor Executor(
        HttpMessageHandler handler, bool allowPrivate = false, IPAddress[]? resolved = null) =>
        new(new StubFactory(handler), allowPrivate,
            (_, _) => Task.FromResult(resolved ?? [IPAddress.Parse("93.184.216.34")]));

    [Fact]
    public async Task HttpNode_BlocksPrivateTarget()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        HttpNodeExecutor executor = Executor(handler);
        HttpNodeExecutor.Result result = await executor.ExecuteAsync(
            new HttpNodeExecutor.NodeConfig("GET", "http://127.0.0.1:8080/admin", null, null, 5, 0, false),
            new Dictionary<string, object?>(), CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("SSRF", result.Error);
        Assert.Empty(handler.Urls); // never sent

        // DNS name resolving to a private address is blocked too.
        HttpNodeExecutor dnsExecutor = Executor(handler, resolved: [IPAddress.Parse("10.1.2.3")]);
        HttpNodeExecutor.Result dnsResult = await dnsExecutor.ExecuteAsync(
            new HttpNodeExecutor.NodeConfig("GET", "https://evil.example.com/", null, null, 5, 0, false),
            new Dictionary<string, object?>(), CancellationToken.None);
        Assert.False(dnsResult.Success);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task HttpNode_Success_SubstitutesFacts_AndFlattensJson()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"orderId":42}""", Encoding.UTF8, "application/json")
        });
        HttpNodeExecutor executor = Executor(handler);
        var facts = new Dictionary<string, object?> { ["name"] = "An", ["total"] = 250m };
        HttpNodeExecutor.Result result = await executor.ExecuteAsync(
            new HttpNodeExecutor.NodeConfig("POST", "https://api.example.com/hook?name={{name}}",
                "X-Total: {{total}}", """{"total":{{total}}}""", 5, 0, false),
            facts, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(200, result.StatusCode);
        Assert.Contains("name=An", handler.Urls[0]);
        HttpNodeExecutor.FlattenJsonResponse(result.Body, facts);
        Assert.Equal(42m, facts["http_orderId"]);
        Assert.Equal(true, facts["http_ok"]);
    }

    [Fact]
    public async Task HttpNode_RedirectToPrivate_IsBlocked()
    {
        var handler = new StubHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.Redirect);
            res.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
            return res;
        });
        HttpNodeExecutor executor = Executor(handler);
        HttpNodeExecutor.Result result = await executor.ExecuteAsync(
            new HttpNodeExecutor.NodeConfig("GET", "https://api.example.com/start", null, null, 5, 0, false),
            new Dictionary<string, object?>(), CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("SSRF", result.Error);
        Assert.Single(handler.Urls); // redirect target never requested
    }

    [Fact]
    public async Task AiBuilder_WithoutKey_NotConfigured()
    {
        var config = new ConfigurationBuilder().Build();
        var builder = new AiWorkflowBuilder(
            new StubFactory(new StubHandler(_ => new HttpResponseMessage())), config);
        AiWorkflowBuilder.BuildResult result = await builder.BuildAsync("làm gì đó", CancellationToken.None);
        Assert.False(result.Configured);
        Assert.Contains("AI_API_KEY", result.Error);
    }

    [Fact]
    public async Task AiBuilder_StubLlm_ReturnsValidatedDraft()
    {
        string graphJson = JsonSerializer.Serialize(StudioDefaults.AutomationTemplate(),
            SeedData.JsonOptions);
        string llmContent = $$"""{"name":"Thông báo đơn lớn","description":"Webhook","explanation":"1. Nhận webhook. 2. Kiểm tra.","graph":{{graphJson}}}""";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = llmContent } } }
                }), Encoding.UTF8, "application/json")
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AI_API_KEY"] = "test-key" })
            .Build();
        var builder = new AiWorkflowBuilder(new StubFactory(handler), config);
        AiWorkflowBuilder.BuildResult result = await builder.BuildAsync(
            "Khi có đơn mới qua webhook, tổng trên 100 thì gọi API và thông báo", CancellationToken.None);
        Assert.True(result.Configured);
        Assert.True(result.Success, string.Join(";", result.Errors.Select(e => e.Message)));
        Assert.Equal("Thông báo đơn lớn", result.Name);
        Assert.Contains(result.Graph!.Nodes, n => n.Type == "webhook-trigger");
    }

    [Fact]
    public async Task AiBuilder_InvalidJson_RepairRoundTrip()
    {
        int calls = 0;
        string graphJson = JsonSerializer.Serialize(StudioDefaults.ScheduleTemplate(),
            SeedData.JsonOptions);
        string good = $$"""{"name":"Nhắc việc sáng","explanation":"1. Lịch.","graph":{{graphJson}}}""";
        var handler = new StubHandler(_ =>
        {
            calls++;
            string content = calls == 1 ? "xin lỗi tôi không biết" : good;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { content } } }
                    }), Encoding.UTF8, "application/json")
            };
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AI_API_KEY"] = "test-key" })
            .Build();
        var builder = new AiWorkflowBuilder(new StubFactory(handler), config);
        AiWorkflowBuilder.BuildResult result = await builder.BuildAsync(
            "Mỗi sáng nhắc việc", CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.True(result.Success);
    }

    [Fact]
    public void Validator_CatchesBadGraph_AndWarnsDisconnected()
    {
        var graph = new WorkflowGraph
        {
            Nodes =
            [
                new() { Id = "a", Type = "http-request", Label = "Gọi API", Config = new() },
                new() { Id = "b", Type = "notification", Label = "Thông báo", Config = new() }
            ],
            Edges = []
        };
        WorkflowValidator.Report report = WorkflowValidator.Validate(graph);
        Assert.False(report.Valid);
        Assert.Contains(report.Errors, e => e.Code == "missing-config" && e.Field == "url");
        Assert.Contains(report.Warnings, w => w.Code == "no-trigger");
    }
}

/// <summary>Phase 3 integration: webhook, run history, schedule, agent API, AI status.</summary>
public sealed class Phase3Factory : WebApplicationFactory<Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"muonroi-p3-{Guid.NewGuid():N}.db");
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
        builder.UseSetting("Schedule:Enabled", "false");
        builder.UseSetting("AgentApiKey", "test-agent-key");
        builder.UseEnvironment("Development");
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }
}

public sealed class Phase3IntegrationTests(Phase3Factory factory) : IClassFixture<Phase3Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<JsonElement> TemplateGraphAsync(string key)
    {
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>("/api/studio/workflow-templates");
        return templates.EnumerateArray().First(t => t.GetProperty("key").GetString() == key)
            .GetProperty("graph").Clone();
    }

    [Fact]
    public async Task Webhook_Publish_PostPayload_RunHistoryWithSkippedBranch()
    {
        JsonElement graph = await TemplateGraphAsync("automation");
        string name = "Webhook test " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage saved = await _client.PostAsJsonAsync("/api/studio/workflows",
            new { tenantId = "default", name, status = "published", graph });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        JsonElement savedBody = await saved.Content.ReadFromJsonAsync<JsonElement>();
        string webhookPath = savedBody.GetProperty("webhookPath").GetString()!;
        Assert.StartsWith("/api/hooks/", webhookPath);

        // total 50.000đ < 500.000đ -> condition false -> notify skipped, end ran.
        HttpResponseMessage hook = await _client.PostAsJsonAsync(webhookPath,
            new { name = "Khách nhỏ", email = "nho@example.com", total = 50000 });
        Assert.Equal(HttpStatusCode.OK, hook.StatusCode);
        JsonElement hookBody = await hook.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("success", hookBody.GetProperty("status").GetString());
        Guid runId = hookBody.GetProperty("runId").GetGuid();

        JsonElement detail = await _client.GetFromJsonAsync<JsonElement>($"/api/studio/runs/{runId}");
        Assert.Equal("webhook", detail.GetProperty("triggerType").GetString());
        var steps = detail.GetProperty("steps").EnumerateArray().ToList();
        Assert.Contains(steps, s => s.GetProperty("nodeType").GetString() == "notification" &&
                                    s.GetProperty("status").GetString() == "skipped");
        Assert.DoesNotContain(steps, s =>
            s.GetProperty("nodeType").GetString() == "http-request");
        Assert.Contains(steps, s => s.GetProperty("nodeType").GetString() == "webhook-trigger" &&
                                    s.GetProperty("status").GetString() == "ran");
        Assert.Equal(50000m, detail.GetProperty("input").GetProperty("total").GetDecimal());

        JsonElement runs = await _client.GetFromJsonAsync<JsonElement>("/api/studio/runs?tenantId=default");
        Assert.Contains(runs.EnumerateArray(), r => r.GetProperty("id").GetGuid() == runId);

        // Unknown key -> 404; draft-only workflow does not respond.
        HttpResponseMessage unknown = await _client.PostAsJsonAsync(
            "/api/hooks/khong-ton-tai", new { total = 1 });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task ManualRun_RecordsHistory()
    {
        JsonElement graph = await TemplateGraphAsync("automation");
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/studio/runs/manual",
            new
            {
                tenantId = "default", name = "Chạy tay test", graph,
                record = new { name = "An", email = "an@example.com", total = 50000 }
            });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("success", body.GetProperty("status").GetString());
        Guid runId = body.GetProperty("runId").GetGuid();
        JsonElement detail = await _client.GetFromJsonAsync<JsonElement>($"/api/studio/runs/{runId}");
        Assert.Equal("manual", detail.GetProperty("triggerType").GetString());
        Assert.True(detail.GetProperty("steps").GetArrayLength() >= 4);
    }

    [Fact]
    public async Task Schedule_Publish_SetsNextRun_AndDueDetectionFires()
    {
        JsonElement graph = await TemplateGraphAsync("schedule");
        string name = "Lịch test " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage saved = await _client.PostAsJsonAsync("/api/studio/workflows",
            new { tenantId = "default", name, status = "published", graph });
        JsonElement savedBody = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(savedBody.GetProperty("nextRunAtUtc").ValueKind == JsonValueKind.Null);

        // Force due, then run one scheduler tick directly.
        using IServiceScope scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        WorkflowDefinition def = await db.Workflows.FirstAsync(w => w.Name == name);
        def.NextRunAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var scheduler = new WorkflowSchedulerService(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            factory.Services.GetRequiredService<
                Muonroi.Logging.Abstractions.IMLog<WorkflowSchedulerService>>());
        int fired = await scheduler.RunDueOnceAsync(DateTime.UtcNow, CancellationToken.None);
        Assert.True(fired >= 1);

        JsonElement runs = await _client.GetFromJsonAsync<JsonElement>("/api/studio/runs?tenantId=default&take=50");
        Assert.Contains(runs.EnumerateArray(), r =>
            r.GetProperty("workflowName").GetString() == name &&
            r.GetProperty("triggerType").GetString() == "schedule");

        // Next run advanced into the future: a second tick does not double-fire this workflow.
        using IServiceScope scope2 = factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<AppDbContext>();
        WorkflowDefinition after = await db2.Workflows.FirstAsync(w => w.Name == name);
        Assert.True(after.NextRunAtUtc > DateTime.UtcNow);
        Assert.NotNull(after.LastRunAtUtc);
    }

    [Fact]
    public async Task WorkflowManagement_DuplicateRenameDelete()
    {
        JsonElement graph = await TemplateGraphAsync("blank");
        string name = "Quản lý " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage saved = await _client.PostAsJsonAsync("/api/studio/workflows",
            new { tenantId = "default", name, status = "draft", graph });
        int id = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        HttpResponseMessage dup = await _client.PostAsync($"/api/studio/workflows/{id}/duplicate", null);
        Assert.Equal(HttpStatusCode.Created, dup.StatusCode);
        JsonElement dupBody = await dup.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("bản sao", dupBody.GetProperty("name").GetString());
        Assert.Equal("draft", dupBody.GetProperty("status").GetString());
        int dupId = dupBody.GetProperty("id").GetInt32();

        string renamed = name + " mới";
        HttpResponseMessage rename = await _client.PutAsJsonAsync(
            $"/api/studio/workflows/{id}/rename", new { name = renamed });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);

        HttpResponseMessage del = await _client.DeleteAsync($"/api/studio/workflows/{dupId}");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        HttpResponseMessage gone = await _client.GetAsync($"/api/studio/workflows/{dupId}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    private HttpRequestMessage AgentRequest(HttpMethod method, string path, object? body = null,
        string? key = "test-agent-key")
    {
        var request = new HttpRequestMessage(method, path);
        if (key is not null) request.Headers.Add("X-Api-Key", key);
        request.Headers.Add("X-Agent-Name", "test-agent");
        if (body is not null)
            request.Content = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    [Fact]
    public async Task ForwardedHeaders_ManifestBaseUrlIsHttpsBehindProxy()
    {
        // Render terminates TLS at its proxy: X-Forwarded-Proto/Host must
        // flow into generated URLs (webhookUrl/baseUrl), not plain http.
        HttpRequestMessage req = AgentRequest(HttpMethod.Get, "/api/agent/manifest");
        req.Headers.Add("X-Forwarded-Proto", "https");
        req.Headers.Add("X-Forwarded-Host", "muonroi-ecommerce-rule-engine.onrender.com");
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement manifest = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("https://muonroi-ecommerce-rule-engine.onrender.com",
            manifest.GetProperty("baseUrl").GetString());
    }

    [Fact]
    public async Task AgentApi_ManifestValidateCreateSimulateRun()
    {
        // No key -> 401.
        HttpResponseMessage noKey = await _client.SendAsync(
            AgentRequest(HttpMethod.Get, "/api/agent/manifest", key: null));
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

        HttpResponseMessage manifestRes = await _client.SendAsync(
            AgentRequest(HttpMethod.Get, "/api/agent/manifest"));
        Assert.Equal(HttpStatusCode.OK, manifestRes.StatusCode);
        JsonElement manifest = await manifestRes.Content.ReadFromJsonAsync<JsonElement>();
        var nodeTypes = manifest.GetProperty("nodes").EnumerateArray()
            .Select(n => n.GetProperty("type").GetString()).ToHashSet();
        foreach (string expected in new[]
                 { "webhook-trigger", "schedule-trigger", "http-request", "condition",
                   "notification", "createCoupon", "trigger", "end" })
            Assert.Contains(expected, nodeTypes);
        Assert.Equal(2, manifest.GetProperty("examples").GetArrayLength());

        JsonElement graph = await TemplateGraphAsync("automation");
        HttpResponseMessage validateRes = await _client.SendAsync(AgentRequest(
            HttpMethod.Post, "/api/agent/workflows/validate", new { graph }));
        JsonElement validation = await validateRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(validation.GetProperty("valid").GetBoolean());

        // Bad graph is caught with node/field pointers.
        var badGraph = new
        {
            workflow = "bad",
            metadata = new { templateType = "automation" },
            nodes = new[]
            {
                new { id = "h", type = "http-request", label = "Gọi API", order = 10, x = 0, y = 0,
                      config = new { method = "GET", url = "http://127.0.0.1/admin" } }
            },
            edges = Array.Empty<object>()
        };
        HttpResponseMessage badRes = await _client.SendAsync(AgentRequest(
            HttpMethod.Post, "/api/agent/workflows/validate", new { graph = badGraph }));
        JsonElement badValidation = await badRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(badValidation.GetProperty("valid").GetBoolean());
        Assert.Contains(badValidation.GetProperty("errors").EnumerateArray(),
            e => e.GetProperty("field").GetString() == "url");

        string name = "Agent tạo " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage createRes = await _client.SendAsync(AgentRequest(
            HttpMethod.Post, "/api/agent/workflows",
            new { name, description = "Do agent tạo", graph, publish = false }));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        JsonElement created = await createRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("draft", created.GetProperty("status").GetString());
        Assert.Equal("agent", created.GetProperty("createdBy").GetString());
        int id = created.GetProperty("id").GetInt32();
        Assert.Contains($"/studio.html?workflow={id}", created.GetProperty("studioUrl").GetString());

        HttpResponseMessage simRes = await _client.SendAsync(AgentRequest(
            HttpMethod.Post, $"/api/agent/workflows/{id}/simulate",
            new { facts = new { name = "An", total = 50 } }));
        Assert.Equal(HttpStatusCode.OK, simRes.StatusCode);

        HttpResponseMessage runRes = await _client.SendAsync(AgentRequest(
            HttpMethod.Post, $"/api/agent/workflows/{id}/run",
            new { facts = new { name = "An", email = "an@example.com", total = 50 } }));
        Assert.Equal(HttpStatusCode.OK, runRes.StatusCode);
        JsonElement runBody = await runRes.Content.ReadFromJsonAsync<JsonElement>();
        Guid runId = runBody.GetProperty("runId").GetGuid();

        HttpResponseMessage detailRes = await _client.SendAsync(
            AgentRequest(HttpMethod.Get, $"/api/agent/runs/{runId}"));
        JsonElement detail = await detailRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("agent", detail.GetProperty("createdBy").GetString());
        // Automation template is now webhook -> condition -> notify -> end
        // (no example.com HTTP step), so 4 steps.
        Assert.True(detail.GetProperty("steps").GetArrayLength() >= 4);
    }

    [Fact]
    public async Task AiStatus_WithoutKey_HonestState()
    {
        JsonElement status = await _client.GetFromJsonAsync<JsonElement>("/api/studio/ai/status");
        Assert.False(status.GetProperty("configured").GetBoolean());
        HttpResponseMessage build = await _client.PostAsJsonAsync(
            "/api/studio/ai/build-workflow", new { prompt = "Mỗi sáng nhắc việc" });
        Assert.Equal(HttpStatusCode.OK, build.StatusCode);
        JsonElement body = await build.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("configured").GetBoolean());
    }

    [Fact]
    public async Task LogsEndpoint_ReturnsMaskedStructuredEntries()
    {
        // Anonymous is 401 now (P0: tenant-isolated log viewer).
        HttpResponseMessage anon = await _client.GetAsync("/api/studio/logs?take=50");
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        // Host admin sees all tenants' entries, still masked.
        await _client.GetAsync("/api/studio/workflow-templates");
        JsonElement login = await (await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "host@muonroi.com", password = "Host@12345" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/studio/logs?take=50");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", login.GetProperty("token").GetString());
        JsonElement logs = await (await _client.SendAsync(req))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(logs.GetProperty("count").GetInt32() > 0);
        string raw = logs.GetRawText();
        Assert.DoesNotContain("test-agent-key", raw);
    }

    [Fact]
    public async Task StudioPage_HasPhase3EntryPoints()
    {
        string html = await _client.GetStringAsync("/studio.html");
        Assert.Contains("Tạo workflow mới", html);
        Assert.Contains("Lịch sử chạy", html);
        Assert.Contains("Mô tả bằng lời", html);
        // Studio editor is the OSS Web Components from ui-engine, no
        // hand-written canvas/palette/config modules anymore.
        Assert.Contains("<mu-workflow-canvas", html);
        Assert.Contains("<mu-node-palette", html);
        Assert.Contains("<mu-properties-panel", html);
        Assert.Contains("<mu-app-shell", html);
        Assert.DoesNotContain("canvas.js", html);
        // Frontend is ES modules built from frontend/src into wwwroot;
        // the @muonroi/ui-engine-* SDK resolves via importmap to /vendor.
        Assert.Contains("type=\"importmap\"", html);
        Assert.Contains("@muonroi/ui-engine-client", html);
        Assert.Contains("/vendor/ui-engine-client/index.js", html);
        Assert.Contains("@muonroi/ui-engine-components", html);
        Assert.Contains("/main.js", html);
        string utils = await _client.GetStringAsync("/workflow-utils.js");
        Assert.Contains("webhook-trigger", utils);
        Assert.Contains("http-request", utils);
        Assert.Contains("TRIGGER_TYPES", utils);
        Assert.Contains("NO_OUTPUT_TYPES", utils);
        // Phase 0: Studio loads the shared contract via the contract package.
        Assert.Contains("@muonroi/ui-engine-contract", utils);
        Assert.Contains("loadContract", utils);
        string editor = await _client.GetStringAsync("/workflow-editor.js");
        Assert.Contains("mu-workflow-canvas", editor);
        Assert.Contains("lockedTypes", editor);
        string vendorCanvas = await _client.GetStringAsync("/vendor/ui-engine-components/mu-workflow-canvas.js");
        Assert.Contains("lockedTypes", vendorCanvas);
        Assert.Contains("nodeStates", vendorCanvas);
        // Phase 3: activation/license go through the client SDK.
        string api = await _client.GetStringAsync("/api.js");
        Assert.Contains("createMuonroiClient", api);
        Assert.Contains("__muonroiActivation", api);
        string vendor = await _client.GetStringAsync("/vendor/ui-engine-client/client.js");
        Assert.Contains("createMuonroiClient", vendor);
    }
}

/// <summary>IMLog masking: api-key-like values must never reach log output.</summary>
public sealed class LoggingMaskingTests
{
    [Fact]
    public void Masker_RedactsSecrets()
    {
        var masker = new Muonroi.Logging.Masking.MLogMasker(
            new Muonroi.Logging.Masking.MLogMaskingOptions());
        string masked = masker.MaskText(
            "login failed password=hunter2 apiKey=sk-live-123456 Authorization: Bearer abc.def.ghi");
        Assert.DoesNotContain("hunter2", masked);
        Assert.DoesNotContain("sk-live-123456", masked);
        Assert.DoesNotContain("abc.def.ghi", masked);
        Assert.Contains("***", masked);
    }

    [Fact]
    public void RingBuffer_StoresMaskedEntries()
    {
        var buffer = new MuonroiRuleEngine.Api.Logging.LogRingBuffer(capacity: 10);
        var masker = new Muonroi.Logging.Masking.MLogMasker(
            new Muonroi.Logging.Masking.MLogMaskingOptions());
        using var provider = new MuonroiRuleEngine.Api.Logging.RingBufferLogProvider(buffer, masker);
        Microsoft.Extensions.Logging.ILogger logger = provider.CreateLogger("Test.Category");
        logger.Log(Microsoft.Extensions.Logging.LogLevel.Information, 0,
            new[] { new KeyValuePair<string, object?>("ApiKey", "sk-secret-value") },
            null, (state, _) => "agent called with apiKey=sk-secret-value");
        // Untagged entry: host scope (allTenants) only — tenant queries
        // must not see it (P0 log isolation).
        var entries = buffer.Query(null, null, 10, allTenants: true);
        Assert.Single(entries);
        Assert.DoesNotContain("sk-secret-value", entries[0].Message);
        Assert.DoesNotContain("sk-secret-value",
            string.Join(" ", entries[0].Properties.Values));
    }
}
