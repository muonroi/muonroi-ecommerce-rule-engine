using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>Rule-engine depth batch (docs/RULE-ENGINE-DEPTH-PLAN.md):
/// hit policies (full DMN set in the new core), CEP windows,
/// graph compiler, canary bucketing, and the control-plane API end to end.</summary>
public sealed class RuleDepthUnitTests
{
    private static DecisionTable Stacking() =>
        SeedData.BuildHitPolicyTables().First(t => t.Id == "promotion-stacking");

    private static Dictionary<string, object?> Facts(params (string, object?)[] pairs) =>
        pairs.ToDictionary(p => p.Item1, p => p.Item2, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task CoreExecutor_CollectSum_AggregatesAllMatches()
    {
        // New core: CollectSum is implemented by DecisionTableExecutor
        // itself (the old pinned fall-through-to-first bug is fixed), so
        // the demo workaround was deleted. One synthetic output row holds
        // the decimal sum; MatchedRowIds lists every contributing row.
        var executor = new DecisionTableExecutor();
        DecisionTableExecutionResult result = await executor.ExecuteAsync(
            Stacking(), Facts(("tier", "vip"), ("subtotal", 600_000m), ("couponCount", 2m)));
        Assert.True(result.Matched);
        Assert.Single(result.Outputs);
        Assert.Equal(["vip", "big-order", "multi-coupon"], result.MatchedRowIds);
        Assert.Equal(0.15m, result.Outputs[0].Outputs["stackedDiscountRate"]);
    }

    [Fact]
    public async Task HitPolicy_CollectSum_AggregatesAllMatches()
    {
        var executor = new HitPolicyExecutor(new DecisionTableExecutor());
        HitPolicyExecutor.Result result = await executor.ExecuteAsync(
            Stacking(), Facts(("tier", "vip"), ("subtotal", 600_000m), ("couponCount", 2m)));
        Assert.False(result.AggregatedByDemo);
        Assert.True(result.AggregatedByCore);
        Assert.Equal(["vip", "big-order", "multi-coupon"], result.MatchedRowIds);
        Assert.Equal(0.15m, result.Outputs["stackedDiscountRate"]);
    }

    [Fact]
    public async Task HitPolicy_Collect_GathersRiskFlags()
    {
        DecisionTable table = SeedData.BuildHitPolicyTables()
            .First(t => t.Id == "risk-flags");
        var executor = new HitPolicyExecutor(new DecisionTableExecutor());
        HitPolicyExecutor.Result result = await executor.ExecuteAsync(table,
            Facts(("subtotal", 1_500_000m), ("couponCount", 3m), ("ordersLastHour", 9m)));
        Assert.Equal(3, result.Rows.Count);
        Assert.Contains(result.Rows, r => Equals(r["riskFlag"], "order-burst"));
    }

    [Fact]
    public async Task HitPolicy_Priority_TopRowWins()
    {
        DecisionTable table = SeedData.BuildHitPolicyTables()
            .First(t => t.Id == "shipping-priority");
        var executor = new HitPolicyExecutor(new DecisionTableExecutor());
        HitPolicyExecutor.Result result = await executor.ExecuteAsync(table,
            Facts(("region", "VN-HCM"), ("subtotal", 250_000m)));
        Assert.Equal(["express-hcm"], result.MatchedRowIds);
        Assert.Equal("express", result.Outputs["carrier"]);
    }

    [Fact]
    public async Task HitPolicy_Unique_OverlapThrowsFriendly()
    {
        DecisionTable table = SeedData.BuildHitPolicyTables()
            .First(t => t.Id == "coupon-unique");
        table.Rows.Add(new DecisionTableRow
        {
            Id = "sale-copy", Order = 4,
            InputCells = [new DecisionTableCell { ColumnId = "couponType", Expression = "\"sale\"" }],
            OutputCells = [new DecisionTableCell { ColumnId = "couponDiscountRate", Expression = "0.25" }]
        });
        var executor = new HitPolicyExecutor(new DecisionTableExecutor());
        await Assert.ThrowsAsync<HitPolicyExecutor.HitPolicyViolationException>(
            () => executor.ExecuteAsync(table, Facts(("couponType", "sale"))));
    }

    [Fact]
    public async Task HitPolicy_Override_CollectCountAndMax()
    {
        var executor = new HitPolicyExecutor(new DecisionTableExecutor());
        var facts = Facts(("tier", "vip"), ("subtotal", 600_000m), ("couponCount", 2m));
        HitPolicyExecutor.Result count = await executor.ExecuteAsync(
            Stacking(), facts, HitPolicy.CollectCount);
        Assert.Equal(3, count.Outputs["stackedDiscountRate"]);
        HitPolicyExecutor.Result max = await executor.ExecuteAsync(
            Stacking(), facts, HitPolicy.CollectMax);
        Assert.Equal(0.10m, max.Outputs["stackedDiscountRate"]);
    }

    [Fact]
    public void Cep_CouponAbuse_FlagsAtThreshold_TenantIsolated()
    {
        var cep = new CepAbuseService();
        CepAbuseService.Verdict verdict = null!;
        for (int i = 0; i < CepAbuseService.CouponThreshold; i++)
            verdict = cep.Record("default", "coupon", "cust-1", "SALE20");
        Assert.True(verdict.Flagged);
        Assert.Equal(CepAbuseService.CouponThreshold, verdict.CountInWindow);
        // Same customer in another tenant has an isolated window.
        CepAbuseService.Verdict other = cep.Record("fashion-shop", "coupon", "cust-1");
        Assert.False(other.Flagged);
        Assert.Equal(1, other.CountInWindow);
    }

    [Fact]
    public void Cep_OrderBurst_AndWindowExpiry()
    {
        var cep = new CepAbuseService();
        DateTime t0 = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
        CepAbuseService.Verdict verdict = null!;
        for (int i = 0; i < CepAbuseService.OrderThreshold; i++)
            verdict = cep.Record("default", "order", "bot-1",
                timestampUtc: t0.AddSeconds(i * 10));
        Assert.True(verdict.Flagged);
        // An event after the sliding window no longer counts the burst.
        CepAbuseService.Verdict later = cep.Record("default", "order", "bot-1",
            timestampUtc: t0.AddMinutes(CepAbuseService.OrderWindowMinutes + 1));
        Assert.False(later.Flagged);
    }

    [Fact]
    public void CanaryPercentBucket_IsDeterministic()
    {
        Assert.False(DbCanaryRolloutService.InPercentBucket("flow", "tenant-a", 0));
        Assert.True(DbCanaryRolloutService.InPercentBucket("flow", "tenant-a", 100));
        bool first = DbCanaryRolloutService.InPercentBucket("flow", "tenant-a", 50);
        Assert.Equal(first, DbCanaryRolloutService.InPercentBucket("flow", "tenant-a", 50));
    }

    [Fact]
    public async Task InMemoryCache_RoundTripsWithNamespace()
    {
        var cache = new InMemoryMCacheService();
        await cache.SetAsync("k1", "v1", new Muonroi.Caching.Abstractions.Distributed.CacheEntryOptions
        {
            KeyNamespace = "ns"
        });
        Assert.Equal("v1", await cache.GetAsync<string>("k1"));
        await cache.RemoveAsync("k1");
        Assert.Null(await cache.GetAsync<string>("k1"));
    }

    [Fact]
    public void Compiler_MapsEligibleNodes_AndReportsSkipped()
    {
        // CompileGraph needs no DB/rules; construct with nulls via reflection-free
        // path: the method only touches graph data.
        var service = new RuleDepthService(null!, null!, null!, null!, null!);
        WorkflowGraph graph = StudioDefaults.RuleDepthTemplate();
        RuleDepthService.CompileResult compiled = service.CompileGraph(graph);
        Assert.Contains("stack", compiled.CompiledNodeIds);
        Assert.Contains("code", compiled.CompiledNodeIds);
        Assert.Contains("text", compiled.CompiledNodeIds);
        string skipped = JsonSerializer.Serialize(compiled.SkippedNodes);
        Assert.Contains("cepCheck", skipped);
        Assert.Contains("flowGraph", compiled.Json);
        Assert.Contains("decision-table", compiled.Json);
        Assert.Contains("javascript", compiled.Json);
    }
}

public sealed class RuleDepthApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<HttpClient> LoggedInAsync(
        string email = "demo@muonroi.com", string password = "Demo@12345")
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return client;
    }

    private static object SmokeGraph() => new
    {
        workflow = "depth-smoke",
        nodes = new object[]
        {
            new { id = "start", type = "trigger", label = "Start", order = 10,
                  config = new { triggerKind = "manual" } },
            new { id = "cond", type = "condition", label = "Big", order = 20,
                  config = new { field = "total", @operator = "gte", value = "100" } },
            new { id = "fee", type = "setField", label = "Fee", order = 30,
                  config = new { field = "fee", formula = "total * 0.1" } },
            new { id = "end", type = "end", label = "End", order = 40, config = new { } }
        },
        edges = new object[]
        {
            new { from = "start", to = "cond", kind = "dependsOn" },
            new { from = "cond", to = "fee", kind = "true" },
            new { from = "fee", to = "end", kind = "dependsOn" }
        }
    };

    [Fact]
    public async Task PublishExecuteShadow_HotReload()
    {
        HttpClient client = await LoggedInAsync();
        HttpResponseMessage publish = await client.PostAsJsonAsync(
            "/api/rule-depth/rulesets/publish",
            new { workflowName = "depth-smoke", graph = SmokeGraph() });
        Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
        JsonElement published = await publish.Content.ReadFromJsonAsync<JsonElement>();
        int v1 = published.GetProperty("version").GetInt32();
        Assert.True(published.GetProperty("isActive").GetBoolean());

        JsonElement exec = await (await client.PostAsJsonAsync(
            "/api/rule-depth/rulesets/depth-smoke/execute",
            new { facts = new { total = 200 } })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(exec.GetProperty("isSuccess").GetBoolean());
        Assert.Equal(20m, exec.GetProperty("facts").GetProperty("fee").GetDecimal());

        JsonElement shadow = await (await client.PostAsJsonAsync(
            "/api/rule-depth/shadow-run",
            new { workflowName = "depth-smoke", graph = SmokeGraph(),
                  facts = new { total = 200 } })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(shadow.GetProperty("match").GetBoolean(),
            JsonSerializer.Serialize(shadow.GetProperty("diffs")));
        Assert.True(shadow.GetProperty("publishedVersion").GetInt32() > v1);
    }

    [Fact]
    public async Task ApprovalFlow_PendingThenApproveByOtherAdmin()
    {
        HttpClient demo = await LoggedInAsync();
        JsonElement published = await (await demo.PostAsJsonAsync(
            "/api/rule-depth/rulesets/publish",
            new { workflowName = "depth-approval", graph = SmokeGraph(),
                  requireApproval = true })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("pending", published.GetProperty("status").GetString());
        int version = published.GetProperty("version").GetInt32();

        // Maker-checker: submitter cannot approve own version.
        HttpResponseMessage selfApprove = await demo.PostAsJsonAsync(
            $"/api/rule-depth/rulesets/depth-approval/versions/{version}/decide",
            new { approve = true, reason = "" });
        Assert.Equal(HttpStatusCode.BadRequest, selfApprove.StatusCode);

        HttpClient host = await LoggedInAsync("host@muonroi.com", "Host@12345");
        HttpResponseMessage approve = await host.PostAsJsonAsync(
            $"/api/rule-depth/rulesets/depth-approval/versions/{version}/decide?tenantId=default",
            new { approve = true, reason = "ok" });
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
    }

    [Fact]
    public async Task CepEvents_AndAuthzShadow_AndProliferate()
    {
        HttpClient client = await LoggedInAsync();
        JsonElement verdict = default;
        for (int i = 0; i < 5; i++)
        {
            verdict = await (await client.PostAsJsonAsync("/api/rule-depth/cep/events",
                new { kind = "coupon", customerId = "api-cust", couponCode = "SALE20" }))
                .Content.ReadFromJsonAsync<JsonElement>();
        }
        Assert.True(verdict.GetProperty("flagged").GetBoolean());

        JsonElement authz = await (await client.PostAsJsonAsync(
            "/api/rule-depth/authz/evaluate", new { }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, authz.GetProperty("mismatches").GetInt32());

        await client.PostAsJsonAsync("/api/rule-depth/rulesets/publish",
            new { workflowName = "depth-proliferate", graph = SmokeGraph() });
        JsonElement proliferation = await (await client.PostAsJsonAsync(
            "/api/rule-depth/rulesets/depth-proliferate/proliferate", new { }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(proliferation.GetProperty("total").GetInt32() > 1);
    }

    [Fact]
    public async Task Mutations_RequireLogin()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/rule-depth/rulesets/publish",
            new { workflowName = "anon", graph = SmokeGraph() });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }
}
