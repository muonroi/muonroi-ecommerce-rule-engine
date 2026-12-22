using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using System.Text.Json;

namespace MuonroiRuleEngine.Api.Rules;

// Compiled C# rules. Execution order = Order, refined by DependsOn graph
// (orchestrator topologically sorts; cycles/missing deps fail fast).
// BestEffort mode: a failing rule records a reason and later rules still run,
// so the caller gets the full trace instead of an exception.

[RuleGroup("pricing")]
public sealed class CartValidationRule : IRule<OrderContext>
{
    public string Code => "CART_VALIDATION";
    public int Order => 10;
    public RuleType Type => RuleType.Validation;

    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        decimal subtotal = VndMoney.Round(ctx.Items.Sum(i => i.UnitPrice * i.Quantity));
        facts.Set("subtotal", subtotal);
        facts.Set("itemCount", ctx.Items.Sum(i => i.Quantity));
        facts.Set("distinctSkus", ctx.Items.Count);
        facts.Set("dominantCategory", ctx.Items
            .GroupBy(i => i.Category).OrderByDescending(g => g.Sum(i => i.UnitPrice * i.Quantity))
            .First().Key);

        bool valid = ctx.Items.Count > 0 && ctx.Items.All(i => i.Quantity > 0 && i.UnitPrice >= 0) && subtotal > 0;
        facts.Set("cartValid", valid);
        if (!valid)
        {
            Reasons.Add(facts, "Giỏ hàng không hợp lệ (rỗng hoặc số lượng/giá sai).");
            return Task.FromResult(RuleResult.Failure("Cart is empty or contains invalid quantity/price."));
        }
        // Applied/NotApplied + Vietnamese reason feed the core DecisionTrace
        // explanation tree Studio renders (see Services/DecisionTraceView.cs).
        return Task.FromResult(RuleResult.Applied(
            $"Giỏ hàng hợp lệ: {ctx.Items.Sum(i => i.Quantity)} sản phẩm, tạm tính {VndMoney.Format(subtotal)}."));
    }
}

[RuleGroup("pricing")]
public sealed class StockEligibilityRule : IRule<OrderContext>
{
    public string Code => "STOCK_ELIGIBILITY";
    public int Order => 20;
    public IReadOnlyList<string> DependsOn => ["CART_VALIDATION"];

    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        var outOfStock = ctx.Items.Where(i => i.Stock < i.Quantity).Select(i => i.Sku).ToList();
        facts.Set("stockOk", outOfStock.Count == 0);
        facts.Set("outOfStockSkus", outOfStock);
        if (outOfStock.Count > 0)
        {
            Reasons.Add(facts, $"Hết hàng: {string.Join(", ", outOfStock)}.");
            return Task.FromResult(RuleResult.Failure($"Out of stock: {string.Join(", ", outOfStock)}"));
        }
        return Task.FromResult(RuleResult.Applied("Đủ tồn kho cho mọi sản phẩm trong giỏ."));
    }
}

[RuleGroup("pricing")]
public sealed class CustomerTierRule : IRule<OrderContext>
{
    public string Code => "CUSTOMER_TIER";
    public int Order => 30;
    public IReadOnlyList<string> DependsOn => ["CART_VALIDATION"];

    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        string tier = ctx.Customer.Tier.Trim().ToLowerInvariant();
        decimal rate = tier switch { "vip" => 0.15m, "gold" => 0.10m, "silver" => 0.05m, _ => 0m };
        facts.Set("tier", tier);
        facts.Set("tierDiscountRate", rate);
        if (rate > 0) Reasons.Add(facts, $"Hạng {PricingLabels.Tier(tier)}: giảm {VndMoney.Percent(rate)}.");
        return Task.FromResult(rate > 0
            ? RuleResult.Applied($"Khách hạng {PricingLabels.Tier(tier)} được giảm {VndMoney.Percent(rate)} theo hạng.")
            : RuleResult.NotApplied(
                $"Không giảm theo hạng: khách hạng {PricingLabels.Tier(tier)} chưa có mức giảm theo hạng " +
                "(Bạc 5%, Vàng 10%, VIP 15%)."));
    }
}

/// <summary>
/// Source-generator rules: plain methods annotated [MExtractAsRule] are compiled into
/// IRule&lt;OrderContext&gt; classes by Muonroi.RuleEngine.SourceGenerators and discovered
/// by AddRulesFromAssemblies. Return value lands in FactBag as "{CODE}:result".
/// </summary>
public sealed class GeneratedDiscountRules
{
    [MExtractAsRule("LOYALTY_DISCOUNT", Order = 35, DependsOn = ["CART_VALIDATION"])]
    public decimal LoyaltyDiscount(OrderContext ctx) =>
        ctx.Customer.LoyaltyYears >= 5 ? 0.05m : ctx.Customer.LoyaltyYears >= 2 ? 0.02m : 0m;

    [MExtractAsRule("SEASONAL_DISCOUNT", Order = 36, DependsOn = ["CART_VALIDATION"])]
    public decimal SeasonalDiscount(OrderContext ctx) => ctx.Request.IsCampaignPeriod ? 0.05m : 0m;

    [MExtractAsRule("FIRST_ORDER_DISCOUNT", Order = 37, DependsOn = ["CART_VALIDATION"])]
    public decimal FirstOrderDiscount(OrderContext ctx) => ctx.Customer.IsFirstOrder ? 0.03m : 0m;
}

/// <summary>Runs the three persisted FEEL decision tables (discount / shipping / tax).</summary>
[RuleGroup("pricing")]
public sealed class DecisionTablePricingRule(AppDbContext db, IDecisionTableExecutor executor) : IRule<OrderContext>
{
    public string Code => "DECISION_TABLE_PRICING";
    public int Order => 40;
    public IReadOnlyList<string> DependsOn => ["CUSTOMER_TIER"];

    public async Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        decimal subtotal = facts.Get<decimal>("subtotal");
        string tier = facts.Get<string>("tier") ?? "standard";

        (decimal extra, string? dRow) = await RunTableAsync(ctx.TenantId, "discount-pricing",
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                { ["tier"] = tier, ["subtotal"] = subtotal }, "extraDiscountRate", ct);
        (decimal shipping, string? sRow) = await RunTableAsync(ctx.TenantId, "shipping-pricing",
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                { ["region"] = ctx.Request.Region, ["subtotal"] = subtotal }, "shippingFee", ct);
        (decimal taxRate, string? tRow) = await RunTableAsync(ctx.TenantId, "tax-pricing",
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                { ["country"] = ctx.Request.Country }, "taxRate", ct);

        facts.Set("extraDiscountRate", extra);
        facts.Set("shippingFee", shipping);
        facts.Set("taxRate", taxRate);
        facts.Set("decisionTableRows", new List<string> { dRow ?? "-", sRow ?? "-", tRow ?? "-" });
        if (extra > 0) Reasons.Add(facts, $"Bảng quyết định giảm thêm {VndMoney.Percent(extra)} theo hạng khách và giá trị đơn.");
        if (shipping == 0) Reasons.Add(facts, "Miễn phí vận chuyển theo bảng giá vận chuyển.");
        return RuleResult.Applied(
            (extra > 0
                ? $"Bảng giảm giá khớp dòng ưu đãi: giảm thêm {VndMoney.Percent(extra)}. "
                : "Bảng giảm giá không có dòng ưu đãi nào khớp hạng/giá trị đơn này nên không giảm thêm. ") +
            (shipping == 0
                ? "Bảng vận chuyển cho miễn phí vận chuyển. "
                : $"Bảng vận chuyển tính phí {VndMoney.Format(shipping)}. ") +
            $"Bảng thuế cho thuế suất {VndMoney.Percent(taxRate)}.");
    }

    private async Task<(decimal Value, string? RowId)> RunTableAsync(
        string tenantId, string tableId, IReadOnlyDictionary<string, object?> inputs, string outputKey, CancellationToken ct)
    {
        // Per-tenant table wins; fall back to the "default" tenant table.
        DecisionTableRecord? record =
            await db.DecisionTables.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == tenantId && t.TableId == tableId, ct)
            ?? await db.DecisionTables.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == "default" && t.TableId == tableId, ct);
        if (record is null) return (0m, null);

        DecisionTable table = JsonSerializer.Deserialize<DecisionTable>(record.TableJson, SeedData.JsonOptions)
            ?? throw new InvalidOperationException($"Decision table '{tableId}' is corrupted.");
        // Traced execution: the table's own explanation tree (per-row
        // applied/not-applied + condition children) nests under this rule's
        // node via the ambient DecisionTraceScope the orchestrator pushes.
        DecisionTableExecutionResult result = await executor.ExecuteWithTraceAsync(table, inputs, ct);
        if (result.Trace is not null)
            DecisionTraceScope.Current?.AddChild(result.Trace.Root);
        if (!result.Matched || result.Outputs.Count == 0) return (0m, null);
        object? raw = result.Outputs[0].Outputs.TryGetValue(outputKey, out object? v) ? v : null;
        return (Convert.ToDecimal(raw ?? 0m, System.Globalization.CultureInfo.InvariantCulture), result.MatchedRowIds.FirstOrDefault());
    }
}

/// <summary>Dynamic promotion/coupon rules from DB (versioned, editable without redeploy).</summary>
[RuleGroup("pricing")]
public sealed class CouponPromotionRule(AppDbContext db) : IRule<OrderContext>
{
    public string Code => "COUPON_PROMOTION";
    public int Order => 50;
    public IReadOnlyList<string> DependsOn => ["DECISION_TABLE_PRICING"];

    public async Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        facts.Set("couponDiscountAmount", 0m);
        facts.Set("freeShippingCoupon", false);
        // Coupon is strictly opt-in: only a code the customer actually
        // entered is evaluated. An empty field never falls back to a default.
        string? code = ctx.Request.CouponCode?.Trim().ToUpperInvariant();
        facts.Set("couponCode", string.IsNullOrEmpty(code) ? null : code);
        if (string.IsNullOrEmpty(code))
        {
            facts.Set("couponStatus", "none");
            facts.Set("couponNote",
                "Không áp coupon: ô mã giảm giá để trống. Coupon chỉ áp khi bạn nhập mã " +
                "(ví dụ WELCOME10) — hệ thống không tự áp mã nào.");
            return RuleResult.NotApplied(facts.Get<string>("couponNote"));
        }

        decimal subtotal = facts.Get<decimal>("subtotal");
        PromotionRule? promo = await db.Promotions.AsNoTracking()
            .Where(p => p.TenantId == ctx.TenantId && p.Code == code && p.IsActive &&
                        p.Kind == Services.AutoPromotionService.KindCoupon)
            .OrderByDescending(p => p.Version).FirstOrDefaultAsync(ct);

        string? reject = promo switch
        {
            null => "mã không tồn tại hoặc đã tắt",
            { StartsAt: { } s } when s > DateTimeOffset.UtcNow => "mã chưa tới thời gian áp dụng",
            { EndsAt: { } e } when e < DateTimeOffset.UtcNow => "mã đã hết hạn",
            { MinSubtotal: var min } when subtotal < min =>
                $"tạm tính {VndMoney.Format(subtotal)} chưa đạt đơn tối thiểu {VndMoney.Format(min)} của mã",
            { RequiredTier: { } t } when !string.Equals(t, ctx.Customer.Tier, StringComparison.OrdinalIgnoreCase) => $"chỉ dành cho hạng {PricingLabels.Tier(t)}",
            { Category: { } c } when ctx.Items.All(i => !string.Equals(i.Category, c, StringComparison.OrdinalIgnoreCase)) => $"chỉ áp dụng cho danh mục {PricingLabels.Category(c)}",
            _ => null
        };
        if (reject is not null || promo is null)
        {
            facts.Set("couponStatus", "rejected");
            facts.Set("couponNote", $"Coupon {code} không được áp: {reject}. Đơn vẫn tính bình thường, không giảm theo mã này.");
            Reasons.Add(facts, $"Mã giảm giá {code} không áp dụng được: {reject}.");
            // Soft rejection: order continues without coupon; the trace
            // still shows the coupon as evaluated-but-not-applied.
            return RuleResult.NotApplied(facts.Get<string>("couponNote"));
        }

        facts.Set("couponStatus", "applied");
        facts.Set("couponVersion", promo.Version);
        switch (promo.DiscountType)
        {
            case "FreeShipping":
                facts.Set("freeShippingCoupon", true);
                facts.Set("couponNote", $"Coupon {code} (bạn đã nhập): miễn phí vận chuyển, không giảm tiền hàng.");
                Reasons.Add(facts, $"Mã giảm giá {code}: miễn phí vận chuyển.");
                break;
            case "Fixed":
                decimal fixedAmount = VndMoney.Round(Math.Min(promo.Value, subtotal));
                facts.Set("couponDiscountAmount", fixedAmount);
                facts.Set("couponNote",
                    $"Coupon {code} (bạn đã nhập): giảm cố định {VndMoney.Format(fixedAmount)}.");
                Reasons.Add(facts, $"Mã giảm giá {code}: giảm cố định {VndMoney.Format(promo.Value)}.");
                break;
            default: // Percent
                decimal raw = VndMoney.Round(subtotal * promo.Value);
                decimal amount = raw;
                if (promo.MaxDiscountAmount is { } cap) amount = Math.Min(amount, cap);
                facts.Set("couponDiscountAmount", VndMoney.Round(amount));
                facts.Set("couponNote", amount < raw
                    ? $"Coupon {code} (bạn đã nhập): giảm {VndMoney.Percent(promo.Value)} tạm tính = " +
                      $"{VndMoney.Format(raw)}, nhưng mã này giảm tối đa " +
                      $"{VndMoney.Format(promo.MaxDiscountAmount!.Value)} nên chỉ giảm " +
                      $"{VndMoney.Format(amount)}."
                    : $"Coupon {code} (bạn đã nhập): giảm {VndMoney.Percent(promo.Value)} tạm tính = " +
                      $"{VndMoney.Format(amount)}.");
                Reasons.Add(facts, promo.MaxDiscountAmount is { } capAmount
                    ? $"Mã giảm giá {code}: giảm {VndMoney.Percent(promo.Value)}, tối đa {VndMoney.Format(capAmount)}."
                    : $"Mã giảm giá {code}: giảm {VndMoney.Percent(promo.Value)}.");
                break;
        }
        return RuleResult.Applied(facts.Get<string>("couponNote"));
    }
}

/// <summary>
/// P5-A (blind round 6): enabled no-code wizard promotions apply to real
/// orders by themselves — no coupon entry needed. Each stacks on the
/// subtotal alongside the rate discounts and the entered coupon, with a
/// Vietnamese line whether it applied or not (below threshold / wrong
/// tier / switched off). See AutoPromotionService.
/// </summary>
[RuleGroup("pricing")]
public sealed class AutoPromotionRule(AppDbContext db,
    Muonroi.RuleEngine.DecisionTable.IDecisionTableExecutor tableExecutor) : IRule<OrderContext>
{
    public string Code => "AUTO_PROMOTION";
    public int Order => 55;
    public IReadOnlyList<string> DependsOn => ["COUPON_PROMOTION"];

    public async Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        decimal subtotal = facts.Get<decimal>("subtotal");
        IReadOnlyList<PromotionRule> promotions =
            await Services.AutoPromotionService.LatestAsync(db, ctx.TenantId, ct);
        // Stacked total from the core CollectSum decision table
        // (cộng dồn nhiều khoản giảm), not a hand sum.
        Services.AutoPromotionService.Result result =
            await Services.AutoPromotionService.EvaluateCollectAsync(
                tableExecutor, promotions, subtotal, ctx.Customer.Tier,
                ctx.Request.ExcludeAutoPromotionName, ct);
        facts.Set("autoPromotionAmount", result.TotalAmount);
        facts.Set("autoPromotionLines", result.Lines);
        foreach (Services.AutoPromotionService.Evaluation applied in result.Applied)
            Reasons.Add(facts, applied.Note);
        return result.TotalAmount > 0
            ? RuleResult.Applied(string.Join(" ", result.Applied.Select(a => a.Note)))
            : RuleResult.NotApplied(result.Lines.Count == 0
                ? "Shop chưa có khuyến mãi tự động (không cần mã) nào đang bật nên không giảm thêm khoản này."
                : string.Join(" ", result.Lines.Select(l => l.Note)));
    }
}

/// <summary>
/// Risk/velocity assessment (CEP-style signals + execution-history velocity from DB).
/// The full CEP package (event-stream windows) is phase 2 — see docs/PLAN.md.
/// </summary>
[RuleGroup("pricing")]
public sealed class RiskAssessmentRule(AppDbContext db) : IRule<OrderContext>
{
    public string Code => "RISK_ASSESSMENT";
    public int Order => 60;
    public IReadOnlyList<string> DependsOn => ["CART_VALIDATION"];

    public async Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        decimal subtotal = facts.Get<decimal>("subtotal");
        DateTime since = DateTime.UtcNow.AddHours(-1);
        int recentExecutions = await db.Executions.AsNoTracking().CountAsync(
            e => e.TenantId == ctx.TenantId && e.CustomerId == ctx.Customer.Id && e.CreatedAt >= since, ct);

        int score = 0;
        var flags = new List<string>();
        void Add(int points, string flag) { score += points; flags.Add(flag); }

        if (ctx.Customer.OrdersLastHour + recentExecutions >= 10) Add(40, "order-velocity");
        else if (ctx.Customer.OrdersLastHour + recentExecutions >= 5) Add(20, "elevated-velocity");
        if (ctx.Customer.FailedPayments24h >= 3) Add(30, "failed-payments");
        if (ctx.Customer.CouponUses24h >= 5) Add(25, "coupon-abuse");
        if (subtotal >= ctx.Settings.HighValueThreshold) Add(20, "high-value");
        if (ctx.Customer.IsFirstOrder && subtotal >= ctx.Settings.HighValueThreshold / 2) Add(15, "new-customer-high-value");

        bool requiresReview = score >= ctx.Settings.ReviewRiskScoreThreshold;
        facts.Set("riskScore", score);
        facts.Set("riskFlags", flags);
        facts.Set("recentExecutionsLastHour", recentExecutions);
        facts.Set("requiresReview", requiresReview);
        if (requiresReview) Reasons.Add(facts, $"Điểm rủi ro {score} ({string.Join(", ", flags.Select(PricingLabels.RiskFlag))}) — cần duyệt tay.");
        return RuleResult.Applied(requiresReview
            ? $"Điểm rủi ro {score} đạt/vượt ngưỡng duyệt tay {ctx.Settings.ReviewRiskScoreThreshold}" +
              (flags.Count > 0 ? $" ({string.Join(", ", flags.Select(PricingLabels.RiskFlag))})" : "") +
              " — cần nhân viên kiểm tra trước khi chốt đơn."
            : $"Điểm rủi ro {score} dưới ngưỡng duyệt tay {ctx.Settings.ReviewRiskScoreThreshold} — không có dấu hiệu bất thường.");
    }
}

[RuleGroup("pricing")]
public sealed class FinalPricingRule : IRule<OrderContext>
{
    public string Code => "FINAL_PRICING";
    public int Order => 70;
    public IReadOnlyList<string> DependsOn =>
        ["STOCK_ELIGIBILITY", "DECISION_TABLE_PRICING", "COUPON_PROMOTION", "AUTO_PROMOTION",
         "RISK_ASSESSMENT",
         "LOYALTY_DISCOUNT", "SEASONAL_DISCOUNT", "FIRST_ORDER_DISCOUNT"];

    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        decimal subtotal = facts.Get<decimal>("subtotal");
        decimal rate = facts.Get<decimal>("tierDiscountRate")
                     + facts.Get<decimal>("extraDiscountRate")
                     + facts.Get<decimal>("LOYALTY_DISCOUNT:result")
                     + facts.Get<decimal>("SEASONAL_DISCOUNT:result")
                     + facts.Get<decimal>("FIRST_ORDER_DISCOUNT:result");
        decimal cappedRate = Math.Min(rate, ctx.Settings.MaxDiscountRate);
        if (cappedRate < rate) Reasons.Add(facts, $"Tổng giảm giá bị chặn ở mức tối đa {VndMoney.Percent(ctx.Settings.MaxDiscountRate)} của shop.");

        decimal rateDiscountAmount = VndMoney.Round(subtotal * cappedRate);
        decimal autoPromotion = facts.Get<decimal>("autoPromotionAmount");
        // discountAmount = every non-coupon discount (rate-based + auto
        // promotions), matching the Studio simulation's semantics.
        decimal discountAmount = rateDiscountAmount + autoPromotion;
        decimal coupon = facts.Get<decimal>("couponDiscountAmount");
        decimal merchandise = Math.Max(0m, subtotal - discountAmount - coupon);
        decimal shipping = facts.Get<bool>("freeShippingCoupon") ? 0m : VndMoney.Round(facts.Get<decimal>("shippingFee"));
        decimal taxRate = facts.Get<decimal>("taxRate");
        decimal tax = VndMoney.Round(merchandise * taxRate);
        decimal total = merchandise + shipping + tax;

        bool hardReject = !facts.Get<bool>("cartValid") || !facts.Get<bool>("stockOk");
        // Manual-review threshold applies to the order value BEFORE
        // discounts (subtotal): a 600.000đ order discounted to 432.000đ
        // still needs a human look, discounts must not bypass approval.
        bool highValue = subtotal >= ctx.Settings.HighValueThreshold;
        bool review = facts.Get<bool>("requiresReview") || highValue;
        string decision = hardReject ? "reject" : review ? "review" : "approve";
        facts.Set("requiresReview", review && !hardReject);
        if (!hardReject && highValue)
            Reasons.Add(facts, $"Đơn giá trị cao: tạm tính {VndMoney.Format(subtotal)} đạt ngưỡng duyệt tay {VndMoney.Format(ctx.Settings.HighValueThreshold)} — cần duyệt tay trước khi xác nhận.");

        facts.Set("totalDiscountRate", cappedRate);
        facts.Set("rateDiscountAmount", rateDiscountAmount);
        facts.Set("discountAmount", discountAmount);
        facts.Set("merchandiseTotal", merchandise);
        facts.Set("shippingFeeFinal", shipping);
        facts.Set("taxAmount", tax);
        facts.Set("grandTotal", total);
        facts.Set("decision", decision);
        return Task.FromResult(RuleResult.Applied(decision switch
        {
            "reject" => $"Đơn bị từ chối nên không chốt thanh toán (tổng tạm tính {VndMoney.Format(total)}).",
            "review" => $"Tổng cộng {VndMoney.Format(total)}; đơn cần duyệt tay trước khi xác nhận.",
            _ => $"Tổng cộng {VndMoney.Format(total)}; đơn được duyệt tự động."
        }));
    }
}

/// <summary>
/// Adapter for source-generated rules. Muonroi.RuleEngine.SourceGenerators 3.0.0 emits
/// Dependencies = [IMLog&lt;TRule&gt;] (its own ctor dependency), and RuleOrchestrator.Order()
/// treats Dependencies as rule-type dependencies and throws RuleDependency for IMLog.
/// The adapter delegates evaluation to the generated rule but exposes correct metadata.
/// Verified against the generated .g.cs output; see docs/RESEARCH.md.
/// </summary>
public abstract class GeneratedRuleAdapter(IRule<OrderContext> inner) : IRule<OrderContext>
{
    public string Code => inner.Code;
    public int Order => inner.Order;
    public IReadOnlyList<string> DependsOn => inner.DependsOn;
    public HookPoint HookPoint => inner.HookPoint;
    public RuleType Type => inner.Type;
    public string Name => inner.Name;
    public IEnumerable<Type> Dependencies => [];

    public async Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        RuleResult result = await inner.EvaluateAsync(ctx, facts, ct);
        if (!result.IsSuccess) return result;
        // The generated rule only returns a rate; 0% means the condition did
        // not match. Say so explicitly or the DecisionTrace would show a
        // 0% discount as "Đã áp dụng".
        decimal rate = facts.Get<decimal>($"{Code}:result");
        (string applied, string notApplied) = Code switch
        {
            "LOYALTY_DISCOUNT" => (
                $"Khách gắn bó {ctx.Customer.LoyaltyYears} năm nên được giảm thân thiết {VndMoney.Percent(rate)}.",
                $"Không giảm thân thiết: khách gắn bó {ctx.Customer.LoyaltyYears} năm (từ 2 năm giảm 2%, từ 5 năm giảm 5%)."),
            "SEASONAL_DISCOUNT" => (
                $"Đơn nằm trong đợt campaign/mùa vụ của shop nên được giảm {VndMoney.Percent(rate)}.",
                "Không giảm mùa vụ: đơn không nằm trong đợt campaign/mùa vụ nào của shop."),
            "FIRST_ORDER_DISCOUNT" => (
                $"Đây là đơn đầu tiên của khách nên được giảm {VndMoney.Percent(rate)}.",
                "Không giảm đơn đầu: khách đã từng đặt hàng trước đây."),
            _ => ($"Giảm {VndMoney.Percent(rate)}.", "Điều kiện giảm không khớp đơn này.")
        };
        return rate > 0 ? RuleResult.Applied(applied) : RuleResult.NotApplied(notApplied);
    }
}

public sealed class LoyaltyDiscountRule() : GeneratedRuleAdapter(new LOYALTY_DISCOUNTRule());
public sealed class SeasonalDiscountRule() : GeneratedRuleAdapter(new SEASONAL_DISCOUNTRule());
public sealed class FirstOrderDiscountRule() : GeneratedRuleAdapter(new FIRST_ORDER_DISCOUNTRule());
