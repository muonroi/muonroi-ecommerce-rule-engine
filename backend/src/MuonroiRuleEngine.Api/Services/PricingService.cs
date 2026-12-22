using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Core;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Rules;

namespace MuonroiRuleEngine.Api.Services;

public sealed class UnknownTenantException(string tenantId)
    : Exception($"Unknown tenant/shop '{tenantId}'. Seeded tenants: default, fashion-shop.");

/// <summary>Application service: resolve tenant → run Muonroi orchestrator → persist audit.</summary>
public sealed class PricingService(
    AppDbContext db,
    RuleOrchestrator<OrderContext> orchestrator,
    TraceCollector trace,
    Muonroi.Logging.Abstractions.IMLog<PricingService> log,
    AuditService? audit = null)
{
    public async Task<(PricingResponse Response, ShopSettings Settings)> EvaluateAsync(
        PricingRequest request, string kind, CancellationToken ct, bool persistAudit = true)
    {
        Shop shop = await db.Shops.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == request.TenantId, ct)
            ?? throw new UnknownTenantException(request.TenantId);
        var settings = new ShopSettings(shop.TenantId, shop.ShopName, shop.BrandColor, shop.Currency,
            shop.HighValueThreshold, shop.MaxDiscountRate, shop.ReviewRiskScoreThreshold);
        var context = new OrderContext { Request = request, Settings = settings };

        var sw = Stopwatch.StartNew();
        // BestEffort: collect every rule outcome/reason instead of throwing on first failure.
        // Traced path (core DecisionTrace): same run, plus the explanation
        // tree — every rule applied/not-applied/skipped/failed with reason
        // and before/after fact changes, decision tables nested under their
        // rule. Plain ExecuteWithResultAsync collects no trace. Resource
        // limits still apply on the traced path: the core resolves
        // RuleExecutionLimits.Default (configured in Program.cs) when the
        // call passes no explicit RuleExecutionRequest.
        OrchestratorResult result = await orchestrator.ExecuteWithTraceAsync(
            context, ExecutionMode.BestEffort, cancellationToken: ct);
        sw.Stop();

        FactBag f = result.Facts;
        var response = new PricingResponse
        {
            ExecutionId = Guid.NewGuid(),
            Kind = kind,
            TenantId = shop.TenantId,
            Currency = shop.Currency,
            Decision = f.Get<string>("decision") ?? "reject",
            Subtotal = VndMoney.Round(f.Get<decimal>("subtotal")),
            TotalDiscountRate = f.Get<decimal>("totalDiscountRate"),
            DiscountAmount = VndMoney.Round(f.Get<decimal>("discountAmount")),
            CouponDiscountAmount = VndMoney.Round(f.Get<decimal>("couponDiscountAmount")),
            AutoPromotionDiscountAmount = VndMoney.Round(f.Get<decimal>("autoPromotionAmount")),
            AutoPromotions = f.TryGet<IReadOnlyList<ExtraDiscountLine>>(
                "autoPromotionLines", out IReadOnlyList<ExtraDiscountLine>? autoLines)
                && autoLines is not null ? autoLines : [],
            MerchandiseTotal = VndMoney.Round(f.Get<decimal>("merchandiseTotal")),
            ShippingFee = VndMoney.Round(f.Get<decimal>("shippingFeeFinal")),
            TaxRate = f.Get<decimal>("taxRate"),
            TaxAmount = VndMoney.Round(f.Get<decimal>("taxAmount")),
            GrandTotal = VndMoney.Round(f.Get<decimal>("grandTotal")),
            RequiresReview = f.Get<bool>("requiresReview"),
            RiskScore = f.Get<int>("riskScore"),
            Reasons = f.TryGet<List<string>>(Reasons.Key, out List<string>? reasons) && reasons is not null ? reasons : [],
            Facts = new Dictionary<string, object?>(f.AsReadOnly()),
            Trace = trace.Entries.OrderBy(t => t.Order).ToList(),
            DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            EvaluatedAt = DateTimeOffset.UtcNow
        };

        // Full reconciling breakdown ("Vì sao ra số này?"): every stacked
        // discount with its amount, coupon opt-in state, shipping, tax base
        // and the manual-review thresholds — including rules that did not
        // apply and why. Non-money reasons (stock/cart) stay in front.
        PricingExplanation explanation = PricingExplanationBuilder.Build(
            BuildExplanationInput(request, settings, f, response));
        response.Breakdown = explanation.Lines;
        response.DecisionExplanation = explanation.DecisionExplanation;
        // Explanation tree for Studio: core DecisionTrace when the package
        // provides it (3.1.0-dev local feed), legacy adapter otherwise —
        // same contract either way, source label states which one ran.
        response.DecisionTrace = result.Trace is not null
            ? DecisionTraceViewBuilder.FromCore(
                result.Trace, response.Currency, explanation.Lines,
                explanation.DecisionExplanation)
            : DecisionTraceViewBuilder.FromLegacy(
                response.Trace, response.Currency, explanation.Lines,
                explanation.DecisionExplanation);
        response.TotalDiscountAmount = response.DiscountAmount + response.CouponDiscountAmount;
        response.CouponCode = f.TryGet<string>("couponCode", out string? entered) ? entered : null;
        response.CouponStatus = f.Get<string>("couponStatus") ?? "none";
        var uncovered = response.Reasons
            .Where(r => r.Contains("Hết hàng") || r.Contains("Giỏ hàng không hợp lệ"))
            .ToList();
        response.Reasons = [.. uncovered, .. explanation.Explanations];

        using (log.BeginProperty("TenantId", shop.TenantId))
        {
            if (response.Decision == "approve")
                log.Info("Pricing {Kind} tenant {TenantId}: decision {Decision}, total {GrandTotal} {Currency}, " +
                         "risk {RiskScore}, rules {RuleCount}, {DurationMs}ms",
                    kind, shop.TenantId, response.Decision, response.GrandTotal, response.Currency,
                    response.RiskScore, response.Trace.Count, response.DurationMs);
            else
                log.Warn("Pricing {Kind} tenant {TenantId}: decision {Decision}, total {GrandTotal} {Currency}, " +
                         "risk {RiskScore}, reasons {Reasons}, {DurationMs}ms",
                    kind, shop.TenantId, response.Decision, response.GrandTotal, response.Currency,
                    response.RiskScore, string.Join("; ", response.Reasons), response.DurationMs);
        }

        // Studio simulations run on every edit: they must not pollute the audit
        // history nor inflate the risk-velocity execution count.
        if (persistAudit)
        {
            db.Executions.Add(new ExecutionRecord
            {
                Id = response.ExecutionId,
                Kind = kind,
                TenantId = shop.TenantId,
                CustomerId = request.Customer.Id,
                Decision = response.Decision,
                GrandTotal = response.GrandTotal,
                RequestJson = JsonSerializer.Serialize(request, SeedData.JsonOptions),
                ResponseJson = JsonSerializer.Serialize(response, SeedData.JsonOptions),
                DurationMs = response.DurationMs,
                CreatedAt = response.EvaluatedAt.UtcDateTime
            });
            await db.SaveChangesAsync(ct);
            // P5-A: applying a no-code promotion to a real pricing/order
            // evaluation leaves a Nhật ký entry (simulation never reaches
            // here: persistAudit=false).
            if (audit is not null && response.AutoPromotionDiscountAmount > 0)
                await audit.RecordAsync(shop.TenantId, "", "promotion.auto.applied",
                    $"Khuyến mãi tự động (không mã) đã giảm " +
                    $"{VndMoney.Format(response.AutoPromotionDiscountAmount)} cho " +
                    $"{(kind == "order" ? "đơn hàng" : "lượt tính giá")} tạm tính " +
                    $"{VndMoney.Format(response.Subtotal)} của khách {request.Customer.Id}: " +
                    string.Join("; ", response.AutoPromotions.Where(l => l.Applied)
                        .Select(l => $"{l.Label} −{VndMoney.Format(l.Amount)}")) +
                    $". Tổng cộng {VndMoney.Format(response.GrandTotal)}.",
                    targetType: "Promotion", targetId: response.ExecutionId.ToString(), ct: ct);
        }
        return (response, settings);
    }

    private static PricingExplanationInput BuildExplanationInput(
        PricingRequest request, ShopSettings settings, FactBag f, PricingResponse r)
    {
        var components = PricingExplanationBuilder.Components(
            f.Get<string>("tier") ?? request.Customer.Tier,
            f.Get<decimal>("tierDiscountRate"), f.Get<decimal>("extraDiscountRate"),
            f.Get<decimal>("LOYALTY_DISCOUNT:result"), f.Get<decimal>("SEASONAL_DISCOUNT:result"),
            f.Get<decimal>("FIRST_ORDER_DISCOUNT:result"),
            request.Customer.LoyaltyYears, request.IsCampaignPeriod, request.Customer.IsFirstOrder);
        bool freeShipCoupon = f.Get<bool>("freeShippingCoupon");
        string shippingNote = freeShipCoupon
            ? "Miễn phí vận chuyển nhờ coupon bạn đã nhập."
            : r.ShippingFee == 0
                ? $"Miễn phí vận chuyển: tạm tính {MoneyText.Format(r.Subtotal, r.Currency)} đạt ngưỡng miễn phí của khu vực {request.Region} trong bảng phí vận chuyển của shop."
                : $"Phí vận chuyển {MoneyText.Format(r.ShippingFee, r.Currency)} theo khu vực {request.Region} trong bảng phí của shop (tạm tính chưa đạt ngưỡng miễn phí của khu vực này).";
        string? rejectNote = r.Decision == "reject"
            ? r.Reasons.FirstOrDefault(x => x.Contains("Hết hàng") || x.Contains("Giỏ hàng không hợp lệ"))
            : null;
        return new PricingExplanationInput
        {
            Currency = r.Currency,
            Subtotal = r.Subtotal,
            Components = components,
            MaxDiscountRate = settings.MaxDiscountRate,
            RateDiscountAmount = VndMoney.Round(f.Get<decimal>("rateDiscountAmount")),
            ExtraDiscounts = r.AutoPromotions,
            CouponCode = f.TryGet<string>("couponCode", out string? code) ? code : null,
            CouponStatus = f.Get<string>("couponStatus") ?? "none",
            CouponAmount = r.CouponDiscountAmount,
            CouponNote = f.Get<string>("couponNote") ??
                "Không áp coupon: ô mã giảm giá để trống (coupon chỉ áp khi bạn nhập mã).",
            ShippingFee = r.ShippingFee,
            ShippingNote = shippingNote,
            TaxRate = r.TaxRate,
            TaxAmount = r.TaxAmount,
            TaxSourceNote = $"theo quốc gia {request.Country} (bảng thuế của shop)",
            MerchandiseTotal = r.MerchandiseTotal,
            GrandTotal = r.GrandTotal,
            Decision = r.Decision,
            RejectNote = rejectNote,
            RiskScore = r.RiskScore,
            RiskThreshold = settings.ReviewRiskScoreThreshold,
            RiskFlags = f.TryGet<List<string>>("riskFlags", out List<string>? flags) && flags is not null ? flags : [],
            HighValueThreshold = settings.HighValueThreshold,
            // Engine compares pre-discount subtotal with the threshold.
            ReviewBasisAmount = r.Subtotal,
            ReviewBasisLabel = "tạm tính"
        };
    }
}
