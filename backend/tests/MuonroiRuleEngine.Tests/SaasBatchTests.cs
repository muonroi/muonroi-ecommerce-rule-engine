#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// SaaS batch: per-visitor demo session isolation + TTL cleanup, billing
/// plans/quota/simulated checkout, host impersonation (audited), org units
/// with inherited permissions.
/// </summary>
public sealed class SaasBatchTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(
        HttpMethod method, string url, object? body = null, string? token = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage res = await _client.SendAsync(req);
        string raw = await res.Content.ReadAsStringAsync();
        JsonElement parsed = string.IsNullOrWhiteSpace(raw)
            ? default : JsonDocument.Parse(raw).RootElement.Clone();
        return (res.StatusCode, parsed);
    }

    private async Task<string> LoginAsync(string email, string password)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/auth/login",
            new { email, password });
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("token").GetString()!;
    }

    private async Task<(string Token, string TenantId, JsonElement User)> GuestAsync()
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        JsonElement user = body.GetProperty("user");
        Assert.True(user.GetProperty("isGuest").GetBoolean());
        Assert.True(user.GetProperty("isDemoSession").GetBoolean());
        string tenantId = user.GetProperty("tenantId").GetString()!;
        Assert.StartsWith("demo-", tenantId);
        return (body.GetProperty("token").GetString()!, tenantId, user);
    }

    private static object MinimalGraph(string name) => new
    {
        workflow = name,
        nodes = new object[]
        {
            new
            {
                id = "trigger", type = "trigger", label = "Bắt đầu", order = 1,
                x = 0, y = 0, config = new { triggerKind = "manual" },
                metadata = new Dictionary<string, string>()
            },
            new
            {
                id = "end", type = "end", label = "Kết thúc", order = 2,
                x = 200, y = 0, config = new { },
                metadata = new Dictionary<string, string>()
            }
        },
        edges = new[] { new { from = "trigger", to = "end", kind = "dependsOn" } },
        metadata = new Dictionary<string, string> { ["templateType"] = "automation" }
    };

    [Fact]
    public async Task GuestSessions_AreIsolated_AndSeeded()
    {
        var (tokenA, tenantA, _) = await GuestAsync();
        var (tokenB, tenantB, _) = await GuestAsync();
        Assert.NotEqual(tenantA, tenantB);

        // Seed clone present for both (workflows + CRUD + PDF template).
        var (_, workflowsA) = await SendAsync(HttpMethod.Get,
            $"/api/studio/workflows?tenantId={tenantA}", token: tokenA);
        Assert.True(workflowsA.GetArrayLength() >= 2);
        var (_, recordsA) = await SendAsync(HttpMethod.Get,
            "/api/dynamic/products?tenantId=default", token: tokenA);
        Assert.Equal(3, recordsA.GetArrayLength());

        // A creates a workflow; B must not see it even asking for A's tenant.
        var (saveStatus, _) = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
            new
            {
                tenantId = tenantA, name = "Workflow riêng của A",
                status = "draft", graph = MinimalGraph("a")
            }, tokenA);
        Assert.Equal(HttpStatusCode.Created, saveStatus);

        var (_, workflowsSeenByB) = await SendAsync(HttpMethod.Get,
            $"/api/studio/workflows?tenantId={tenantA}", token: tokenB);
        Assert.DoesNotContain(workflowsSeenByB.EnumerateArray(),
            w => w.GetProperty("name").GetString() == "Workflow riêng của A");

        // Anonymous cannot read a guest workspace at all. (Fresh client
        // without the guest session cookie the factory client retained.)
        using HttpClient anon = factory.CreateClient(
            new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            { HandleCookies = false });
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.GetAsync($"/api/studio/workflows?tenantId={tenantA}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.GetAsync($"/api/dynamic/products?tenantId={tenantA}")).StatusCode);

        // Shared demo tenant untouched by guest writes.
        string demo = await LoginAsync("demo@muonroi.com", "Demo@12345");
        var (_, demoWorkflows) = await SendAsync(HttpMethod.Get,
            "/api/studio/workflows?tenantId=default", token: demo);
        Assert.DoesNotContain(demoWorkflows.EnumerateArray(),
            w => w.GetProperty("name").GetString() == "Workflow riêng của A");
    }

    [Fact]
    public async Task GuestSession_TtlCleanup_DeletesEverything()
    {
        var (token, tenantId, _) = await GuestAsync();
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Shop shop = await db.Shops.FirstAsync(s => s.TenantId == tenantId);
        shop.DemoExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        shop.DemoLastSeenAt = DateTime.UtcNow.AddHours(-3);
        await db.SaveChangesAsync();

        // Expired session is rejected even before the sweep.
        var (meStatus, _) = await SendAsync(HttpMethod.Get, "/api/auth/me", token: token);
        Assert.Equal(HttpStatusCode.Unauthorized, meStatus);

        int swept = await DemoSessionService.CleanupExpiredAsync(
            db, DateTime.UtcNow);
        Assert.True(swept >= 1);
        Assert.False(await db.Shops.AnyAsync(s => s.TenantId == tenantId));
        Assert.False(await db.Users.AnyAsync(u => u.TenantId == tenantId));
        Assert.False(await db.Workflows.AnyAsync(w => w.TenantId == tenantId));
        Assert.False(await db.DynamicRecords.AnyAsync(r => r.TenantId == tenantId));
        Assert.False(await db.PdfTemplates.AnyAsync(t => t.TenantId == tenantId));
        Assert.False(await db.OrgUnits.AnyAsync(o => o.TenantId == tenantId));
        Assert.False(await db.Subscriptions.AnyAsync(s => s.TenantId == tenantId));
    }

    [Fact]
    public async Task Billing_QuotaBlocksSoft_AndSimulatedCheckoutUpgrades()
    {
        var (token, tenantId, _) = await GuestAsync();

        var (meStatus, me) = await SendAsync(HttpMethod.Get, "/api/billing/me", token: token);
        Assert.Equal(HttpStatusCode.OK, meStatus);
        Assert.True(me.GetProperty("simulated").GetBoolean());
        Assert.Equal("Free", me.GetProperty("plan").GetProperty("key").GetString());
        Assert.Equal(5, me.GetProperty("plan").GetProperty("maxWorkflows").GetInt32());

        // P6-C: 2 seed workflows do not eat quota; Free allows 5 user
        // workflows -> 5 OK, 6th blocked soft.
        Assert.Equal(0, me.GetProperty("usage").GetProperty("workflows").GetInt32());
        Assert.Equal(2, me.GetProperty("usage").GetProperty("seedWorkflows").GetInt32());
        Assert.Equal(0, me.GetProperty("invoices").GetArrayLength());
        for (int i = 1; i <= 5; i++)
        {
            var (status, _) = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
                new
                {
                    tenantId, name = $"Workflow quota {i}", status = "draft",
                    graph = MinimalGraph($"q{i}")
                }, token);
            Assert.Equal(HttpStatusCode.Created, status);
        }
        var (blockedStatus, blocked) = await SendAsync(HttpMethod.Post,
            "/api/studio/workflows",
            new
            {
                tenantId, name = "Workflow quota thừa", status = "draft",
                graph = MinimalGraph("qx")
            }, token);
        Assert.Equal(HttpStatusCode.Forbidden, blockedStatus);
        Assert.Contains("hạn mức", blocked.GetProperty("error").GetString());
        Assert.Contains("Gói & thanh toán", blocked.GetProperty("error").GetString());

        // Simulated checkout to Pro: invoice recorded, quota lifted.
        var (checkoutStatus, checkout) = await SendAsync(HttpMethod.Post,
            "/api/billing/checkout", new { plan = "Pro" }, token);
        Assert.Equal(HttpStatusCode.OK, checkoutStatus);
        Assert.True(checkout.GetProperty("simulated").GetBoolean());
        // Billing is VND end-to-end: Pro = 449.000đ/tháng, never $19.
        Assert.Contains("449.000đ/tháng",
            checkout.GetProperty("message").GetString());
        Assert.DoesNotContain("$", checkout.GetProperty("message").GetString());
        Assert.Equal(449_000m, checkout.GetProperty("invoice")
            .GetProperty("amount").GetDecimal());
        Assert.Equal("VND", checkout.GetProperty("invoice")
            .GetProperty("currency").GetString());

        // Plan catalog: monthlyPriceVnd + currency VND, no USD field.
        var (plansStatus, plans) = await SendAsync(
            HttpMethod.Get, "/api/billing/plans", token: token);
        Assert.Equal(HttpStatusCode.OK, plansStatus);
        Assert.Equal("VND", plans.GetProperty("currency").GetString());
        var byKey = plans.GetProperty("plans").EnumerateArray()
            .ToDictionary(p => p.GetProperty("key").GetString()!);
        Assert.Equal(0m, byKey["Free"].GetProperty("monthlyPriceVnd").GetDecimal());
        Assert.Equal(449_000m, byKey["Pro"].GetProperty("monthlyPriceVnd").GetDecimal());
        Assert.Equal(2_490_000m,
            byKey["Enterprise"].GetProperty("monthlyPriceVnd").GetDecimal());
        Assert.All(byKey.Values, p =>
        {
            Assert.Equal("VND", p.GetProperty("currency").GetString());
            Assert.False(p.TryGetProperty("monthlyPriceUsd", out _));
        });

        var (afterStatus, _) = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
            new
            {
                tenantId, name = "Workflow quota thừa", status = "draft",
                graph = MinimalGraph("qx")
            }, token);
        Assert.Equal(HttpStatusCode.Created, afterStatus);

        // Payment webhook stub must not acknowledge forged events: with no
        // Billing:PaymentWebhookSecret configured it rejects with 503
        // (MSEC203) and mutates nothing.
        var (hookStatus, hook) = await SendAsync(HttpMethod.Post,
            "/api/billing/webhook/stripe",
            new { type = "checkout.session.completed" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, hookStatus);
        Assert.True(hook.GetProperty("stub").GetBoolean());
        Assert.False(hook.GetProperty("received").GetBoolean());
    }

    [Fact]
    public async Task Impersonation_HostOnly_Audited_AndStoppable()
    {
        string host = await LoginAsync("host@muonroi.com", "Host@12345");
        string demo = await LoginAsync("demo@muonroi.com", "Demo@12345");

        // Tenant admin cannot impersonate.
        var (forbiddenStatus, _) = await SendAsync(HttpMethod.Post,
            "/api/admin/impersonate", new { tenantId = "default" }, demo);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenStatus);

        // Host impersonates demo tenant admin.
        var (status, body) = await SendAsync(HttpMethod.Post,
            "/api/admin/impersonate", new { tenantId = "default" }, host);
        Assert.Equal(HttpStatusCode.OK, status);
        string impToken = body.GetProperty("token").GetString()!;
        JsonElement user = body.GetProperty("user");
        Assert.Equal("demo@muonroi.com", user.GetProperty("email").GetString());
        Assert.Equal("host@muonroi.com",
            user.GetProperty("impersonatedBy").GetProperty("email").GetString());
        Assert.False(user.GetProperty("isHostAdmin").GetBoolean());

        // /me reflects impersonation; host-only endpoints stay closed.
        var (_, me) = await SendAsync(HttpMethod.Get, "/api/auth/me", token: impToken);
        Assert.Equal("host@muonroi.com",
            me.GetProperty("user").GetProperty("impersonatedBy")
                .GetProperty("email").GetString());
        var (tenantsStatus, _) = await SendAsync(HttpMethod.Get,
            "/api/admin/tenants", token: impToken);
        Assert.Equal(HttpStatusCode.Forbidden, tenantsStatus);

        // Cannot impersonate a host admin.
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            AppUser hostUser = await db.Users.FirstAsync(u => u.IsHostAdmin);
            var (hostImpStatus, _) = await SendAsync(HttpMethod.Post,
                "/api/admin/impersonate", new { userId = hostUser.Id }, host);
            Assert.Equal(HttpStatusCode.Forbidden, hostImpStatus);
        }

        // Stop returns a host session; audit has start + stop.
        var (stopStatus, stop) = await SendAsync(HttpMethod.Post,
            "/api/admin/impersonate/stop", new { }, impToken);
        Assert.Equal(HttpStatusCode.OK, stopStatus);
        Assert.True(stop.GetProperty("user").GetProperty("isHostAdmin").GetBoolean());

        var (_, audit) = await SendAsync(HttpMethod.Get,
            "/api/admin/audit?tenantId=default&take=50", token: host);
        var actions = audit.EnumerateArray()
            .Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("impersonation.start", actions);
        Assert.Contains("impersonation.stop", actions);
    }

    [Fact]
    public async Task OrgUnits_PermissionsInheritDownTree()
    {
        var (guestToken, tenantId, _) = await GuestAsync();

        // Parent grants campaigns.manage; child inherits.
        var (parentStatus, parentBody) = await SendAsync(HttpMethod.Post,
            "/api/admin/org-units",
            new
            {
                name = "Phòng Kinh doanh test", parentId = (int?)null,
                permissions = new[] { "campaigns.manage" }, tenantId
            }, guestToken);
        Assert.Equal(HttpStatusCode.Created, parentStatus);
        int parentId = parentBody.GetProperty("units").EnumerateArray()
            .First(u => u.GetProperty("name").GetString() == "Phòng Kinh doanh test")
            .GetProperty("id").GetInt32();

        var (childStatus, childBody) = await SendAsync(HttpMethod.Post,
            "/api/admin/org-units",
            new
            {
                name = "Đội bán lẻ test", parentId,
                permissions = Array.Empty<string>(), tenantId
            }, guestToken);
        Assert.Equal(HttpStatusCode.Created, childStatus);
        int childId = childBody.GetProperty("units").EnumerateArray()
            .First(u => u.GetProperty("name").GetString() == "Đội bán lẻ test")
            .GetProperty("id").GetInt32();

        // Create a plain User (no campaigns by default), assign to child unit.
        string email = $"org-{Guid.NewGuid():N}@example.com";
        var (createStatus, created) = await SendAsync(HttpMethod.Post, "/api/admin/users",
            new { email, displayName = "Nhân viên", role = "User", tenantId }, guestToken);
        Assert.Equal(HttpStatusCode.Created, createStatus);
        int userId = created.GetProperty("user").GetProperty("id").GetInt32();
        string tempPassword = created.GetProperty("temporaryPassword").GetString()!;

        string userToken = await LoginAsync(email, tempPassword);
        var (_, meBefore) = await SendAsync(HttpMethod.Get, "/api/auth/me", token: userToken);
        Assert.DoesNotContain("campaigns.manage",
            meBefore.GetProperty("user").GetProperty("permissions")
                .EnumerateArray().Select(p => p.GetString()));

        var (assignStatus, _) = await SendAsync(HttpMethod.Patch,
            $"/api/admin/users/{userId}", new { orgUnitId = childId }, guestToken);
        Assert.Equal(HttpStatusCode.OK, assignStatus);

        // Inherited grant applies immediately to the existing token.
        var (_, meAfter) = await SendAsync(HttpMethod.Get, "/api/auth/me", token: userToken);
        Assert.Contains("campaigns.manage",
            meAfter.GetProperty("user").GetProperty("permissions")
                .EnumerateArray().Select(p => p.GetString()));

        // tenants.manage can never be granted via org unit.
        var (badStatus, _) = await SendAsync(HttpMethod.Post, "/api/admin/org-units",
            new
            {
                name = "Xấu", parentId = (int?)null,
                permissions = new[] { "tenants.manage" }, tenantId
            }, guestToken);
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
    }
}
