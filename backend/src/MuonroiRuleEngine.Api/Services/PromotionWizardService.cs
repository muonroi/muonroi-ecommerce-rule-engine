using System.Text.Json;
using System.Text.RegularExpressions;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// "Tạo khuyến mãi" wizard for shop owners who do not code (P3 nhánh B,
/// SHOP-04/05/06): pick percent-or-fixed + minimum subtotal (+ optional
/// coupon code / customer tier), preview immediately on 600.000đ and
/// 400.000đ sample orders with the full "vì sao ra số này?" breakdown and
/// an explicit stacking warning, then save as a real, short pricing
/// workflow (Giỏ hàng → Khuyến mãi → Tổng kết) instead of editing the
/// 14-step sample flow.
///
/// Reuse, not a parallel engine: the preview runs the existing
/// WorkflowSimulationService (real Muonroi orchestrator baseline + the
/// customDiscount node). With a coupon code the discount lives in a real
/// PromotionRule (created on save) and the workflow carries a coupon node
/// accepting exactly that code — the coupon stays strictly opt-in, an
/// empty code never applies it. Without a code, saving creates a
/// Kind="auto" PromotionRule (P5-A, blind round 6) so the promotion
/// discounts real orders by itself; the graph metadata carries the
/// promotion name so simulation excludes that published rule and never
/// counts the previewed promotion twice. Before saving, the coupon does not exist
/// in the DB yet, so the preview simulates without a coupon and then
/// applies the wizard amount on top with the same FINAL_PRICING formulas
/// (merchandise floor 0, tax on merchandise), rebuilding the breakdown
/// through PricingExplanationBuilder so every money line reconciles.
/// </summary>
public sealed partial class PromotionWizardService(WorkflowSimulationService simulation)
{
    public static readonly decimal[] SampleSubtotals = [600_000m, 400_000m];
    public static readonly string[] Tiers = ["standard", "silver", "gold", "vip"];

    public sealed class Input
    {
        public string TenantId { get; set; } = "default";
        public string? Name { get; set; }
        /// <summary>percent | fixed</summary>
        public string Mode { get; set; } = "percent";
        /// <summary>Percent points (10 = 10%) or fixed VND amount.</summary>
        public decimal Value { get; set; }
        public decimal MinSubtotal { get; set; }
        public string? CouponCode { get; set; }
        public string? RequiredTier { get; set; }
        /// <summary>Sample customer tier for the preview; defaults to the
        /// required tier, else standard (P4-B) so the owner first sees
        /// exactly this promotion's discount, without VIP/loyalty
        /// stacking making the total hard to explain.</summary>
        public string? SampleTier { get; set; }
        /// <summary>draft | published (save only)</summary>
        public string Status { get; set; } = "published";
    }

    public sealed record Normalized(
        string Name, string Mode, decimal Value, decimal MinSubtotal,
        string? CouponCode, string? RequiredTier, string SampleTier,
        string Summary);

    public sealed record StackingLine(string Code, string Label, decimal Amount, string Note);

    public sealed record Sample(
        decimal Subtotal, string Label, bool WizardApplied, decimal WizardAmount,
        string WizardNote, IReadOnlyList<StackingLine> Stacking, decimal StackingTotal,
        IReadOnlyList<string> Warnings, IReadOnlyList<PriceBreakdownLine> Breakdown,
        IReadOnlyList<string> Reasons, string Decision, string DecisionExplanation,
        decimal MerchandiseTotal, decimal ShippingFee, decimal TaxAmount,
        decimal TotalDiscountAmount, decimal GrandTotal, decimal GrandTotalWithoutWizard);

    public sealed record Preview(
        string Name, string Summary, string? CouponCode, string SampleCustomerLabel,
        WorkflowGraph Graph, IReadOnlyList<Sample> Samples, IReadOnlyList<string> Warnings);

    [GeneratedRegex("^[A-Z0-9_-]{3,32}$")]
    private static partial Regex CouponPattern();

    /// <summary>Validate + normalize; errors are plain Vietnamese for the UI.</summary>
    public static (Normalized? Value, IReadOnlyList<string> Errors) Normalize(Input input)
    {
        var errors = new List<string>();
        string mode = (input.Mode ?? "").Trim().ToLowerInvariant();
        if (mode is not ("percent" or "fixed"))
            errors.Add("Hãy chọn giảm theo phần trăm (%) hoặc giảm số tiền cố định.");
        if (mode == "percent" && (input.Value <= 0 || input.Value > 100))
            errors.Add("Mức giảm theo phần trăm (%) phải lớn hơn 0 và không quá 100%.");
        if (mode == "fixed" && (input.Value <= 0 || input.Value > 1_000_000_000m))
            errors.Add("Số tiền giảm cố định phải lớn hơn 0đ.");
        if (input.MinSubtotal < 0 || input.MinSubtotal > 1_000_000_000m)
            errors.Add("Đơn tối thiểu không được âm (để 0 nếu áp dụng cho mọi đơn).");
        if (mode == "fixed" && input.MinSubtotal > 0 && input.Value > input.MinSubtotal)
            errors.Add(
                $"Số tiền giảm {VndMoney.Format(input.Value)} lớn hơn đơn tối thiểu " +
                $"{VndMoney.Format(input.MinSubtotal)} — khách mua đúng ngưỡng sẽ được giảm " +
                "nhiều hơn tiền hàng. Hãy giảm số tiền hoặc tăng đơn tối thiểu.");

        string? coupon = string.IsNullOrWhiteSpace(input.CouponCode)
            ? null : input.CouponCode.Trim().ToUpperInvariant();
        if (coupon is not null && !CouponPattern().IsMatch(coupon))
            errors.Add("Mã coupon chỉ gồm chữ không dấu, số, gạch ngang/gạch dưới, dài 3–32 ký tự (ví dụ SALE10).");

        string? requiredTier = NormalizeTier(input.RequiredTier, errors, "Hạng khách áp dụng");
        string? sampleTier = NormalizeTier(input.SampleTier, errors, "Hạng khách mẫu");
        string name = (input.Name ?? "").Trim();
        if (name.Length > 120)
            errors.Add("Tên khuyến mãi tối đa 120 ký tự.");
        if (errors.Count > 0) return (null, errors);

        string summary = Describe(mode, input.Value, input.MinSubtotal, coupon, requiredTier);
        if (name.Length == 0) name = "Khuyến mãi: " + summary;
        return (new Normalized(name, mode, input.Value, input.MinSubtotal, coupon,
            requiredTier, sampleTier ?? requiredTier ?? "standard", summary), errors);
    }

    private static string? NormalizeTier(string? tier, List<string> errors, string label)
    {
        if (string.IsNullOrWhiteSpace(tier)) return null;
        string normalized = tier.Trim().ToLowerInvariant();
        if (!Tiers.Contains(normalized))
        {
            errors.Add($"{label} chưa đúng — chọn: Thường, Silver, Gold hoặc VIP.");
            return null;
        }
        return normalized;
    }

    public static string Describe(string mode, decimal value, decimal minSubtotal,
        string? coupon, string? requiredTier)
    {
        string discount = mode == "fixed"
            ? $"giảm {VndMoney.Format(value)}"
            : $"giảm {value:0.##}%";
        string min = minSubtotal > 0
            ? $" cho đơn từ {VndMoney.Format(minSubtotal)}"
            : " cho mọi đơn";
        string tier = requiredTier is null
            ? "" : $", chỉ khách hạng {PricingLabels.Tier(requiredTier)}";
        string code = coupon is null
            ? " (tự áp dụng khi đủ điều kiện)"
            : $" khi khách nhập mã {coupon}";
        return discount + min + tier + code;
    }

    /// <summary>The short, real pricing workflow the wizard saves: three
    /// steps the owner can open, read and edit — never the 14-step sample.</summary>
    public static WorkflowGraph BuildGraph(Normalized promo)
    {
        Dictionary<string, JsonElement> Cfg(object value) =>
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                JsonSerializer.Serialize(value)) ?? new();
        WorkflowNode promoNode = promo.CouponCode is null
            ? new WorkflowNode
            {
                Id = "promo", Type = "customDiscount",
                Label = "Khuyến mãi: " + promo.Summary, Order = 55, X = 380, Y = 180,
                Config = Cfg(new
                {
                    mode = promo.Mode, value = promo.Value,
                    minSubtotal = promo.MinSubtotal,
                    requiredTier = promo.RequiredTier ?? ""
                })
            }
            : new WorkflowNode
            {
                Id = "promo", Type = "coupon",
                Label = "Khuyến mãi: " + promo.Summary, Order = 50, X = 380, Y = 180,
                Config = Cfg(new { code = promo.CouponCode })
            };
        return new WorkflowGraph
        {
            Workflow = "promotion-wizard",
            Metadata = new()
            {
                ["schema"] = "mui.engine.v2", ["templateType"] = "pricing",
                ["source"] = "promotion-wizard",
                ["promotionName"] = promo.Name
            },
            Nodes =
            [
                new() { Id = "cart", Type = "cart", Label = "Giỏ hàng", Order = 10, X = 60, Y = 180 },
                promoNode,
                new() { Id = "final", Type = "final", Label = "Tổng kết", Order = 70, X = 700, Y = 180 }
            ],
            Edges =
            [
                new() { From = "cart", To = "promo" },
                new() { From = "promo", To = "final" }
            ]
        };
    }

    /// <summary>Sample customer: loyalty years scale with the tier so the
    /// stacking warning shows the discounts a loyal customer really gets.</summary>
    public static (int LoyaltyYears, string Label) SampleCustomer(string tier)
    {
        int years = tier switch { "vip" => 6, "gold" => 3, "silver" => 2, _ => 0 };
        string label = years > 0
            ? $"Khách mẫu: hạng {PricingLabels.Tier(tier)}, gắn bó {years} năm " +
              "(chọn để thấy mức giảm chồng thực tế; khách thường sẽ giảm ít hơn)"
            : "Khách mẫu: hạng Thường (mặc định), chưa có ưu đãi theo hạng/thân thiết — " +
              "chọn hạng cao hơn ở ô Khách mẫu nếu muốn xem mức giảm chồng tối đa";
        return (years, label);
    }

    public async Task<Preview> PreviewAsync(
        string tenantId, Normalized promo, CancellationToken ct)
    {
        WorkflowGraph graph = BuildGraph(promo);
        (int loyaltyYears, string sampleLabel) = SampleCustomer(promo.SampleTier);
        var samples = new List<Sample>();
        foreach (decimal subtotal in SampleSubtotals)
            samples.Add(await PreviewSampleAsync(
                tenantId, promo, graph, subtotal, loyaltyYears, ct));
        return new Preview(promo.Name, promo.Summary, promo.CouponCode, sampleLabel,
            graph, samples,
            samples.SelectMany(s => s.Warnings).Distinct().ToList());
    }

    private async Task<Sample> PreviewSampleAsync(
        string tenantId, Normalized promo, WorkflowGraph graph,
        decimal subtotal, int loyaltyYears, CancellationToken ct)
    {
        var request = new PricingRequest
        {
            TenantId = tenantId,
            Customer = new CustomerInput
            {
                Id = "khach-mau-wizard", Name = "Khách mẫu",
                Tier = promo.SampleTier, LoyaltyYears = loyaltyYears
            },
            Items =
            [
                new CartItemInput
                {
                    Sku = "AO-KHOAC-DA", Name = "Áo khoác dạ nữ",
                    Category = "fashion", UnitPrice = subtotal, Quantity = 1, Stock = 10
                }
            ],
            // Coupon is opt-in: the simulation itself never enters a code.
            // Coupon mode applies the wizard amount below, labelled as
            // "khách đã nhập mã"; empty-code totals stay visible.
            CouponCode = null,
            Region = "VN-HCM", Country = "VN"
        };
        SimulateWorkflowResponse sim = await simulation.SimulateAsync(
            new SimulateWorkflowRequest { Graph = graph, Request = request }, ct);
        PricingResponse result = sim.Result
            ?? throw new InvalidOperationException(
                "Không chạy thử được khuyến mãi: " +
                string.Join(" ", sim.Errors.Select(e => e.Message)));

        bool eligible = subtotal >= promo.MinSubtotal &&
            (promo.RequiredTier is null ||
             string.Equals(promo.RequiredTier, promo.SampleTier, StringComparison.OrdinalIgnoreCase));
        decimal wizardAmount;
        string wizardNote;
        IReadOnlyList<PriceBreakdownLine> breakdown;
        IReadOnlyList<string> reasons;
        decimal merchandise, taxAmount, grandTotal, totalDiscount;
        decimal grandWithoutWizard;

        if (promo.CouponCode is null)
        {
            PriceBreakdownLine? line = result.Breakdown
                .FirstOrDefault(l => l.Code == "custom-discount-promo");
            wizardAmount = line is { Applied: true } ? -line.Amount : 0m;
            wizardNote = line?.Note ?? "Khuyến mãi chưa áp dụng cho đơn mẫu này.";
            breakdown = result.Breakdown;
            reasons = result.Reasons;
            merchandise = result.MerchandiseTotal;
            taxAmount = result.TaxAmount;
            grandTotal = result.GrandTotal;
            totalDiscount = result.TotalDiscountAmount;
            grandWithoutWizard = sim.Baseline?.GrandTotal ?? grandTotal;
        }
        else
        {
            wizardAmount = !eligible ? 0m
                : promo.Mode == "fixed"
                    ? Math.Min(promo.Value, subtotal)
                    : VndMoney.Round(subtotal * promo.Value / 100m);
            wizardNote = !eligible
                ? NotEligibleNote(promo, subtotal)
                : $"Coupon {promo.CouponCode} (khách đã nhập mã): " +
                  (promo.Mode == "fixed"
                      ? $"giảm cố định {VndMoney.Format(wizardAmount)}."
                      : $"giảm {promo.Value:0.##}% × tạm tính {VndMoney.Format(subtotal)} = " +
                        $"{VndMoney.Format(wizardAmount)}.") +
                  " Nếu khách để trống ô mã giảm giá, khoản này không được áp " +
                  "— hệ thống không tự áp mã nào.";
            // Rebuild money lines with the wizard coupon on top of the
            // simulated (coupon-empty) result, FINAL_PRICING formulas.
            // DiscountAmount already carries rate + auto-promotion
            // discounts; split them so the rebuilt lines label each part.
            decimal nonCouponDiscount = result.DiscountAmount;
            decimal autoDiscount = result.AutoPromotionDiscountAmount;
            decimal rateDiscount = nonCouponDiscount - autoDiscount;
            merchandise = Math.Max(0m, subtotal - nonCouponDiscount - wizardAmount);
            taxAmount = VndMoney.Round(merchandise * result.TaxRate);
            grandTotal = merchandise + result.ShippingFee + taxAmount;
            totalDiscount = nonCouponDiscount + wizardAmount;
            grandWithoutWizard = result.GrandTotal;
            PricingExplanation explanation = PricingExplanationBuilder.Build(
                new PricingExplanationInput
                {
                    Currency = result.Currency, Subtotal = subtotal,
                    Components = ComponentsFromFacts(result, promo, loyaltyYears),
                    MaxDiscountRate = MaxRateFromFacts(result, rateDiscount, subtotal),
                    RateDiscountAmount = rateDiscount,
                    ExtraDiscounts = result.AutoPromotions,
                    CouponCode = promo.CouponCode,
                    CouponStatus = eligible ? "applied" : "rejected",
                    CouponAmount = wizardAmount, CouponNote = wizardNote,
                    ShippingFee = result.ShippingFee,
                    ShippingNote = result.Breakdown
                        .FirstOrDefault(l => l.Code == "shipping")?.Note
                        ?? $"Phí vận chuyển {VndMoney.Format(result.ShippingFee)}.",
                    TaxRate = result.TaxRate, TaxAmount = taxAmount,
                    TaxSourceNote = "theo quốc gia VN (bảng thuế của shop)",
                    MerchandiseTotal = merchandise, GrandTotal = grandTotal,
                    Decision = result.Decision,
                    RiskScore = result.RiskScore, RiskThreshold = 60,
                    HighValueThreshold = 500_000m,
                    ReviewBasisAmount = subtotal, ReviewBasisLabel = "tạm tính"
                });
            breakdown = explanation.Lines;
            // Decision text comes from the real simulation (shop's own
            // thresholds), not the rebuilt explanation's defaults.
            reasons = [.. explanation.Lines
                .Where(l => l.Kind is "discount" or "coupon" or "shipping" or "tax" or "adjustment")
                .Select(l => l.Note), result.DecisionExplanation];
        }

        var stacking = breakdown
            .Where(l => l.Applied && l.Kind is "discount" or "coupon" && l.Amount < 0 &&
                        !l.Code.StartsWith("custom-discount-", StringComparison.Ordinal) &&
                        !(promo.CouponCode is not null && l.Code == "coupon"))
            .Select(l => new StackingLine(l.Code, l.Label, -l.Amount, l.Note))
            .ToList();
        decimal stackingTotal = stacking.Sum(s => s.Amount);
        var warnings = BuildWarnings(promo, subtotal, eligible, wizardAmount,
            stacking, stackingTotal, breakdown, totalDiscount);

        return new Sample(
            subtotal, $"Đơn mẫu {VndMoney.Format(subtotal)}",
            wizardAmount > 0, wizardAmount, wizardNote,
            stacking, stackingTotal, warnings, breakdown, reasons,
            result.Decision, result.DecisionExplanation,
            merchandise, result.ShippingFee, taxAmount,
            totalDiscount, grandTotal, grandWithoutWizard);
    }

    private static string NotEligibleNote(Normalized promo, decimal subtotal) =>
        subtotal < promo.MinSubtotal
            ? $"Coupon {promo.CouponCode} không áp dụng cho đơn mẫu này: tạm tính " +
              $"{VndMoney.Format(subtotal)} nhỏ hơn đơn tối thiểu " +
              $"{VndMoney.Format(promo.MinSubtotal)} của khuyến mãi."
            : $"Coupon {promo.CouponCode} không áp dụng: khuyến mãi chỉ dành cho hạng " +
              $"{PricingLabels.Tier(promo.RequiredTier)}, khách mẫu hạng " +
              $"{PricingLabels.Tier(promo.SampleTier)}.";

    private static List<string> BuildWarnings(
        Normalized promo, decimal subtotal, bool eligible, decimal wizardAmount,
        IReadOnlyList<StackingLine> stacking, decimal stackingTotal,
        IReadOnlyList<PriceBreakdownLine> breakdown, decimal totalDiscount)
    {
        var warnings = new List<string>();
        if (wizardAmount > 0 && stacking.Count > 0)
            warnings.Add(
                $"Cảnh báo giảm chồng trên đơn mẫu {VndMoney.Format(subtotal)}: ngoài khuyến mãi " +
                $"này ({VndMoney.Format(wizardAmount)}), khách mẫu còn được giảm thêm " +
                $"{VndMoney.Format(stackingTotal)} bởi {stacking.Count} khoản đang có: " +
                string.Join("; ", stacking.Select(s => $"{s.Label} −{VndMoney.Format(s.Amount)}")) +
                $". Tổng giảm {VndMoney.Format(totalDiscount)} " +
                $"({totalDiscount / subtotal * 100m:0.#}% tạm tính). " +
                "Hãy kiểm tra biên lợi nhuận trước khi xuất bản.");
        PriceBreakdownLine? cap = breakdown.FirstOrDefault(l => l.Code == "discount-cap");
        if (cap is not null)
            warnings.Add("Giới hạn giảm tối đa của shop đã chặn một phần giảm chồng: " + cap.Note);
        if (!eligible)
            warnings.Add(
                $"Đơn mẫu {VndMoney.Format(subtotal)} chưa đủ điều kiện nên khuyến mãi này " +
                "không giảm đồng nào ở đơn đó (xem lý do trong bảng chi tiết).");
        if (subtotal > 0 && totalDiscount / subtotal >= 0.5m)
            warnings.Add(
                $"Tổng giảm trên đơn mẫu {VndMoney.Format(subtotal)} tới " +
                $"{totalDiscount / subtotal * 100m:0.#}% tạm tính — rất cao, " +
                "chỉ xuất bản nếu shop chủ đích xả hàng.");
        return warnings;
    }

    private static IReadOnlyList<DiscountComponent> ComponentsFromFacts(
        PricingResponse result, Normalized promo, int loyaltyYears)
    {
        decimal Fact(string key) => result.Facts.TryGetValue(key, out object? v) && v is not null
            ? Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture) : 0m;
        return PricingExplanationBuilder.Components(
            promo.SampleTier, Fact("tierDiscountRate"), Fact("extraDiscountRate"),
            Fact("LOYALTY_DISCOUNT:result"), Fact("SEASONAL_DISCOUNT:result"),
            Fact("FIRST_ORDER_DISCOUNT:result"), loyaltyYears,
            isCampaignPeriod: false, isFirstOrder: false);
    }

    /// <summary>The shop cap that produced the simulated rate discount:
    /// when components exceed it, recover the capped rate so the rebuilt
    /// breakdown keeps the cap line; otherwise no cap binds.</summary>
    private static decimal MaxRateFromFacts(
        PricingResponse result, decimal rateDiscount, decimal subtotal)
    {
        decimal Fact(string key) => result.Facts.TryGetValue(key, out object? v) && v is not null
            ? Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture) : 0m;
        decimal rawRate = Fact("tierDiscountRate") + Fact("extraDiscountRate") +
            Fact("LOYALTY_DISCOUNT:result") + Fact("SEASONAL_DISCOUNT:result") +
            Fact("FIRST_ORDER_DISCOUNT:result");
        return subtotal > 0 && VndMoney.Round(subtotal * rawRate) > rateDiscount
            ? rateDiscount / subtotal
            : Math.Max(rawRate, 1m);
    }
}
