using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// P5-A (blind round 6): a no-code wizard promotion must discount real
/// orders by itself — the shop owner published "giảm 10% đơn từ 500.000đ"
/// and expected a 600.000đ order to drop without any coupon, but the
/// promotion only lived inside the pricing workflow graph (simulation).
///
/// Storage reuses the versioned PromotionRule table with Kind="auto"
/// (coupon rows keep Kind="coupon", the legacy default). The internal
/// Code is derived from the wizard name and contains '@', which the
/// coupon-code pattern forbids, so an auto promotion can never be
/// entered (or collided with) as a coupon. Re-saving the same wizard
/// name writes the next version; toggling on/off is also a new version,
/// exactly like coupon deactivation. Only the latest version of each
/// auto promotion is evaluated, and every enabled one stacks on the
/// subtotal alongside tier/decision-table discounts and the one coupon
/// the customer entered — each with its own Vietnamese breakdown line,
/// including the reason when it does not apply (below threshold, wrong
/// tier, switched off).
/// </summary>
public static class AutoPromotionService
{
    public const string KindAuto = "auto";
    public const string KindCoupon = "coupon";

    /// <summary>One evaluated auto promotion for a concrete order.</summary>
    public sealed record Evaluation(
        PromotionRule Rule, bool Applied, decimal Amount, string Note)
    {
        public string Name => Rule.Name ?? Rule.Description;
        public ExtraDiscountLine ToLine() => new(
            $"auto-promo-{Rule.Id}", $"Khuyến mãi tự động “{Name}” (không cần mã)",
            Amount, Applied, Note);
    }

    public sealed record Result(
        IReadOnlyList<Evaluation> Evaluations, decimal TotalAmount)
    {
        public IReadOnlyList<Evaluation> Applied =>
            Evaluations.Where(e => e.Applied).ToList();
        public IReadOnlyList<ExtraDiscountLine> Lines =>
            Evaluations.Select(e => e.ToLine()).ToList();
    }

    /// <summary>Stable internal key for a wizard promotion name.</summary>
    public static string CodeForName(string name)
    {
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes(name.Trim().ToLowerInvariant()));
        return "@AUTO@" + Convert.ToHexString(hash)[..16];
    }

    /// <summary>Latest version of every auto promotion of the tenant
    /// (enabled and switched-off alike, so the UI/audit can show both).</summary>
    public static async Task<IReadOnlyList<PromotionRule>> LatestAsync(
        AppDbContext db, string tenantId, CancellationToken ct)
    {
        List<PromotionRule> rows = await db.Promotions.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.Kind == KindAuto)
            .OrderBy(p => p.Version).ToListAsync(ct);
        return rows.GroupBy(p => p.Code)
            .Select(g => g.OrderByDescending(p => p.Version).First())
            .OrderBy(p => p.Name ?? p.Description, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Evaluate every auto promotion against one order subtotal.
    /// <paramref name="tier"/> null = unknown customer tier (dynamic order
    /// whose customer is not in the customer list): a tier-restricted
    /// promotion then does not apply and says why, never guesses.
    /// <paramref name="excludeName"/> skips the promotion a wizard graph
    /// is previewing, so simulation never counts it twice.</summary>
    public static Result Evaluate(
        IReadOnlyList<PromotionRule> promotions, decimal subtotal,
        string? tier, string? excludeName = null)
    {
        var evaluations = new List<Evaluation>();
        foreach (PromotionRule promo in promotions)
        {
            string name = promo.Name ?? promo.Description;
            if (excludeName is not null &&
                string.Equals(name, excludeName, StringComparison.OrdinalIgnoreCase))
                continue;
            evaluations.Add(EvaluateOne(promo, name, subtotal, tier));
        }
        return new Result(evaluations,
            evaluations.Where(e => e.Applied).Sum(e => e.Amount));
    }

    private static Evaluation EvaluateOne(
        PromotionRule promo, string name, decimal subtotal, string? tier)
    {
        string head = $"Khuyến mãi tự động “{name}” (không cần mã)";
        if (!promo.IsActive)
            return new(promo, false, 0m,
                $"{head} đang tắt nên đơn này không được giảm theo khuyến mãi đó. " +
                "Bật lại trong wizard Tạo khuyến mãi nếu muốn áp cho đơn mới.");
        if (promo.StartsAt is { } starts && starts > DateTimeOffset.UtcNow)
            return new(promo, false, 0m,
                $"{head} chưa tới thời gian áp dụng nên chưa giảm cho đơn này.");
        if (promo.EndsAt is { } ends && ends < DateTimeOffset.UtcNow)
            return new(promo, false, 0m,
                $"{head} đã hết hạn nên không giảm cho đơn này.");
        if (subtotal < promo.MinSubtotal)
            return new(promo, false, 0m,
                $"{head} không áp dụng: tạm tính {VndMoney.Format(subtotal)} chưa đạt " +
                $"đơn tối thiểu {VndMoney.Format(promo.MinSubtotal)} của khuyến mãi " +
                $"(còn thiếu {VndMoney.Format(promo.MinSubtotal - subtotal)}).");
        if (promo.RequiredTier is { Length: > 0 } required &&
            !string.Equals(required, tier, StringComparison.OrdinalIgnoreCase))
            return new(promo, false, 0m,
                $"{head} không áp dụng: chỉ dành cho khách hạng " +
                $"{PricingLabels.Tier(required)}" +
                (string.IsNullOrWhiteSpace(tier)
                    ? ", đơn này chưa xác định được hạng khách."
                    : $", khách của đơn này hạng {PricingLabels.Tier(tier)}."));

        decimal amount;
        string how;
        if (promo.DiscountType == "Fixed")
        {
            amount = VndMoney.Round(Math.Min(promo.Value, subtotal));
            how = $"giảm cố định {VndMoney.Format(amount)}";
        }
        else
        {
            decimal raw = VndMoney.Round(subtotal * promo.Value);
            amount = promo.MaxDiscountAmount is { } cap ? Math.Min(raw, cap) : raw;
            how = $"giảm {VndMoney.Percent(promo.Value)} × tạm tính " +
                  $"{VndMoney.Format(subtotal)} = {VndMoney.Format(amount)}" +
                  (amount < raw
                      ? $" (đã chạm mức giảm tối đa {VndMoney.Format(promo.MaxDiscountAmount!.Value)})"
                      : "");
        }
        string threshold = promo.MinSubtotal > 0
            ? $" vì đơn đạt ngưỡng {VndMoney.Format(promo.MinSubtotal)}"
            : "";
        return new(promo, amount > 0, amount,
            $"{head}: {how}{threshold}. Khoản này tự áp dụng, khách không cần nhập mã, " +
            "và cộng dồn với giảm theo hạng/bảng quyết định cùng mã coupon (nếu khách có nhập).");
    }

    /// <summary>
    /// Apply the tenant's auto promotions to a dynamic order record
    /// (Dữ liệu → Đơn hàng, or an imported Excel/CSV row). The entered
    /// "total" is the pre-promotion total; the record keeps it as
    /// originalTotal, stores promotionDiscount + a Vietnamese
    /// promotionNote, and "total" becomes what the customer pays.
    /// Re-editing an already-discounted order without changing its
    /// displayed total reuses originalTotal as the base, so saving twice
    /// never discounts twice. Returns the discount taken (0 = none).
    /// </summary>
    public static async Task<decimal> ApplyToOrderRecordAsync(
        AppDbContext db, string tenantId, Dictionary<string, object?> record,
        IReadOnlyDictionary<string, object?>? previous, CancellationToken ct,
        IReadOnlyList<PromotionRule>? promotions = null)
    {
        decimal entered = Number(record, "total") ?? 0m;
        decimal baseTotal = entered;
        if (previous is not null &&
            Number(previous, "originalTotal") is { } prevOriginal &&
            Number(previous, "total") is { } prevTotal &&
            entered == prevTotal && prevOriginal != prevTotal)
            baseTotal = prevOriginal;
        else if (Number(record, "originalTotal") is { } original &&
                 Number(record, "promotionDiscount") is { } priorDiscount &&
                 entered == original - priorDiscount && priorDiscount > 0)
            baseTotal = original;

        promotions ??= await LatestAsync(db, tenantId, ct);
        string? tier = promotions.Any(p => p.RequiredTier is { Length: > 0 })
            ? await CustomerTierAsync(db, tenantId, record, ct) : null;
        Result result = Evaluate(promotions, baseTotal, tier);

        record["originalTotal"] = baseTotal;
        record["promotionDiscount"] = result.TotalAmount;
        record["total"] = Math.Max(0m, baseTotal - result.TotalAmount);
        record["promotionNote"] = result.Evaluations.Count == 0
            ? ""
            : string.Join(" ", result.Evaluations.Select(e => e.Note)) +
              (result.TotalAmount > 0
                  ? $" Tổng tiền đơn: {VndMoney.Format(baseTotal)} − giảm khuyến mãi " +
                    $"{VndMoney.Format(result.TotalAmount)} = " +
                    $"{VndMoney.Format(Math.Max(0m, baseTotal - result.TotalAmount))}."
                  : "");
        return result.TotalAmount;
    }

    /// <summary>Tier of the order's customer from Dữ liệu → Khách hàng
    /// (matched by exact name), so a VIP-only auto promotion can apply
    /// to a dynamic/imported order; null when not found.</summary>
    private static async Task<string?> CustomerTierAsync(
        AppDbContext db, string tenantId,
        IReadOnlyDictionary<string, object?> record, CancellationToken ct)
    {
        string? customerName = record.TryGetValue("customerName", out object? v)
            ? v?.ToString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(customerName)) return null;
        List<DynamicRecord> customers = await db.DynamicRecords.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.Entity == "customers")
            .ToListAsync(ct);
        foreach (DynamicRecord customer in customers)
        {
            Dictionary<string, object?> data =
                DynamicWorkflowEngine.ParseRecordJson(customer.DataJson);
            if (data.TryGetValue("name", out object? name) &&
                string.Equals(name?.ToString()?.Trim(), customerName,
                    StringComparison.OrdinalIgnoreCase) &&
                data.TryGetValue("tier", out object? tier))
                return tier?.ToString();
        }
        return null;
    }

    private static decimal? Number(
        IReadOnlyDictionary<string, object?> record, string field) =>
        record.TryGetValue(field, out object? v) && v is not null
            ? Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture)
            : null;
}
