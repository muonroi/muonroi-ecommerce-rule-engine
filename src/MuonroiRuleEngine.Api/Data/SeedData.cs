using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.DecisionTable.Models;

namespace MuonroiRuleEngine.Api.Data;

/// <summary>Zero-setup demo data: 2 tenants, promotions, 3 decision tables.</summary>
public static class SeedData
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);
        if (await db.Shops.AnyAsync(ct)) return;

        db.Shops.AddRange(
            new Shop { TenantId = "default", ShopName = "Muonroi Store", BrandColor = "#0c6b6b", Currency = "USD", HighValueThreshold = 1000m, MaxDiscountRate = 0.40m, ReviewRiskScoreThreshold = 60 },
            new Shop { TenantId = "fashion-shop", ShopName = "Fashion Shop", BrandColor = "#7c3aed", Currency = "USD", HighValueThreshold = 500m, MaxDiscountRate = 0.30m, ReviewRiskScoreThreshold = 50 });

        db.Promotions.AddRange(
            new PromotionRule { TenantId = "default", Code = "WELCOME10", Description = "10% off, cap 50", DiscountType = "Percent", Value = 0.10m, MaxDiscountAmount = 50m },
            new PromotionRule { TenantId = "default", Code = "SALE20", Description = "20% off orders >= 200, cap 100", DiscountType = "Percent", Value = 0.20m, MaxDiscountAmount = 100m, MinSubtotal = 200m },
            new PromotionRule { TenantId = "default", Code = "FREESHIP", Description = "Free shipping", DiscountType = "FreeShipping", Value = 0m },
            new PromotionRule { TenantId = "default", Code = "VIPONLY", Description = "VIP only 15% off", DiscountType = "Percent", Value = 0.15m, MaxDiscountAmount = 200m, RequiredTier = "vip" },
            new PromotionRule { TenantId = "fashion-shop", Code = "FASHION15", Description = "15% off fashion", DiscountType = "Percent", Value = 0.15m, MaxDiscountAmount = 75m, Category = "fashion" });

        foreach (DecisionTable table in BuildTables())
        {
            db.DecisionTables.Add(new DecisionTableRecord
            {
                TenantId = "default",
                TableId = table.Id,
                Name = table.Name,
                TableJson = JsonSerializer.Serialize(table, JsonOptions),
                Version = table.Version
            });
        }
        await db.SaveChangesAsync(ct);
    }

    private static DecisionTableColumn Col(string id, string type) =>
        new() { Id = id, Name = id, Label = id, DataType = type };

    private static DecisionTableRow Row(string id, int order, string[] inputs, string[] outputs,
        IReadOnlyList<DecisionTableColumn> inCols, IReadOnlyList<DecisionTableColumn> outCols) => new()
    {
        Id = id,
        Order = order,
        // NOTE: Muonroi executor matches cells positionally by index, so cell order
        // must exactly follow column order.
        InputCells = inputs.Select((e, i) => new DecisionTableCell { ColumnId = inCols[i].Id, Expression = e }).ToList(),
        OutputCells = outputs.Select((e, i) => new DecisionTableCell { ColumnId = outCols[i].Id, Expression = e }).ToList()
    };

    public static IReadOnlyList<DecisionTable> BuildTables()
    {
        // 1) Extra discount by tier x subtotal (FEEL cells, First hit policy)
        var dIn = new[] { Col("tier", "string"), Col("subtotal", "number") };
        var dOut = new[] { Col("extraDiscountRate", "number") };
        var discount = new DecisionTable
        {
            Id = "discount-pricing", Name = "Extra discount by tier and subtotal",
            Description = "FEEL decision table, First hit policy", HitPolicy = HitPolicy.First,
            InputColumns = [.. dIn], OutputColumns = [.. dOut],
            Rows =
            [
                Row("vip-big", 1, ["\"vip\"", ">= 500"], ["0.05"], dIn, dOut),
                Row("gold-mid", 2, ["\"gold\"", ">= 300"], ["0.03"], dIn, dOut),
                Row("silver-mid", 3, ["\"silver\"", ">= 200"], ["0.02"], dIn, dOut),
                Row("any-huge", 4, ["-", ">= 1000"], ["0.02"], dIn, dOut),
                Row("default", 5, ["-", "-"], ["0"], dIn, dOut)
            ]
        };

        // 2) Shipping fee by region x subtotal (free-shipping thresholds)
        var sIn = new[] { Col("region", "string"), Col("subtotal", "number") };
        var sOut = new[] { Col("shippingFee", "number") };
        var shipping = new DecisionTable
        {
            Id = "shipping-pricing", Name = "Shipping fee by region and subtotal",
            Description = "Free shipping thresholds per region", HitPolicy = HitPolicy.First,
            InputColumns = [.. sIn], OutputColumns = [.. sOut],
            Rows =
            [
                Row("hcm-free", 1, ["\"VN-HCM\"", ">= 100"], ["0"], sIn, sOut),
                Row("hcm-paid", 2, ["\"VN-HCM\"", "-"], ["2.99"], sIn, sOut),
                Row("hn-free", 3, ["\"VN-HN\"", ">= 150"], ["0"], sIn, sOut),
                Row("hn-paid", 4, ["\"VN-HN\"", "-"], ["3.99"], sIn, sOut),
                Row("intl-free", 5, ["\"INTL\"", ">= 500"], ["0"], sIn, sOut),
                Row("intl-paid", 6, ["\"INTL\"", "-"], ["29.99"], sIn, sOut),
                Row("default", 7, ["-", ">= 200"], ["0"], sIn, sOut),
                Row("default-paid", 8, ["-", "-"], ["4.99"], sIn, sOut)
            ]
        };

        // 3) Tax rate by country
        var tIn = new[] { Col("country", "string") };
        var tOut = new[] { Col("taxRate", "number") };
        var tax = new DecisionTable
        {
            Id = "tax-pricing", Name = "Tax rate by country",
            Description = "VAT/sales-tax rate lookup", HitPolicy = HitPolicy.First,
            InputColumns = [.. tIn], OutputColumns = [.. tOut],
            Rows =
            [
                Row("vn", 1, ["\"VN\""], ["0.08"], tIn, tOut),
                Row("us", 2, ["\"US\""], ["0.07"], tIn, tOut),
                Row("eu", 3, ["\"DE\""], ["0.20"], tIn, tOut),
                Row("default", 4, ["-"], ["0.05"], tIn, tOut)
            ]
        };

        return [discount, shipping, tax];
    }
}
