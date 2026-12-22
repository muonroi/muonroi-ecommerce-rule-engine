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
/// P6 nhánh C — blind vòng 8: shop thử mới bị quota seed chặn (5/5 nên
/// không tạo được khuyến mãi đầu tiên), hoá đơn Pro mô phỏng seed sẵn
/// trong shop Free, lịch sử lạ. Seed workflow mẫu không ăn quota, trial
/// mới sạch (không hoá đơn, không lượt chạy, nhật ký chỉ có dòng tạo
/// phiên), cleanup startup chỉ sửa demo/guest, không đụng tenant thật.
/// </summary>
public sealed class P6SeedQuotaTests(ApiFactory factory) : IClassFixture<ApiFactory>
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

    private async Task<(string Token, string TenantId)> GuestAsync()
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        return (body.GetProperty("token").GetString()!,
            body.GetProperty("user").GetProperty("tenantId").GetString()!);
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
    public async Task FreshGuest_CleanShop_FirstPromotionCreatesImmediately()
    {
        var (token, tenantId) = await GuestAsync();

        // Usage starts at 0/5; the 2 seed samples are reported separately.
        var (meStatus, me) = await SendAsync(HttpMethod.Get, "/api/billing/me", token: token);
        Assert.Equal(HttpStatusCode.OK, meStatus);
        Assert.Equal("Free", me.GetProperty("plan").GetProperty("key").GetString());
        Assert.Equal(0, me.GetProperty("usage").GetProperty("workflows").GetInt32());
        Assert.Equal(2, me.GetProperty("usage").GetProperty("seedWorkflows").GetInt32());
        // No seeded Pro invoice in a brand-new Free trial.
        Assert.Equal(0, me.GetProperty("invoices").GetArrayLength());

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.BillingInvoices.AnyAsync(i => i.TenantId == tenantId));
            Assert.False(await db.WorkflowRuns.AnyAsync(r => r.TenantId == tenantId));
            var auditActions = await db.AuditLogs.AsNoTracking()
                .Where(a => a.TenantId == tenantId).Select(a => a.Action).ToListAsync();
            Assert.Equal(["demo.session.create"], auditActions);
            Assert.All(
                await db.Workflows.AsNoTracking()
                    .Where(w => w.TenantId == tenantId).ToListAsync(),
                w => Assert.Equal(StudioDefaults.SeedCreatedBy, w.CreatedBy));
        }

        // The very first promotion publishes right away (blind vòng 8
        // blocker: quota seed chặn ngay khuyến mãi đầu tiên).
        string suffix = Guid.NewGuid().ToString("N")[..8];
        var (saveStatus, _) = await SendAsync(HttpMethod.Post,
            "/api/studio/promotion-wizard/save",
            new
            {
                tenantId, name = $"KM đầu tiên P6 {suffix}", mode = "percent",
                value = 10, minSubtotal = 500_000, status = "published"
            }, token);
        Assert.Equal(HttpStatusCode.Created, saveStatus);

        var (_, after) = await SendAsync(HttpMethod.Get, "/api/billing/me", token: token);
        Assert.Equal(1, after.GetProperty("usage").GetProperty("workflows").GetInt32());
        Assert.Equal(2, after.GetProperty("usage").GetProperty("seedWorkflows").GetInt32());
    }

    [Fact]
    public async Task FreeQuota_CountsOnlyUserWorkflows_SixthBlocked()
    {
        var (token, tenantId) = await GuestAsync();
        for (int i = 1; i <= 5; i++)
        {
            var (status, _) = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
                new
                {
                    tenantId, name = $"P6 quota {i}", status = "draft",
                    graph = MinimalGraph($"p6q{i}")
                }, token);
            Assert.Equal(HttpStatusCode.Created, status);
        }
        var (blockedStatus, blocked) = await SendAsync(HttpMethod.Post,
            "/api/studio/workflows",
            new
            {
                tenantId, name = "P6 quota thừa", status = "draft",
                graph = MinimalGraph("p6qx")
            }, token);
        Assert.Equal(HttpStatusCode.Forbidden, blockedStatus);
        Assert.Contains("5/5", blocked.GetProperty("error").GetString());
    }

    [Fact]
    public async Task EditingSeedWorkflow_MakesItCountTowardQuota()
    {
        var (token, tenantId) = await GuestAsync();
        // Saving a new version of the seed pricing workflow is a user
        // workflow from then on (no quota check for a new version, but
        // usage counts it).
        var (status, _) = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
            new
            {
                tenantId, name = StudioDefaults.DefaultPricingWorkflowName,
                status = "draft", graph = MinimalGraph("seed-edit")
            }, token);
        Assert.Equal(HttpStatusCode.Created, status);

        var (_, me) = await SendAsync(HttpMethod.Get, "/api/billing/me", token: token);
        Assert.Equal(1, me.GetProperty("usage").GetProperty("workflows").GetInt32());
        Assert.Equal(1, me.GetProperty("usage").GetProperty("seedWorkflows").GetInt32());
    }

    [Fact]
    public async Task StartupCleanup_RemarksLegacySeed_DropsStrayProInvoice_RealTenantUntouched()
    {
        string marker = Guid.NewGuid().ToString("N")[..8];
        string guest = "demo-" + marker;
        string real = "shop-that-" + marker;
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Legacy guest shop (pre-marker): seed workflows CreatedBy=user,
        // 3 user workflows -> 5/5 blocked, plus a stray simulated Pro
        // invoice while the shop is on Free.
        db.Shops.Add(new Shop
        {
            TenantId = guest, ShopName = "Shop dùng thử của bạn",
            Edition = "Free", SubscriptionStatus = "trialing",
            IsDemoSession = true, DemoExpiresAt = DateTime.UtcNow.AddHours(2)
        });
        foreach (string name in new[]
                 {
                     StudioDefaults.DefaultPricingWorkflowName,
                     StudioDefaults.CrudSampleWorkflowName,
                     "KM của khách 1", "KM của khách 2", "KM của khách 3"
                 })
            db.Workflows.Add(new WorkflowDefinition
                { TenantId = guest, Name = name, Status = "published", GraphJson = "{}" });
        db.BillingInvoices.Add(new BillingInvoice
        {
            TenantId = guest, Plan = "Pro", Amount = 449_000m, Currency = "VND",
            Status = "paid", Provider = "simulated", ProviderRef = "sim_legacy",
            PeriodStart = DateTime.UtcNow, PeriodEnd = DateTime.UtcNow.AddMonths(1)
        });
        // Real tenant with the same shapes must survive untouched.
        db.Shops.Add(new Shop
        {
            TenantId = real, ShopName = "Shop thật", Edition = "Free",
            SubscriptionStatus = "active", IsDemoSession = false
        });
        db.Workflows.Add(new WorkflowDefinition
        {
            TenantId = real, Name = StudioDefaults.DefaultPricingWorkflowName,
            Status = "published", GraphJson = "{}"
        });
        db.BillingInvoices.Add(new BillingInvoice
        {
            TenantId = real, Plan = "Pro", Amount = 449_000m, Currency = "VND",
            Status = "paid", Provider = "simulated", ProviderRef = "sim_real",
            PeriodStart = DateTime.UtcNow, PeriodEnd = DateTime.UtcNow.AddMonths(1)
        });
        await db.SaveChangesAsync();

        // Simulate a restart against the existing DB.
        await SeedData.SeedAsync(db);

        var guestWorkflows = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == guest).ToListAsync();
        Assert.All(
            guestWorkflows.Where(w =>
                StudioDefaults.SeedWorkflowNames.Contains(w.Name)),
            w => Assert.Equal(StudioDefaults.SeedCreatedBy, w.CreatedBy));
        Assert.All(
            guestWorkflows.Where(w => w.Name.StartsWith("KM của khách")),
            w => Assert.Equal("user", w.CreatedBy));
        Assert.False(await db.BillingInvoices.AnyAsync(i => i.TenantId == guest));

        Assert.Equal("user", (await db.Workflows.AsNoTracking()
            .FirstAsync(w => w.TenantId == real)).CreatedBy);
        Assert.True(await db.BillingInvoices.AnyAsync(i => i.TenantId == real));
    }
}
