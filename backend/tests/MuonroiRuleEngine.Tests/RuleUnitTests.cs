using Microsoft.Extensions.DependencyInjection;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using Muonroi.RuleEngine.Testing;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Rules;
using Xunit;

namespace MuonroiRuleEngine.Tests;

public sealed class RuleUnitTests
{
    private static OrderContext Context(string tier = "vip", decimal price = 600_000m, int stock = 5) => new()
    {
        Request = new PricingRequest
        {
            Customer = new CustomerInput { Id = "c1", Name = "An", Tier = tier, LoyaltyYears = 6 },
            Items = [new CartItemInput { Sku = "SKU1", Name = "Laptop", Category = "electronics", UnitPrice = price, Quantity = 1, Stock = stock }]
        },
        Settings = new ShopSettings("default", "Muonroi Store", "#0c6b6b", "VND", 500_000m, 0.40m, 60)
    };

    [Fact]
    public async Task CartValidation_SetsSubtotalFact()
    {
        var facts = new FactBag();
        RuleResult result = await new CartValidationRule().EvaluateAsync(Context(), facts, CancellationToken.None);
        Assert.True(result.IsSuccess);
        // Muonroi.RuleEngine.Testing fluent FactBag assertions.
        facts.MShould().Contain("subtotal", 600_000m).Contain("cartValid", true);
    }

    [Fact]
    public async Task StockEligibility_FailsWhenOutOfStock()
    {
        var facts = new FactBag();
        RuleResult result = await new StockEligibilityRule().EvaluateAsync(Context(stock: 0), facts, CancellationToken.None);
        Assert.False(result.IsSuccess);
        facts.MShould().Contain("stockOk", false);
    }

    [Fact]
    public async Task CustomerTier_VipGets15Percent()
    {
        var facts = new FactBag();
        await new CustomerTierRule().EvaluateAsync(Context("vip"), facts, CancellationToken.None);
        Assert.Equal(0.15m, facts.Get<decimal>("tierDiscountRate"));
    }

    [Fact]
    public async Task GeneratedLoyaltyRule_ProducesResultFact()
    {
        // Exercises the [MExtractAsRule] source-generated rule through its adapter.
        var facts = new FactBag();
        RuleResult result = await new LoyaltyDiscountRule().EvaluateAsync(Context(), facts, CancellationToken.None);
        Assert.True(result.IsSuccess);
        Assert.Equal(0.05m, facts.Get<decimal>("LOYALTY_DISCOUNT:result"));
    }

    [Fact]
    public async Task DecisionTable_DiscountTable_VipBigOrder()
    {
        var services = new ServiceCollection();
        services.AddDecisionTableEngine();
        using ServiceProvider provider = services.BuildServiceProvider();
        IDecisionTableExecutor executor = provider.GetRequiredService<IDecisionTableExecutor>();
        DecisionTable table = SeedData.BuildTables().Single(t => t.Id == "discount-pricing");

        DecisionTableExecutionResult result = await executor.ExecuteAsync(table,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                { ["tier"] = "vip", ["subtotal"] = 600_000m });

        Assert.True(result.Matched);
        Assert.Equal("vip-big", result.MatchedRowIds.Single());
        Assert.Equal(0.05m, Convert.ToDecimal(result.Outputs[0].Outputs["extraDiscountRate"]));
    }

    [Fact]
    public async Task DecisionTable_ShippingTable_FreeOverThreshold()
    {
        var services = new ServiceCollection();
        services.AddDecisionTableEngine();
        using ServiceProvider provider = services.BuildServiceProvider();
        IDecisionTableExecutor executor = provider.GetRequiredService<IDecisionTableExecutor>();
        DecisionTable table = SeedData.BuildTables().Single(t => t.Id == "shipping-pricing");

        DecisionTableExecutionResult result = await executor.ExecuteAsync(table,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                { ["region"] = "VN-HCM", ["subtotal"] = 50_000m });

        Assert.True(result.Matched);
        Assert.Equal(30_000m, Convert.ToDecimal(result.Outputs[0].Outputs["shippingFee"]));
    }
}
