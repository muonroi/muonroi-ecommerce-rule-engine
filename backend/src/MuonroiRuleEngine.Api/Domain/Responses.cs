namespace MuonroiRuleEngine.Api.Domain;

public sealed record RuleTraceEntry(
    string RuleCode, int Order, bool IsSuccess,
    IReadOnlyList<string> Errors, double DurationMs);

public sealed class PricingResponse
{
    public Guid ExecutionId { get; set; }
    public string Kind { get; set; } = "quote"; // quote | order
    public string TenantId { get; set; } = string.Empty;
    public string Currency { get; set; } = "VND";
    /// <summary>approve | review | reject</summary>
    public string Decision { get; set; } = string.Empty;
    public decimal Subtotal { get; set; }
    public decimal TotalDiscountRate { get; set; }
    public decimal DiscountAmount { get; set; }
    /// <summary>DiscountAmount + coupon: the full amount taken off the subtotal.</summary>
    public decimal TotalDiscountAmount { get; set; }
    /// <summary>Coupon the customer actually entered (opt-in); null when empty.</summary>
    public string? CouponCode { get; set; }
    /// <summary>none | applied | rejected | disabled | mismatch</summary>
    public string CouponStatus { get; set; } = "none";
    public decimal CouponDiscountAmount { get; set; }
    /// <summary>P5-A: total taken off by enabled no-code auto promotions
    /// (already included in DiscountAmount/TotalDiscountAmount).</summary>
    public decimal AutoPromotionDiscountAmount { get; set; }
    /// <summary>Per-promotion auto lines, applied or not with the reason.</summary>
    public IReadOnlyList<Services.ExtraDiscountLine> AutoPromotions { get; set; } = [];
    public decimal MerchandiseTotal { get; set; }
    public decimal ShippingFee { get; set; }
    public decimal TaxRate { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal GrandTotal { get; set; }
    public bool RequiresReview { get; set; }
    public int RiskScore { get; set; }
    public IReadOnlyList<string> Reasons { get; set; } = [];
    /// <summary>Reconciling money lines for "Vì sao ra số này?", including
    /// rules that did not apply and why. See PricingExplanationBuilder.</summary>
    public IReadOnlyList<Services.PriceBreakdownLine> Breakdown { get; set; } = [];
    /// <summary>Why approved / manual review / rejected, thresholds spelled out.</summary>
    public string DecisionExplanation { get; set; } = string.Empty;
    public IReadOnlyDictionary<string, object?> Facts { get; set; } = new Dictionary<string, object?>();
    public IReadOnlyList<RuleTraceEntry> Trace { get; set; } = [];
    /// <summary>Core DecisionTrace explanation tree (áp/không áp, lý do tiếng
    /// Việt, giá trị trước/sau) mapped for Studio; see DecisionTraceView.
    /// Null only on responses persisted before this field existed.</summary>
    public Services.DecisionTraceView? DecisionTrace { get; set; }
    public double DurationMs { get; set; }
    public DateTimeOffset EvaluatedAt { get; set; }
}

public sealed record RuleCatalogEntry(
    string Code, string Name, int Order, IReadOnlyList<string> DependsOn, string Type, string HookPoint);
