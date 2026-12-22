#pragma warning disable MBB002 // tests use JsonSerializer directly for payload shaping
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Core-demo-a: the core DecisionTrace explanation tree in Studio.
/// Pricing quote and workflow simulate return decisionTrace — every rule /
/// decision-table row / workflow node applied or not-applied with a
/// Vietnamese reason and before/after values — mapped from the core tree
/// (Muonroi 3.1.0-dev local feed), never the legacy adapter.
/// </summary>
public sealed class DecisionTraceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static object StandardCart(string? couponCode = null) => new
    {
        tenantId = "default",
        customer = new { id = "c-trace", name = "Khách thường", tier = "standard", loyaltyYears = 0 },
        items = new[] { new { sku = "AO-KHOAC-DA", name = "Áo khoác dạ nữ", category = "fashion", unitPrice = 600_000m, quantity = 1, stock = 5 } },
        couponCode, region = "VN-HCM", country = "VN"
    };

    private async Task<JsonElement> QuoteAsync(object payload)
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/pricing/quote", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static IEnumerable<JsonElement> Flatten(JsonElement node)
    {
        yield return node;
        foreach (JsonElement child in node.GetProperty("children").EnumerateArray())
            foreach (JsonElement descendant in Flatten(child))
                yield return descendant;
    }

    private static JsonElement Node(JsonElement trace, string code) =>
        Flatten(trace.GetProperty("root"))
            .First(n => n.GetProperty("code").GetString() == code);

    [Fact]
    public async Task Quote_ReturnsCoreDecisionTrace_WithAppliedAndNotAppliedRules()
    {
        JsonElement quote = await QuoteAsync(StandardCart());
        JsonElement trace = quote.GetProperty("decisionTrace");

        // Core tree, not the legacy adapter fallback.
        Assert.Contains("DecisionTrace", trace.GetProperty("sourceLabel").GetString());
        Assert.DoesNotContain("adapter", trace.GetProperty("source").GetString());

        // Standard tier + no coupon + 0 loyalty years: those rules were
        // evaluated but did not apply, each with a Vietnamese reason.
        JsonElement tier = Node(trace, "CUSTOMER_TIER");
        Assert.Equal("NotApplied", tier.GetProperty("outcome").GetString());
        Assert.Equal("Không áp dụng", tier.GetProperty("outcomeLabel").GetString());
        Assert.Contains("hạng Thường", tier.GetProperty("reason").GetString());

        JsonElement coupon = Node(trace, "COUPON_PROMOTION");
        Assert.Equal("NotApplied", coupon.GetProperty("outcome").GetString());
        Assert.Contains("ô mã giảm giá để trống", coupon.GetProperty("reason").GetString());

        JsonElement loyalty = Node(trace, "LOYALTY_DISCOUNT");
        Assert.Equal("NotApplied", loyalty.GetProperty("outcome").GetString());
        Assert.Contains("thân thiết", loyalty.GetProperty("reason").GetString());

        // Cart/stock/final applied; final carries the decision explanation.
        Assert.Equal("Applied", Node(trace, "CART_VALIDATION").GetProperty("outcome").GetString());
        JsonElement final = Node(trace, "FINAL_PRICING");
        Assert.Equal("Applied", final.GetProperty("outcome").GetString());
        Assert.Contains("Tổng cộng", final.GetProperty("reason").GetString());

        // Before/after values are formatted for a shop owner.
        JsonElement subtotal = Node(trace, "CART_VALIDATION").GetProperty("changes")
            .EnumerateArray().First(c => c.GetProperty("key").GetString() == "subtotal");
        Assert.Equal("Tạm tính", subtotal.GetProperty("label").GetString());
        Assert.Equal("chưa có", subtotal.GetProperty("beforeText").GetString());
        Assert.Equal("600.000đ", subtotal.GetProperty("afterText").GetString());
    }

    [Fact]
    public async Task Quote_DecisionTablesNestUnderTheirRule_WithRowOutcomes()
    {
        JsonElement quote = await QuoteAsync(StandardCart("WELCOME10"));
        JsonElement trace = quote.GetProperty("decisionTrace");

        JsonElement tableRule = Node(trace, "DECISION_TABLE_PRICING");
        var tables = tableRule.GetProperty("children").EnumerateArray().ToList();
        Assert.Equal(3, tables.Count);
        Assert.All(tables, t => Assert.Equal("DecisionTable", t.GetProperty("kind").GetString()));
        Assert.Contains(tables, t =>
            t.GetProperty("code").GetString() == "discount-pricing" &&
            t.GetProperty("name").GetString()!.Contains("Bảng giảm thêm"));

        // Rows explain themselves in Vietnamese, conditions included; no
        // raw core English ("No row matched", "Hit policy ...") leaks.
        var all = Flatten(trace.GetProperty("root")).ToList();
        Assert.Contains(all, n => n.GetProperty("kind").GetString() == "DecisionTableRow");
        Assert.Contains(all, n => n.GetProperty("kind").GetString() == "Condition");
        Assert.DoesNotContain(all, n =>
        {
            string reason = n.GetProperty("reason").GetString() ?? "";
            return reason.Contains("No row matched") || reason.Contains("Hit policy")
                || reason.Contains("did not match") || reason.Contains("Row is disabled");
        });

        // Entered coupon applies and says so.
        JsonElement coupon = Node(trace, "COUPON_PROMOTION");
        Assert.Equal("Applied", coupon.GetProperty("outcome").GetString());
        Assert.Contains("WELCOME10", coupon.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Simulate_ReturnsWorkflowTree_WithCoreGroupAndNodeOutcomes()
    {
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>("/api/studio/workflow-templates");
        JsonElement graph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "pricing").GetProperty("graph").Clone();
        var payload = new { graph, request = StandardCart() };
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/studio/workflows/simulate", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement sim = await res.Content.ReadFromJsonAsync<JsonElement>();

        JsonElement trace = sim.GetProperty("decisionTrace");
        Assert.Equal(
            trace.GetProperty("traceId").GetString(),
            sim.GetProperty("result").GetProperty("decisionTrace")
                .GetProperty("traceId").GetString());

        var groups = trace.GetProperty("root").GetProperty("children").EnumerateArray().ToList();
        Assert.Equal(2, groups.Count);
        Assert.Equal("core-pricing", groups[0].GetProperty("code").GetString());
        Assert.Equal("workflow-nodes", groups[1].GetProperty("code").GetString());
        Assert.Contains(groups[0].GetProperty("children").EnumerateArray(),
            n => n.GetProperty("code").GetString() == "FINAL_PRICING");

        // Every configured node appears with an outcome label a shop owner
        // can read; the coupon node (empty code) is not-applied.
        var nodes = groups[1].GetProperty("children").EnumerateArray().ToList();
        Assert.NotEmpty(nodes);
        Assert.All(nodes, n => Assert.False(
            string.IsNullOrWhiteSpace(n.GetProperty("outcomeLabel").GetString())));
        JsonElement couponNode = nodes.First(n => n.GetProperty("code").GetString() == "coupon");
        Assert.Equal("NotApplied", couponNode.GetProperty("outcome").GetString());
    }

    [Fact]
    public void LegacyAdapter_BuildsSameContract_WhenCoreTraceMissing()
    {
        var legacy = new List<RuleTraceEntry>
        {
            new("CART_VALIDATION", 10, true, [], 1.5),
            new("STOCK_ELIGIBILITY", 20, false, ["Out of stock: SKU1"], 0.5)
        };
        DecisionTraceView view = DecisionTraceViewBuilder.FromLegacy(legacy, "VND");

        Assert.Equal("demo-legacy-adapter", view.Source);
        Assert.Contains("chờ package lõi", view.SourceLabel);
        TraceNodeView stock = view.Root.Children.First(c => c.Code == "STOCK_ELIGIBILITY");
        Assert.Equal("Failed", stock.Outcome);
        Assert.Contains("Hết hàng: SKU1", stock.Reason);
        Assert.Equal("Kiểm tra giỏ hàng", view.Root.Children[0].Name);
    }
}
