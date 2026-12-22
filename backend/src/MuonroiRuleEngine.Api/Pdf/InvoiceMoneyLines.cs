using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Pdf;

/// <summary>
/// Itemised discount lines for every order document (Studio PDF preview,
/// invoice/quotation/decision-report PDF, master-detail invoice and its
/// Excel/Word export — all read the same lines so they can never disagree).
///
/// P6-A (blind round 8): the documents used to print one line
/// "Giảm giá (2%) −132.000đ" twice. 132.000đ was really two stacked
/// discounts (2% rate discount 22.000đ + 10% auto promotion 110.000đ on a
/// 1.100.000đ subtotal), but the label only carried the 2% rate and the
/// template's discountLines + totals blocks repeated the same line.
/// Now each discount is its own line with its own name/rate/amount, taken
/// from the reconciling price breakdown, and the lines sum exactly to the
/// total discount taken.
/// </summary>
public static class InvoiceMoneyLines
{
    /// <summary>One signed discount line (discounts negative; the shop-cap /
    /// merchandise-floor give-backs positive, exactly as in the breakdown).</summary>
    public sealed record Line(string Label, decimal Amount);

    public static IReadOnlyList<Line> DiscountLines(PricingResponse res)
    {
        // Preferred source: the reconciling breakdown — every stacked
        // discount already carries its own label, rate and amount.
        var lines = res.Breakdown
            .Where(l => l.Applied && l.Amount != 0m &&
                        l.Kind is "discount" or "coupon" or "adjustment")
            .Select(l => new Line(l.Label, l.Amount))
            .ToList();
        if (lines.Count > 0) return lines;

        // Fallback (documents rendered from generic workflow facts, where no
        // breakdown exists): split the taken discount into the rate part the
        // label claims and any remainder, so a "%" label never sits on an
        // amount that percentage does not produce.
        var fallback = new List<Line>();
        decimal rateAmount = Math.Min(res.DiscountAmount,
            VndMoney.Round(res.Subtotal * res.TotalDiscountRate));
        if (rateAmount > 0)
            fallback.Add(new Line(
                $"Giảm giá ({VndMoney.Percent(res.TotalDiscountRate)})", -rateAmount));
        decimal remainder = res.DiscountAmount - rateAmount;
        if (remainder > 0)
            fallback.Add(new Line(
                res.Subtotal > 0
                    ? $"Khuyến mãi/giảm thêm ({VndMoney.Percent(remainder / res.Subtotal)})"
                    : "Khuyến mãi/giảm thêm",
                -remainder));
        if (res.CouponDiscountAmount > 0)
            fallback.Add(new Line(
                string.IsNullOrWhiteSpace(res.CouponCode)
                    ? "Coupon" : $"Coupon {res.CouponCode} (khách đã nhập)",
                -res.CouponDiscountAmount));
        return fallback;
    }

    /// <summary>Total discount taken (positive), matching the sum of
    /// <see cref="DiscountLines"/> with sign flipped.</summary>
    public static decimal TotalDiscount(PricingResponse res) =>
        -DiscountLines(res).Sum(l => l.Amount);
}
