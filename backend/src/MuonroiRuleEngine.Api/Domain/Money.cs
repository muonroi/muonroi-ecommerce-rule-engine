using System.Globalization;

namespace MuonroiRuleEngine.Api.Domain;

/// <summary>
/// Single money surface for the demo: Vietnamese đồng, no decimals,
/// e.g. 600.000đ. Every user-facing amount (pricing reasons, simulation
/// explanations, PDF) goes through here so USD-scale leftovers and
/// invariant "600.00 USD" formatting cannot creep back in.
/// </summary>
public static class VndMoney
{
    /// <summary>Manual-review threshold for a high-value order (VND).</summary>
    public const decimal HighValueThreshold = 500_000m;

    private static readonly CultureInfo ViVn = CultureInfo.GetCultureInfo("vi-VN");

    /// <summary>Percent without culture spacing, e.g. 15% (not "15 %").</summary>
    public static string Percent(decimal rate) =>
        (rate * 100m).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    /// <summary>Round to whole đồng (VND has no minor unit in the demo):
    /// every pricing amount is rounded at the source so response, history
    /// and PDF always agree and never show decimals. Half-up.</summary>
    public static decimal Round(decimal amount) =>
        decimal.Round(amount, 0, MidpointRounding.AwayFromZero);

    public static string Format(decimal amount) =>
        Round(amount).ToString("N0", ViVn) + "đ";

    /// <summary>Format honouring a shop currency code; VND is the demo
    /// default, anything else keeps its code suffix.</summary>
    public static string Format(decimal amount, string? currency) =>
        string.IsNullOrWhiteSpace(currency) ||
        string.Equals(currency, "VND", StringComparison.OrdinalIgnoreCase)
            ? Format(amount)
            : amount.ToString("N2", CultureInfo.InvariantCulture) + " " + currency;
}

/// <summary>Friendly Vietnamese labels for internal codes, so pricing
/// explanations never leak English tier/category/risk codes.</summary>
public static class PricingLabels
{
    public static string Tier(string? tier) => tier?.Trim().ToLowerInvariant() switch
    {
        "vip" => "VIP",
        "gold" => "Vàng",
        "silver" => "Bạc",
        "standard" or "" or null => "Thường",
        var other => other
    };

    public static string Category(string? category) => category?.Trim().ToLowerInvariant() switch
    {
        "electronics" => "Điện tử",
        "fashion" => "Thời trang",
        "beauty" => "Làm đẹp",
        "food" => "Thực phẩm",
        "home" => "Gia dụng",
        "health" => "Sức khoẻ",
        "general" or "" or null => "Tổng hợp",
        var other => other
    };

    public static string RiskFlag(string flag) => flag switch
    {
        "order-velocity" => "đặt quá nhiều đơn trong 1 giờ",
        "elevated-velocity" => "tần suất đặt đơn cao bất thường",
        "failed-payments" => "nhiều lần thanh toán thất bại",
        "coupon-abuse" => "dùng mã giảm giá quá nhiều lần",
        "high-value" => "đơn giá trị cao",
        "new-customer-high-value" => "khách mới đặt đơn giá trị cao",
        _ => flag
    };
}
