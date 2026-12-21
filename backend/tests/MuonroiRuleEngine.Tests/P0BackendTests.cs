#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MuonroiRuleEngine.Api.Logging;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P0 backend fixes: tenant-isolated system logs (401 anonymous), AuthZ
/// compare requires login, one plan source of truth (guest trial = Free,
/// license tier labelled separately), ISO-8601 UTC "Z" timestamps, VND
/// guest seed, ops-recipient automation template without example.com.
/// </summary>
public sealed class P0BackendTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> SendAsync(
        HttpClient client, HttpMethod method, string url,
        object? body = null, string? token = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage res = await client.SendAsync(req);
        string raw = await res.Content.ReadAsStringAsync();
        JsonElement parsed = string.IsNullOrWhiteSpace(raw)
            ? default : JsonDocument.Parse(raw).RootElement.Clone();
        return (res.StatusCode, parsed, raw);
    }

    private async Task<(string Token, string TenantId, JsonElement User)> GuestAsync()
    {
        HttpClient client = factory.CreateClient();
        var (status, body, _) = await SendAsync(client, HttpMethod.Post,
            "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        JsonElement user = body.GetProperty("user");
        return (body.GetProperty("token").GetString()!,
            user.GetProperty("tenantId").GetString()!, user);
    }

    private async Task<string> LoginAsync(string email, string password)
    {
        HttpClient client = factory.CreateClient();
        var (status, body, _) = await SendAsync(client, HttpMethod.Post,
            "/api/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("token").GetString()!;
    }

    // ── 1. Log isolation ─────────────────────────────────────────────────

    [Fact]
    public void LogRingBuffer_Query_IsTenantIsolated()
    {
        var buffer = new LogRingBuffer(capacity: 50);
        var props = new Dictionary<string, string>();
        buffer.Add(new LogEntry(DateTime.UtcNow, "Information", "Cat",
            "hello from A", props, TenantId: "tenant-a"));
        buffer.Add(new LogEntry(DateTime.UtcNow, "Information", "Cat",
            "hello from B", props, TenantId: "tenant-b"));
        buffer.Add(new LogEntry(DateTime.UtcNow, "Information", "Cat",
            "system boot", props, TenantId: null));

        var a = buffer.Query(null, null, 50, tenantId: "tenant-a");
        Assert.Single(a);
        Assert.Equal("hello from A", a[0].Message);

        // Untagged system entries never leak to a tenant session.
        Assert.Empty(buffer.Query(null, "system", 50, tenantId: "tenant-a"));
        // Host (allTenants) sees everything.
        Assert.Equal(3, buffer.Query(null, null, 50, allTenants: true).Count);
    }

    [Fact]
    public async Task Logs_Anonymous401_GuestSeesOnlyOwnTenant_HostSeesAll()
    {
        HttpClient anon = factory.CreateClient();
        var (anonStatus, _, _) = await SendAsync(anon, HttpMethod.Get,
            "/api/studio/logs?take=50");
        Assert.Equal(HttpStatusCode.Unauthorized, anonStatus);

        var (tokenA, tenantA, _) = await GuestAsync();
        var (tokenB, _, _) = await GuestAsync();
        HttpClient client = factory.CreateClient();

        // Guest A finds its own tagged entries (guest creation is logged
        // with the tenant id), and every entry belongs to tenant A.
        var (statusA, logsA, _) = await SendAsync(client, HttpMethod.Get,
            $"/api/studio/logs?take=100&q={tenantA}", token: tokenA);
        Assert.Equal(HttpStatusCode.OK, statusA);
        Assert.True(logsA.GetProperty("count").GetInt32() >= 1);
        Assert.All(logsA.GetProperty("entries").EnumerateArray(), e =>
            Assert.Equal(tenantA, e.GetProperty("tenantId").GetString()));

        // Guest B searching for tenant A's id sees nothing of A's.
        var (statusB, logsB, _) = await SendAsync(client, HttpMethod.Get,
            $"/api/studio/logs?take=100&q={tenantA}", token: tokenB);
        Assert.Equal(HttpStatusCode.OK, statusB);
        Assert.Equal(0, logsB.GetProperty("count").GetInt32());

        // Host sees tenant A's entries too.
        string host = await LoginAsync("host@muonroi.com", "Host@12345");
        var (statusH, logsH, _) = await SendAsync(client, HttpMethod.Get,
            $"/api/studio/logs?take=100&q={tenantA}", token: host);
        Assert.Equal(HttpStatusCode.OK, statusH);
        Assert.True(logsH.GetProperty("count").GetInt32() >= 1);
        Assert.Equal("all-tenants", logsH.GetProperty("scope").GetString());
    }

    // ── 2. AuthZ compare requires login ──────────────────────────────────

    [Fact]
    public async Task AuthzEvaluate_Anonymous401_NoAllowVerdict()
    {
        HttpClient anon = factory.CreateClient();
        var (status, _, raw) = await SendAsync(anon, HttpMethod.Post,
            "/api/rule-depth/authz/evaluate", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.DoesNotContain("authzAllowed", raw);
        Assert.DoesNotContain("sessionAllowed", raw);
    }

    // ── 3. One plan source of truth ──────────────────────────────────────

    [Fact]
    public async Task GuestTrial_PlanIsFreeTrialEverywhere_LicenseTierSeparate()
    {
        var (token, _, user) = await GuestAsync();
        Assert.Equal("Free", user.GetProperty("plan").GetString());
        Assert.True(user.GetProperty("isTrial").GetBoolean());
        Assert.Contains("dùng thử", user.GetProperty("planLabelVi").GetString());
        Assert.Equal("VND", user.GetProperty("currency").GetString());

        HttpClient client = factory.CreateClient();
        var (dashStatus, dash, _) = await SendAsync(client, HttpMethod.Get,
            "/api/admin/dashboard", token: token);
        Assert.Equal(HttpStatusCode.OK, dashStatus);
        Assert.Equal("Free", dash.GetProperty("edition").GetString());
        Assert.Equal("Free", dash.GetProperty("plan").GetString());
        Assert.True(dash.GetProperty("isTrial").GetBoolean());
        // License tier exists but under its own label, never as the plan.
        Assert.True(dash.TryGetProperty("licenseTier", out _));
        Assert.Contains("Giấy phép máy chủ",
            dash.GetProperty("licenseTierLabelVi").GetString());

        var (billStatus, bill, _) = await SendAsync(client, HttpMethod.Get,
            "/api/billing/me", token: token);
        Assert.Equal(HttpStatusCode.OK, billStatus);
        Assert.Equal("Free",
            bill.GetProperty("subscription").GetProperty("plan").GetString());
        Assert.Equal("Free",
            bill.GetProperty("plan").GetProperty("key").GetString());
        Assert.True(bill.GetProperty("isTrial").GetBoolean());

        var (actStatus, act, _) = await SendAsync(client, HttpMethod.Post,
            "/api/ui/activation-token", new { }, token);
        Assert.Equal(HttpStatusCode.OK, actStatus);
        Assert.Equal("Free", act.GetProperty("plan").GetString());
        Assert.True(act.TryGetProperty("licenseTier", out _));
    }

    // ── 4. ISO-8601 UTC timestamps ───────────────────────────────────────

    [Fact]
    public void UtcConverter_UnspecifiedKind_WritesZ()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new UtcDateTimeJsonConverter());
        options.Converters.Add(new UtcDateTimeOffsetJsonConverter());
        var unspecified = new DateTime(2026, 12, 21, 10, 30, 0,
            DateTimeKind.Unspecified);
        string json = JsonSerializer.Serialize(
            new { at = unspecified, maybe = (DateTime?)unspecified }, options);
        Assert.Contains("2026-12-21T10:30:00", json);
        Assert.Contains("Z\"", json);
        Assert.DoesNotContain("+00:00", json);
    }

    [Fact]
    public async Task ApiTimestamps_EndWithZ()
    {
        var (token, _, _) = await GuestAsync();
        HttpClient client = factory.CreateClient();

        var (_, me, _) = await SendAsync(client, HttpMethod.Get,
            "/api/auth/me", token: token);
        string demoExpires = me.GetProperty("user")
            .GetProperty("demoExpiresAt").GetString()!;
        Assert.EndsWith("Z", demoExpires);

        var (_, bill, _) = await SendAsync(client, HttpMethod.Get,
            "/api/billing/me", token: token);
        Assert.EndsWith("Z", bill.GetProperty("subscription")
            .GetProperty("currentPeriodEnd").GetString());
        Assert.EndsWith("Z", bill.GetProperty("usage")
            .GetProperty("periodStart").GetString());

        string host = await LoginAsync("host@muonroi.com", "Host@12345");
        var (_, logs, _) = await SendAsync(client, HttpMethod.Get,
            "/api/studio/logs?take=5", token: host);
        Assert.All(logs.GetProperty("entries").EnumerateArray(), e =>
            Assert.EndsWith("Z", e.GetProperty("timeUtc").GetString()));
    }

    // ── 5. VND guest seed ────────────────────────────────────────────────

    [Fact]
    public async Task GuestSeed_ProductsAndCustomersInVndScale()
    {
        var (token, tenantId, _) = await GuestAsync();
        HttpClient client = factory.CreateClient();
        var (status, records, _) = await SendAsync(client, HttpMethod.Get,
            $"/api/dynamic/products?tenantId={tenantId}", token: token);
        Assert.Equal(HttpStatusCode.OK, status);
        var items = records.ValueKind == JsonValueKind.Array
            ? records.EnumerateArray().ToList()
            : records.GetProperty("items").EnumerateArray().ToList();
        Assert.NotEmpty(items);
        string raw = records.GetRawText();
        Assert.Contains("600000", raw);
        Assert.Contains("VND", raw);
    }

    // ── 6. Automation template: ops recipient, VND threshold ────────────

    [Fact]
    public async Task AutomationTemplate_OpsRecipient_VndThreshold_NoExampleCom()
    {
        HttpClient client = factory.CreateClient();
        var (status, templates, raw) = await SendAsync(client, HttpMethod.Get,
            "/api/studio/workflow-templates");
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement automation = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "automation");
        string graphRaw = automation.GetProperty("graph").GetRawText();
        Assert.DoesNotContain("example.com", graphRaw);
        Assert.Contains(StudioDefaults.OpsSampleEmail, graphRaw);
        Assert.Contains("500000", graphRaw);
        Assert.Contains("500.000đ", automation.GetProperty("description").GetString());
        Assert.DoesNotContain("Render", raw);
    }
}
