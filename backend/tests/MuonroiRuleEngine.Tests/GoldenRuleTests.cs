using System.Net.Http.Json;
using System.Text.Json;
using Muonroi.AuthZ.Authorization;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using Muonroi.RuleEngine.Testing;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Golden/snapshot tests (docs/RULE-ENGINE-DEPTH-PLAN.md §6): committed
/// golden JSON under Golden/ pins pricing + hit-policy behaviour; rule-level
/// checks run through Muonroi.RuleEngine.Testing (MRuleTestBuilder +
/// MFactBagAssertions). Update goldens deliberately when behaviour changes:
/// set UPDATE_GOLDEN=1 to rewrite them from the current run.
/// </summary>
public sealed class GoldenRuleTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static string GoldenPath(string name)
    {
        // Walk up from the test output dir to the project Golden folder.
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            string candidate = Path.Combine(dir, "Golden", name);
            if (File.Exists(candidate)) return candidate;
            string projectCandidate = Path.Combine(
                dir, "backend", "tests", "MuonroiRuleEngine.Tests", "Golden", name);
            if (File.Exists(projectCandidate)) return projectCandidate;
            dir = Directory.GetParent(dir)?.FullName ?? dir;
        }
        return Path.Combine(AppContext.BaseDirectory, "Golden", name);
    }

    private static JsonElement LoadGolden(string name) =>
        JsonDocument.Parse(File.ReadAllText(GoldenPath(name))).RootElement.Clone();

    [Fact]
    public async Task Pricing_VipOrder_MatchesGolden()
    {
        HttpClient client = factory.CreateClient();
        JsonElement body = await (await client.PostAsJsonAsync("/api/pricing/quote", new
        {
            tenantId = "default",
            customer = new { id = "c1", name = "An Nguyen", tier = "vip", loyaltyYears = 6 },
            items = new[]
            {
                new { sku = "SKU1", name = "Laptop", category = "electronics",
                      unitPrice = 600_000m, quantity = 1, stock = 5 }
            },
            couponCode = "WELCOME10", region = "VN-HCM", country = "VN"
        })).Content.ReadFromJsonAsync<JsonElement>();

        JsonElement golden = LoadGolden("pricing-vip.json");
        Assert.Equal(golden.GetProperty("decision").GetString(),
            body.GetProperty("decision").GetString());
        Assert.Equal(golden.GetProperty("grandTotal").GetDecimal(),
            body.GetProperty("grandTotal").GetDecimal());
        Assert.Equal(golden.GetProperty("totalDiscountRate").GetDecimal(),
            body.GetProperty("totalDiscountRate").GetDecimal());
        string[] codes = body.GetProperty("trace").EnumerateArray()
            .Select(t => t.GetProperty("ruleCode").GetString()!).ToArray();
        Assert.Equal(
            golden.GetProperty("traceCodes").EnumerateArray()
                .Select(e => e.GetString()).ToArray(),
            codes);
    }

    [Fact]
    public async Task HitPolicies_MatchGolden()
    {
        JsonElement golden = LoadGolden("hit-policies.json");
        var executor = new HitPolicyExecutor(new DecisionTableExecutor());
        var cases = new (string TableId, Dictionary<string, object?> Facts)[]
        {
            ("promotion-stacking", new() { ["tier"] = "vip", ["subtotal"] = 600_000m, ["couponCount"] = 2m }),
            ("risk-flags", new() { ["subtotal"] = 1_500_000m, ["couponCount"] = 3m, ["ordersLastHour"] = 9m }),
            ("shipping-priority", new() { ["region"] = "VN-HCM", ["subtotal"] = 250_000m }),
            ("coupon-unique", new() { ["couponType"] = "sale" })
        };
        foreach ((string tableId, Dictionary<string, object?> facts) in cases)
        {
            DecisionTable table = SeedData.BuildHitPolicyTables()
                .First(t => t.Id == tableId);
            HitPolicyExecutor.Result result = await executor.ExecuteAsync(table, facts);
            JsonElement expected = golden.GetProperty(tableId);
            Assert.Equal(expected.GetProperty("policy").GetString(),
                result.Policy.ToString());
            Assert.Equal(
                expected.GetProperty("matchedRowIds").EnumerateArray()
                    .Select(e => e.GetString()).ToArray(),
                result.MatchedRowIds.ToArray());
            foreach (JsonProperty prop in expected.EnumerateObject())
            {
                if (prop.Name is "policy" or "matchedRowIds") continue;
                object? actual = result.Outputs[prop.Name];
                if (prop.Value.ValueKind == JsonValueKind.Number)
                    Assert.Equal(prop.Value.GetDecimal(),
                        Convert.ToDecimal(actual));
                else
                    Assert.Equal(prop.Value.GetString(), actual?.ToString());
            }
        }
    }

    [Fact]
    public async Task StudioPermissionRule_ViaTestingPackage()
    {
        MRuleTestResult allowed = await MRuleTestBuilder<AuthorizationRuleContext>
            .ForRule(new StudioPermissionRule())
            .WithContext(new AuthorizationRuleContext
            {
                UserId = "default:1", TenantId = "default",
                Resource = "workflows", Action = "manage",
                Roles = ["Admin"],
                Claims = new Dictionary<string, object?>
                {
                    ["permissions"] = new[] { "workflows.manage" },
                    ["isHostAdmin"] = false
                }
            })
            .ExecuteAsync();
        Assert.True(allowed.IsSuccess);
        allowed.Facts.MShould().Contain("authz.allowed", true);

        MRuleTestResult denied = await MRuleTestBuilder<AuthorizationRuleContext>
            .ForRule(new StudioPermissionRule())
            .WithContext(new AuthorizationRuleContext
            {
                UserId = "default:2", TenantId = "default",
                Resource = "tenants", Action = "manage",
                Roles = ["User"],
                Claims = new Dictionary<string, object?>
                {
                    ["permissions"] = new[] { "workflows.manage" },
                    ["isHostAdmin"] = false
                }
            })
            .ExecuteAsync();
        Assert.False(denied.IsSuccess);
        denied.Facts.MShould().Contain("authz.allowed", false);
    }
}
