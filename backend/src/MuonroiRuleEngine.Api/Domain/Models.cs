using System.ComponentModel.DataAnnotations;

namespace MuonroiRuleEngine.Api.Domain;

/// <summary>Input payload for pricing / order evaluation.</summary>
public sealed class PricingRequest
{
    /// <summary>Shop (tenant) identifier. Seeded: "default", "fashion-shop".</summary>
    public string TenantId { get; set; } = "default";
    [Required] public CustomerInput Customer { get; set; } = new();
    [Required, MinLength(1)] public List<CartItemInput> Items { get; set; } = [];
    public string? CouponCode { get; set; }
    /// <summary>Shipping region code, e.g. VN-HCM, VN-HN, VN-OTHER, INTL.</summary>
    public string Region { get; set; } = "VN-HCM";
    public string Country { get; set; } = "VN";
    public bool IsCampaignPeriod { get; set; }
    public string PaymentMethod { get; set; } = "card";
    /// <summary>Internal (never from the wire): name of the no-code auto
    /// promotion a wizard graph is previewing, excluded from the baseline
    /// so simulation does not count it twice (node + published rule).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ExcludeAutoPromotionName { get; set; }
}

public sealed class CustomerInput
{
    [Required] public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>standard | silver | gold | vip</summary>
    public string Tier { get; set; } = "standard";
    public int LoyaltyYears { get; set; }
    public bool IsFirstOrder { get; set; }
    /// <summary>CEP-style velocity signals supplied by the caller / event stream.</summary>
    public int OrdersLastHour { get; set; }
    public int FailedPayments24h { get; set; }
    public int CouponUses24h { get; set; }
}

public sealed class CartItemInput
{
    [Required] public string Sku { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = "general";
    [Range(0, 1_000_000_000, ErrorMessage = "Đơn giá phải từ 0 đến 1.000.000.000đ.")] public decimal UnitPrice { get; set; }
    [Range(1, 10_000, ErrorMessage = "Số lượng phải từ 1 đến 10.000.")] public int Quantity { get; set; } = 1;
    [Range(0, 1_000_000, ErrorMessage = "Tồn kho phải từ 0 đến 1.000.000.")] public int Stock { get; set; }
}

/// <summary>Per-shop (tenant) settings resolved before orchestration and carried in the context.</summary>
public sealed record ShopSettings(
    string TenantId, string ShopName, string BrandColor, string Currency,
    decimal HighValueThreshold, decimal MaxDiscountRate, int ReviewRiskScoreThreshold);

/// <summary>
/// Rule-engine context. Rules read this + FactBag; they never read HTTP.
/// </summary>
public sealed class OrderContext
{
    public required PricingRequest Request { get; init; }
    public required ShopSettings Settings { get; init; }
    public string TenantId => Settings.TenantId;
    public CustomerInput Customer => Request.Customer;
    public IReadOnlyList<CartItemInput> Items => Request.Items;
}

/// <summary>Helper to accumulate human-readable reasons in the FactBag.</summary>
public static class Reasons
{
    public const string Key = "reasons";
    public static void Add(Muonroi.RuleEngine.Abstractions.FactBag facts, string reason)
    {
        if (!facts.TryGet<List<string>>(Key, out List<string>? list) || list is null)
        {
            list = [];
            facts.Set(Key, list);
        }
        list.Add(reason);
    }
}
