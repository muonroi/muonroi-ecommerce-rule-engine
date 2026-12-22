using System.Globalization;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>Money/percent formatting for user-facing pricing explanations.
/// VND renders the Vietnamese way (500.000đ, no decimals); other currencies
/// keep two decimals + ISO code so amounts are never ambiguous.</summary>
public static class MoneyText
{
    public static string Format(decimal amount, string currency)
    {
        if (string.Equals(currency, "VND", StringComparison.OrdinalIgnoreCase))
        {
            decimal rounded = decimal.Round(amount, 0, MidpointRounding.AwayFromZero);
            return rounded.ToString("#,##0", CultureInfo.GetCultureInfo("vi-VN")) + "đ";
        }
        return amount.ToString("#,##0.00", CultureInfo.InvariantCulture) + " " + currency;
    }

    /// <summary>0.08 -> "8%", 0.025 -> "2.5%" (no trailing-zero noise).</summary>
    public static string Percent(decimal rate) =>
        (rate * 100m).ToString("0.##", CultureInfo.InvariantCulture) + "%";
}

/// <summary>One money line in "Vì sao ra số này?". Amount is the signed
/// contribution to the grand total (discounts negative). Lines with
/// Applied=false are rules that did NOT apply, kept visible with the reason
/// so the user can see why (e.g. 400.000đ &lt; ngưỡng 500.000đ).</summary>
public sealed record PriceBreakdownLine(
    string Code, string Kind, string Label, decimal Amount, bool Applied, string Note);

/// <summary>A percentage discount component stacked on the subtotal
/// (tier / decision-table / loyalty / seasonal / first-order).</summary>
public sealed record DiscountComponent(
    string Code, string Label, decimal Rate, string AppliedNote, string NotAppliedNote);

/// <summary>A fixed-amount discount line from a workflow node (custom discount).</summary>
public sealed record ExtraDiscountLine(
    string Code, string Label, decimal Amount, bool Applied, string Note);

public sealed class PricingExplanationInput
{
    public required string Currency { get; init; }
    public required decimal Subtotal { get; init; }
    public required IReadOnlyList<DiscountComponent> Components { get; init; }
    public required decimal MaxDiscountRate { get; init; }
    /// <summary>Rate-based discount actually taken (after the shop cap).</summary>
    public required decimal RateDiscountAmount { get; init; }
    public IReadOnlyList<ExtraDiscountLine> ExtraDiscounts { get; init; } = [];
    public string? CouponCode { get; init; }
    /// <summary>none | applied | rejected | disabled | mismatch</summary>
    public required string CouponStatus { get; init; }
    public required decimal CouponAmount { get; init; }
    public required string CouponNote { get; init; }
    public required decimal ShippingFee { get; init; }
    public required string ShippingNote { get; init; }
    public required decimal TaxRate { get; init; }
    public required decimal TaxAmount { get; init; }
    /// <summary>Where the rate came from, e.g. "theo quốc gia VN (bảng thuế của shop)".</summary>
    public required string TaxSourceNote { get; init; }
    public required decimal MerchandiseTotal { get; init; }
    public required decimal GrandTotal { get; init; }
    /// <summary>approve | review | reject</summary>
    public required string Decision { get; init; }
    public string? RejectNote { get; init; }
    public required int RiskScore { get; init; }
    public required int RiskThreshold { get; init; }
    public IReadOnlyList<string> RiskFlags { get; init; } = [];
    /// <summary>Review-basis amount at/above this needs manual review (shop setting).</summary>
    public required decimal HighValueThreshold { get; init; }
    /// <summary>Amount compared with the threshold. The engine compares the
    /// pre-discount subtotal so discounts cannot bypass approval; defaults
    /// to the grand total for standalone builder use.</summary>
    public decimal? ReviewBasisAmount { get; init; }
    public string ReviewBasisLabel { get; init; } = "tổng";
}

public sealed record PricingExplanation(
    IReadOnlyList<PriceBreakdownLine> Lines,
    IReadOnlyList<string> Explanations,
    string DecisionExplanation);

/// <summary>
/// Builds the full, reconciling price breakdown. Invariant (asserted in
/// tests): Subtotal + sum(applied discount/coupon/shipping/tax/adjustment
/// lines) == GrandTotal, and the stacked discount components (plus the cap
/// line when the shop maximum bites) sum exactly to the discount taken —
/// no unexplained remainder like the missing 30.000đ loyalty line that
/// blind round 3 reported.
/// </summary>
public static class PricingExplanationBuilder
{
    /// <summary>The five stacked percentage components, in engine order, each
    /// with the reason it did or did not apply. Shared by the pricing API and
    /// the Studio simulation so both explain identically.</summary>
    public static IReadOnlyList<DiscountComponent> Components(
        string tier, decimal tierRate, decimal extraRate,
        decimal loyaltyRate, decimal seasonalRate, decimal firstOrderRate,
        int loyaltyYears, bool isCampaignPeriod, bool isFirstOrder)
    {
        // Friendly Vietnamese tier label (Thường/Bạc/Vàng/VIP) — the raw
        // code (STANDARD/SILVER/...) must not leak into explanations.
        string tierLabel = tier.Trim().ToLowerInvariant() switch
        {
            "vip" => "VIP",
            "gold" => "Vàng",
            "silver" => "Bạc",
            "standard" or "" => "Thường",
            var other => other.ToUpperInvariant()
        };
        return
        [
            new("tier-discount", $"Giảm theo hạng {tierLabel}", tierRate,
                $"Khách hạng {tierLabel} được giảm theo hạng.",
                $"Không giảm theo hạng: khách hạng {tierLabel} chưa có mức giảm theo hạng (Bạc 5%, Vàng 10%, VIP 15%)."),
            new("decision-table-discount", "Giảm thêm theo bảng quyết định của shop", extraRate,
                "Bảng quyết định giảm giá của shop khớp dòng ưu đãi cho hạng/giá trị đơn này.",
                "Bảng quyết định giảm giá của shop không có dòng ưu đãi nào khớp hạng/giá trị đơn này nên không giảm thêm."),
            new("loyalty-discount", "Giảm thân thiết", loyaltyRate,
                $"Khách gắn bó {loyaltyYears} năm nên được giảm thân thiết.",
                $"Không giảm thân thiết: khách gắn bó {loyaltyYears} năm (từ 2 năm giảm 2%, từ 5 năm giảm 5%)."),
            new("seasonal-discount", "Giảm mùa vụ/campaign", seasonalRate,
                "Đơn nằm trong đợt campaign/mùa vụ của shop.",
                "Không giảm mùa vụ: đơn không nằm trong đợt campaign/mùa vụ nào của shop."),
            new("first-order-discount", "Giảm đơn đầu tiên", firstOrderRate,
                "Đây là đơn đầu tiên của khách.",
                "Không giảm đơn đầu: khách đã từng đặt hàng trước đây.")
        ];
    }

    public static PricingExplanation Build(PricingExplanationInput input)
    {
        string cur = input.Currency;
        string M(decimal v) => MoneyText.Format(v, cur);
        var lines = new List<PriceBreakdownLine>
        {
            new("subtotal", "subtotal", "Tạm tính", input.Subtotal, true,
                $"Tạm tính {M(input.Subtotal)} (chưa giảm, chưa thuế/phí vận chuyển).")
        };

        // ── Stacked percentage discounts, each with its own amount ──────────
        var componentAmounts = input.Components
            .Select(c => c.Rate > 0 ? decimal.Round(input.Subtotal * c.Rate, string.Equals(input.Currency, "VND", StringComparison.OrdinalIgnoreCase) ? 0 : 2, MidpointRounding.AwayFromZero) : 0m)
            .ToList();
        decimal rawComponentSum = componentAmounts.Sum();
        bool capped = rawComponentSum > input.RateDiscountAmount;
        if (!capped && componentAmounts.Count > 0)
        {
            // Absorb cent-level rounding residual into the last applied
            // component so the lines sum exactly to the discount taken.
            decimal residual = input.RateDiscountAmount - rawComponentSum;
            int last = componentAmounts.FindLastIndex(a => a > 0);
            if (residual != 0m && last >= 0) componentAmounts[last] += residual;
        }
        for (int i = 0; i < input.Components.Count; i++)
        {
            DiscountComponent c = input.Components[i];
            bool applied = c.Rate > 0;
            lines.Add(new PriceBreakdownLine(c.Code, "discount",
                applied ? $"{c.Label} ({MoneyText.Percent(c.Rate)} × tạm tính)" : c.Label,
                applied ? -componentAmounts[i] : 0m, applied,
                applied
                    ? $"{c.AppliedNote} Giảm {MoneyText.Percent(c.Rate)} × {M(input.Subtotal)} = {M(componentAmounts[i])}."
                    : c.NotAppliedNote));
        }
        if (capped)
        {
            decimal capBack = rawComponentSum - input.RateDiscountAmount;
            lines.Add(new PriceBreakdownLine("discount-cap", "discount",
                $"Giới hạn giảm tối đa của shop ({MoneyText.Percent(input.MaxDiscountRate)})",
                capBack, true,
                $"Các khoản giảm chồng nhau cộng tới {M(rawComponentSum)}, nhưng shop giới hạn " +
                $"tổng giảm theo % ở {MoneyText.Percent(input.MaxDiscountRate)} tạm tính " +
                $"({M(input.RateDiscountAmount)}), nên {M(capBack)} không được giảm thêm."));
        }

        // ── Workflow-node discounts (custom discount), applied or not ──────
        foreach (ExtraDiscountLine extra in input.ExtraDiscounts)
            lines.Add(new PriceBreakdownLine(extra.Code, "discount", extra.Label,
                extra.Applied ? -extra.Amount : 0m, extra.Applied, extra.Note));

        // ── Coupon: opt-in only, always labelled ────────────────────────────
        bool couponApplied = input.CouponStatus == "applied";
        string couponLabel = couponApplied
            ? $"Coupon {input.CouponCode} (bạn đã nhập)"
            : input.CouponCode is { Length: > 0 }
                ? $"Coupon {input.CouponCode} (không áp)"
                : "Coupon (không áp)";
        lines.Add(new PriceBreakdownLine("coupon", "coupon", couponLabel,
            couponApplied ? -input.CouponAmount : 0m, couponApplied, input.CouponNote));

        decimal extraApplied = input.ExtraDiscounts.Where(e => e.Applied).Sum(e => e.Amount);
        decimal totalDiscount = input.RateDiscountAmount + extraApplied +
            (couponApplied ? input.CouponAmount : 0m);
        lines.Add(new PriceBreakdownLine("total-discount", "summary", "Tổng giảm giá",
            -totalDiscount, true,
            $"Tổng giảm {M(totalDiscount)} = giảm theo quy tắc {M(input.RateDiscountAmount)}" +
            (extraApplied > 0 ? $" + khuyến mãi tự động/giảm thêm {M(extraApplied)}" : "") +
            (couponApplied && input.CouponAmount > 0 ? $" + coupon {M(input.CouponAmount)}" : "") + "."));

        // Merchandise floor: discounts can never push goods below 0.
        decimal merchandiseRaw = input.Subtotal - totalDiscount;
        if (merchandiseRaw < 0)
            lines.Add(new PriceBreakdownLine("discount-floor", "adjustment",
                "Giảm không vượt quá tạm tính", -merchandiseRaw, true,
                $"Tổng giảm vượt tạm tính {M(-merchandiseRaw)}; tiền hàng chốt ở 0đ " +
                "thay vì âm, phần giảm thừa không được tính."));
        lines.Add(new PriceBreakdownLine("merchandise", "summary",
            "Tiền hàng sau giảm", input.MerchandiseTotal, true,
            $"Tiền hàng sau giảm: {M(input.Subtotal)} − {M(totalDiscount)} = {M(input.MerchandiseTotal)}."));

        // ── Shipping + tax: always explained, even when 0 ───────────────────
        lines.Add(new PriceBreakdownLine("shipping", "shipping",
            input.ShippingFee == 0 ? "Vận chuyển (miễn phí)" : "Phí vận chuyển",
            input.ShippingFee, true, input.ShippingNote));
        lines.Add(new PriceBreakdownLine("tax", "tax",
            $"Thuế ({MoneyText.Percent(input.TaxRate)})", input.TaxAmount, true,
            $"Thuế {MoneyText.Percent(input.TaxRate)} {input.TaxSourceNote}, tính trên tiền hàng " +
            $"sau giảm {M(input.MerchandiseTotal)} (không tính trên phí vận chuyển): " +
            $"{MoneyText.Percent(input.TaxRate)} × {M(input.MerchandiseTotal)} = {M(input.TaxAmount)}."));

        lines.Add(new PriceBreakdownLine("grand-total", "total", "Tổng cộng",
            input.GrandTotal, true,
            $"Tổng cộng = tiền hàng sau giảm {M(input.MerchandiseTotal)} + vận chuyển " +
            $"{M(input.ShippingFee)} + thuế {M(input.TaxAmount)} = {M(input.GrandTotal)}."));

        string decisionExplanation = ExplainDecision(input, M);
        var explanations = lines
            .Where(l => l.Kind is "discount" or "coupon" or "shipping" or "tax" or "adjustment")
            .Select(l => l.Note)
            .Append(decisionExplanation)
            .ToList();
        return new PricingExplanation(lines, explanations, decisionExplanation);
    }

    private static string ExplainDecision(PricingExplanationInput input, Func<decimal, string> m)
    {
        if (input.Decision == "reject")
            return "Đơn bị từ chối: " + (input.RejectNote ?? "giỏ hàng/tồn kho không hợp lệ.");

        decimal basis = input.ReviewBasisAmount ?? input.GrandTotal;
        bool highValue = basis >= input.HighValueThreshold;
        bool risky = input.RiskScore >= input.RiskThreshold;
        string flags = input.RiskFlags.Count > 0
            ? " (" + string.Join(", ", input.RiskFlags.Select(FriendlyFlag)) + ")"
            : "";
        if (input.Decision == "review")
        {
            var reasons = new List<string>();
            if (highValue)
                reasons.Add($"{input.ReviewBasisLabel} {m(basis)} đạt/vượt ngưỡng duyệt tay " +
                            $"{m(input.HighValueThreshold)} của shop");
            if (risky)
                reasons.Add($"điểm rủi ro {input.RiskScore} đạt/vượt ngưỡng {input.RiskThreshold}{flags}");
            return "Cần duyệt tay trước khi chốt đơn vì " + string.Join(" và ", reasons) +
                   ". Đây không phải từ chối — nhân viên kiểm tra lại rồi duyệt.";
        }
        return $"Không cần duyệt tay: {input.ReviewBasisLabel} {m(basis)} dưới ngưỡng duyệt tay " +
               $"{m(input.HighValueThreshold)} của shop và điểm rủi ro {input.RiskScore} " +
               $"dưới ngưỡng {input.RiskThreshold}. Đơn được duyệt tự động.";
    }

    private static string FriendlyFlag(string flag) => flag switch
    {
        "order-velocity" => "đặt quá nhiều đơn trong 1 giờ",
        "elevated-velocity" => "tần suất đặt đơn cao",
        "failed-payments" => "nhiều lần thanh toán thất bại",
        "coupon-abuse" => "dùng coupon quá nhiều lần trong 24 giờ",
        "high-value" => "đơn giá trị cao",
        "new-customer-high-value" => "khách mới với đơn giá trị cao",
        _ => flag
    };
}
