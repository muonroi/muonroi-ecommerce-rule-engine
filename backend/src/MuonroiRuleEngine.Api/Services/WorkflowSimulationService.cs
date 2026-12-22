using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Executes a Workflow Studio graph honestly:
/// 1. The baseline is the real Muonroi orchestrator result (PricingService,
///    without persisting audit) — compiled/source-generated rules, decision
///    tables, coupon promotion and risk all run for real.
/// 2. Dynamic Studio nodes (custom discount, shipping threshold/flat fee, tax
///    override, risk threshold, decision-table choice, coupon/tier override,
///    PDF output) are then applied in topological order on top of the
///    baseline facts, and totals/decision are recomputed with the same
///    formulas as FINAL_PRICING (discount cap, tax on merchandise, review
///    thresholds).
/// Fixed compiled nodes are shown locked in the UI; removing a dynamic node
/// or changing its config changes the simulated result for real.
/// </summary>
public sealed class WorkflowSimulationService(
    AppDbContext db, PricingService pricing, IDecisionTableExecutor tableExecutor)
{
    public static readonly string[] KnownTypes =
    [
        "cart", "stock", "tier", "generatedDiscount", "decisionTable", "coupon",
        "customDiscount", "shipping", "tax", "risk", "final", "pdfOutput"
    ];

    // ── Validation + topological order ──────────────────────────────────────
    public static (List<WorkflowValidationIssue> Errors, List<WorkflowValidationIssue> Warnings,
        List<WorkflowNode> Ordered) ValidateAndOrder(WorkflowGraph graph)
    {
        var errors = new List<WorkflowValidationIssue>();
        var warnings = new List<WorkflowValidationIssue>();
        var nodes = graph.Nodes ?? [];
        if (nodes.Count == 0)
            errors.Add(new("empty-graph", "Quy trình chưa có bước nào. Hãy kéo thả ít nhất một bước vào canvas.", null));

        var byId = new Dictionary<string, WorkflowNode>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowNode n in nodes)
        {
            if (string.IsNullOrWhiteSpace(n.Id))
                errors.Add(new("missing-id", "Có một bước chưa có mã định danh.", null));
            else if (!byId.TryAdd(n.Id, n))
                errors.Add(new("duplicate-id", $"Bước '{n.Id}' bị trùng mã.", n.Id));
            if (!KnownTypes.Contains(n.Type))
                errors.Add(new("unknown-type", $"Bước '{n.Label}' có loại không hỗ trợ: {n.Type}.", n.Id));
        }

        var edges = (graph.Edges ?? [])
            .Where(e => byId.ContainsKey(e.From) && byId.ContainsKey(e.To)).ToList();
        foreach (WorkflowEdge e in graph.Edges ?? [])
        {
            if (!byId.ContainsKey(e.From) || !byId.ContainsKey(e.To))
                errors.Add(new("bad-edge", $"Đường nối {e.From} → {e.To} trỏ tới bước không tồn tại.", null));
        }

        if (!nodes.Any(n => n.Type == "final"))
            errors.Add(new("missing-final",
                "Thiếu bước Tổng kết — quy trình cần một bước tổng kết để chốt giá và quyết định.", null));
        if (!nodes.Any(n => n.Type == "cart"))
            warnings.Add(new("missing-trigger",
                "Chưa có bước Giỏ hàng (điểm bắt đầu). Nên thêm để quy trình dễ hiểu.", null));

        // Kahn topological sort, stable by Order then label.
        var indegree = nodes.ToDictionary(n => n.Id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var outgoing = nodes.ToDictionary(n => n.Id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowEdge e in edges)
        {
            outgoing[e.From].Add(e.To);
            indegree[e.To]++;
        }
        var ready = nodes.Where(n => indegree[n.Id] == 0)
            .OrderBy(n => n.Order).ThenBy(n => n.Label).ToList();
        var ordered = new List<WorkflowNode>();
        while (ready.Count > 0)
        {
            WorkflowNode next = ready[0];
            ready.RemoveAt(0);
            ordered.Add(next);
            foreach (string to in outgoing[next.Id])
            {
                if (--indegree[to] == 0)
                {
                    ready.Add(byId[to]);
                    ready = ready.OrderBy(n => n.Order).ThenBy(n => n.Label).ToList();
                }
            }
        }
        if (ordered.Count < nodes.Count)
        {
            var inCycle = nodes.Where(n => !ordered.Contains(n)).Select(n => n.Id).ToList();
            errors.Add(new("cycle",
                $"Quy trình có vòng lặp giữa các bước: {string.Join(", ", inCycle)}. Hãy xoá một đường nối để phá vòng.",
                inCycle.FirstOrDefault()));
        }

        // Disconnected: not reachable from a cart/trigger node (when one exists),
        // or completely isolated (no edges at all) in a multi-node graph.
        var cart = nodes.FirstOrDefault(n => n.Type == "cart");
        if (cart is not null && nodes.Count > 1)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cart.Id };
            var queue = new Queue<string>([cart.Id]);
            while (queue.Count > 0)
                foreach (string to in outgoing[queue.Dequeue()])
                    if (seen.Add(to)) queue.Enqueue(to);
            foreach (WorkflowNode n in nodes.Where(n => !seen.Contains(n.Id)))
                warnings.Add(new("disconnected",
                    $"Bước '{n.Label}' chưa được nối vào quy trình nên sẽ không ảnh hưởng kết quả.", n.Id));
        }
        return (errors, warnings, ordered);
    }

    // ── Simulation ──────────────────────────────────────────────────────────
    public async Task<SimulateWorkflowResponse> SimulateAsync(
        SimulateWorkflowRequest input, CancellationToken ct)
    {
        WorkflowGraph graph = input.Graph;
        PricingRequest request = input.Request;
        var (errors, warnings, ordered) = ValidateAndOrder(graph);
        var response = new SimulateWorkflowResponse
        {
            Errors = errors,
            Warnings = warnings,
            ExecutionOrder = ordered.Select(n => n.Id).ToList()
        };
        if (errors.Count > 0) { response.IsValid = false; return response; }
        response.IsValid = true;

        var reachable = ReachableNodeIds(graph, ordered);
        bool Active(WorkflowNode n) => reachable.Contains(n.Id);

        // Coupon is opt-in: only the code entered in the sample cart is ever
        // evaluated. A coupon node's configured code is an allow-list label
        // ("this workflow accepts WELCOME10"), never a default that fills an
        // empty field. Tier nodes still override the sample cart.
        string? enteredCoupon = string.IsNullOrWhiteSpace(request.CouponCode)
            ? null : request.CouponCode.Trim().ToUpperInvariant();
        request.CouponCode = enteredCoupon;
        WorkflowNode? couponNode = ordered.FirstOrDefault(n => Active(n) && n.Type == "coupon");
        string? acceptedCoupon = couponNode is null ? null
            : GetString(couponNode, "code")?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(acceptedCoupon)) acceptedCoupon = null;
        string? couponGateStatus = null;
        string? couponGateNote = null;
        // P6-B: graph wizard khuyến mãi chỉ là MỘT khuyến mãi cộng thêm
        // vào tính giá thật, không phải toàn bộ pipeline — xuất bản nó
        // không tắt coupon đang có của shop. Gate coupon theo bước trên
        // graph (đúng cho quy trình tính giá tự dựng) từng làm preset
        // VIP + WELCOME10 báo "coupon không áp vì thiếu bước coupon"
        // trên graph wizard 3 bước, trong khi đơn thật vẫn được giảm mã.
        bool isWizardGraph = graph.Metadata.TryGetValue("source", out string? src)
            && src == "promotion-wizard";
        if (!isWizardGraph && enteredCoupon is not null && couponNode is null)
        {
            request.CouponCode = null;
            couponGateStatus = "disabled";
            couponGateNote = $"Coupon {enteredCoupon} không được áp: quy trình chưa có bước " +
                "Coupon đang được nối, nên mã bạn nhập không được xét.";
        }
        else if (!isWizardGraph && enteredCoupon is not null &&
                 acceptedCoupon is not null &&
                 !string.Equals(enteredCoupon, acceptedCoupon, StringComparison.Ordinal))
        {
            request.CouponCode = null;
            couponGateStatus = "mismatch";
            couponGateNote = $"Coupon {enteredCoupon} không được áp: quy trình này chỉ chấp nhận " +
                $"mã {acceptedCoupon}. Nhập đúng mã {acceptedCoupon} nếu muốn dùng, hoặc để trống để không áp coupon.";
        }
        foreach (WorkflowNode n in ordered.Where(Active))
        {
            if (n.Type == "tier" && GetString(n, "tierOverride") is { Length: > 0 } tier)
                request.Customer.Tier = tier;
        }

        // P5-A: the baseline is the real order pricing, including enabled
        // no-code auto promotions — except the very promotion this wizard
        // graph represents (its customDiscount node stands in for it, so
        // counting the published rule too would double the discount).
        if (graph.Metadata.TryGetValue("source", out string? source) &&
            source == "promotion-wizard" &&
            graph.Metadata.TryGetValue("promotionName", out string? promoName))
            request.ExcludeAutoPromotionName = promoName;
        (PricingResponse baseline, ShopSettings shop) =
            await pricing.EvaluateAsync(request, "studio-simulation", ct, persistAudit: false);
        response.Baseline = baseline;

        // Mutable pricing state seeded from real engine facts.
        decimal Fact(string key) => baseline.Facts.TryGetValue(key, out object? v) && v is not null
            ? Convert.ToDecimal(v, CultureInfo.InvariantCulture) : 0m;
        decimal subtotal = baseline.Subtotal;
        decimal tierRate = Fact("tierDiscountRate");
        decimal extraRate = Fact("extraDiscountRate");
        decimal loyaltyRate = Fact("LOYALTY_DISCOUNT:result");
        decimal seasonalRate = Fact("SEASONAL_DISCOUNT:result");
        decimal firstOrderRate = Fact("FIRST_ORDER_DISCOUNT:result");
        decimal generatedRate = loyaltyRate + seasonalRate + firstOrderRate;
        decimal couponAmount = baseline.CouponDiscountAmount;
        decimal autoAmount = baseline.AutoPromotionDiscountAmount;
        var autoLines = baseline.AutoPromotions.ToList();
        string couponStatus = couponGateStatus ?? baseline.CouponStatus;
        string? couponNote = couponGateNote;
        decimal customDiscount = 0m;
        var customLines = new List<ExtraDiscountLine>();
        decimal shipping = baseline.ShippingFee;
        string? shippingNote = null;
        decimal taxRate = baseline.TaxRate;
        string taxSourceNote = $"theo quốc gia {request.Country} (bảng thuế của shop)";
        int riskThreshold = shop.ReviewRiskScoreThreshold;
        string pdfType = "invoice";
        var explanations = new List<string>(baseline.Reasons);
        var effects = new List<NodeEffect>();
        // Parallel to effects: applied | notApplied | skipped | failed for
        // the explanation tree, plus an optional nested core trace per node
        // (decision-table nodes carry their table tree as a child).
        var nodeOutcomes = new List<string>();
        var nodeChildren = new List<TraceNodeView?>();
        int step = 0;
        // P6-A: AmountDelta is each node's signed contribution to the grand
        // total, and the contributions must sum exactly to it (blind round
        // 8: cart +600.000đ and final +432.000đ double-counted, tax/shipping
        // had no impact line). Each money component is claimed by the first
        // node that represents it; duplicates contribute 0, the final node
        // only carries any unrepresented remainder (auto promotions, cap,
        // floor) labelled as such — never the grand total again.
        var claimedComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Claim(string component) => claimedComponents.Add(component);
        // Effect index carrying the shipping / tax impact; patched to the
        // final amounts after totals are recomputed (a later node may
        // still change the fee/rate).
        int? shippingEffectIndex = null;
        int? taxEffectIndex = null;

        decimal Merchandise()
        {
            decimal rate = Math.Min(tierRate + extraRate + generatedRate, shop.MaxDiscountRate);
            decimal discount = VndMoney.Round(subtotal * rate);
            return Math.Max(0m, subtotal - discount - couponAmount - autoAmount - customDiscount);
        }

        foreach (WorkflowNode node in ordered)
        {
            step++;
            bool active = Active(node);
            string text;
            decimal? delta = null;
            bool ok = true;
            string outcome = "applied";
            TraceNodeView? traceChild = null;
            if (!active)
            {
                outcome = "skipped";
                text = $"Bước '{node.Label}' chưa nối vào quy trình — không áp dụng, không ảnh hưởng tổng tiền.";
                ok = false;
                if (node.Type == "customDiscount")
                    customLines.Add(new ExtraDiscountLine(
                        $"custom-discount-{node.Id}", node.Label, 0m, false, text));
            }
            else switch (node.Type)
            {
                case "cart":
                    // Every assumption behind the money is an explicit input
                    // here (P6-A): tier, loyalty years, region/country, coupon.
                    text = $"Giỏ hàng {VndMoney.Format(subtotal, shop.Currency)} " +
                           $"({request.Items.Sum(i => i.Quantity)} sản phẩm). " +
                           $"Đầu vào khách mẫu: hạng {PricingLabels.Tier(request.Customer.Tier)}, " +
                           $"gắn bó {request.Customer.LoyaltyYears} năm, " +
                           $"khu vực giao {request.Region}, quốc gia {request.Country}, " +
                           (enteredCoupon is null
                               ? "không nhập mã coupon."
                               : $"đã nhập mã coupon {enteredCoupon}.");
                    delta = Claim("subtotal") ? subtotal : 0m;
                    break;
                case "stock":
                    ok = baseline.Decision != "reject" || !baseline.Reasons.Any(r => r.Contains("Hết hàng"));
                    if (!ok) outcome = "failed";
                    text = ok ? "Đủ tồn kho cho mọi sản phẩm." : "Có sản phẩm hết hàng — đơn sẽ bị từ chối.";
                    break;
                case "tier":
                    if (tierRate == 0) outcome = "notApplied";
                    text = tierRate > 0
                        ? $"Hạng {PricingLabels.Tier(request.Customer.Tier)}: giảm {VndMoney.Percent(tierRate)}."
                        : $"Hạng {PricingLabels.Tier(request.Customer.Tier)}: chưa có giảm giá theo hạng.";
                    delta = Claim("tier") ? -VndMoney.Round(subtotal * tierRate) : 0m;
                    break;
                case "generatedDiscount":
                {
                    (string component, string label, decimal rate, string notApplied) =
                        node.Id.Contains("loyal", StringComparison.OrdinalIgnoreCase)
                            ? ("loyalty", "Giảm thân thiết", loyaltyRate,
                               $"khách gắn bó {request.Customer.LoyaltyYears} năm (từ 2 năm giảm 2%, từ 5 năm giảm 5%)")
                            : node.Id.Contains("season", StringComparison.OrdinalIgnoreCase)
                                ? ("seasonal", "Giảm mùa vụ/campaign", seasonalRate, "đơn không nằm trong đợt campaign/mùa vụ")
                                : ("first-order", "Giảm đơn đầu tiên", firstOrderRate, "khách đã từng đặt hàng trước đây");
                    if (rate == 0) outcome = "notApplied";
                    text = rate > 0
                        ? $"{label}: giảm {VndMoney.Percent(rate)} × {VndMoney.Format(subtotal, shop.Currency)} = " +
                          $"{VndMoney.Format(VndMoney.Round(subtotal * rate), shop.Currency)}" +
                          (component == "loyalty"
                              ? $" (đầu vào: khách gắn bó {request.Customer.LoyaltyYears} năm)."
                              : ".")
                        : $"{label}: không áp dụng vì {notApplied}.";
                    delta = Claim(component) ? -VndMoney.Round(subtotal * rate) : 0m;
                    break;
                }
                case "decisionTable":
                {
                    string tableId = GetString(node, "tableId") ?? "discount-pricing";
                    (string effect, decimal? amount, TraceNodeView? tableTrace) =
                        await ApplyDecisionTableAsync(
                            tableId, request, subtotal,
                            v => extraRate = v, v => shipping = v, v => taxRate = v, ct);
                    text = effect; traceChild = tableTrace;
                    // Claim this table's money component once; a tax table's
                    // amount is only known after merchandise is final, so it
                    // is patched in below (delta stays null until then).
                    string component = tableId switch
                    {
                        "shipping-pricing" => "shipping",
                        "tax-pricing" => "tax",
                        _ => "extra-discount"
                    };
                    if (Claim(component))
                    {
                        delta = amount;
                        if (component == "shipping") shippingEffectIndex = effects.Count;
                        if (component == "tax") taxEffectIndex = effects.Count;
                    }
                    else delta = 0m;
                    if (tableTrace is null) outcome = "failed";
                    else if (!tableTrace.Applied) outcome = "notApplied";
                    if (tableId == "shipping-pricing") shippingNote = effect;
                    if (tableId == "tax-pricing")
                        taxSourceNote = $"theo bảng thuế của shop (bước '{node.Label}')";
                    break;
                }
                case "coupon":
                    if (isWizardGraph)
                    {
                        // Bước coupon của wizard = khuyến mãi mã đang tạo;
                        // coupon khách nhập vẫn xét theo tính giá thật.
                        bool mine = enteredCoupon is not null &&
                            acceptedCoupon is not null &&
                            string.Equals(enteredCoupon, acceptedCoupon,
                                StringComparison.Ordinal);
                        if (mine && couponAmount > 0 &&
                            couponStatus == "applied")
                        {
                            text = couponNote ?? $"Coupon {enteredCoupon} " +
                                $"(bạn đã nhập): giảm {VndMoney.Format(couponAmount, shop.Currency)}.";
                            delta = -couponAmount;
                        }
                        else
                        {
                            outcome = "notApplied";
                            delta = 0m;
                            text = mine
                                ? $"Khuyến mãi mã {acceptedCoupon} chưa xuất bản " +
                                  "nên lượt chạy thử này chưa giảm khoản của mã " +
                                  "đó; xuất bản xong, khách nhập đúng mã sẽ " +
                                  "được giảm theo cấu hình khuyến mãi."
                                : $"Khuyến mãi này chỉ giảm khi khách nhập mã " +
                                  $"{acceptedCoupon}; đơn mẫu " +
                                  (enteredCoupon is null
                                      ? "chưa nhập mã nào"
                                      : $"đang nhập mã {enteredCoupon}") +
                                  " nên khoản của khuyến mãi này chưa áp. " +
                                  "Coupon đang có của shop (nếu khách nhập) " +
                                  "vẫn được xét như bản đang chạy thật.";
                        }
                        couponNote ??= baseline.Breakdown
                            .FirstOrDefault(l => l.Code == "coupon")?.Note;
                    }
                    else if (GetBool(node, "enabled") == false)
                    {
                        // Coupon contributes 0 when disabled — a positive
                        // delta here would invent money in the impact sum.
                        delta = 0m; Claim("coupon"); couponAmount = 0m;
                        if (baseline.Facts.TryGetValue("freeShippingCoupon", out object? fs) && fs is true)
                            shipping = Fact("shippingFee");
                        couponStatus = "disabled";
                        outcome = "notApplied";
                        couponNote = enteredCoupon is null
                            ? "Không áp coupon: ô mã giảm giá để trống và bước Coupon đang tắt trong quy trình."
                            : $"Coupon {enteredCoupon} không được áp: bước Coupon đang tắt trong quy trình.";
                        text = couponNote;
                    }
                    else if (enteredCoupon is null)
                    {
                        couponStatus = "none";
                        outcome = "notApplied";
                        couponNote = "Không áp coupon: ô mã giảm giá để trống. Coupon chỉ áp khi bạn nhập mã" +
                            (acceptedCoupon is not null
                                ? $" (quy trình này chấp nhận mã {acceptedCoupon} — nhập mã đó vào ô Coupon nếu muốn dùng)."
                                : " — hệ thống không tự áp mã nào.");
                        text = couponNote;
                        delta = 0m;
                    }
                    else if (couponGateNote is not null)
                    {
                        outcome = "notApplied";
                        text = couponGateNote;
                        delta = 0m;
                    }
                    else
                    {
                        couponNote = baseline.Facts.TryGetValue("couponNote", out object? cn)
                            ? cn?.ToString() : couponNote;
                        if (couponAmount == 0 && couponStatus != "applied") outcome = "notApplied";
                        text = couponNote ?? (couponAmount > 0
                            ? $"Coupon {enteredCoupon} (bạn đã nhập): giảm {VndMoney.Format(couponAmount, shop.Currency)}."
                            : $"Coupon {enteredCoupon}: không áp dụng được.");
                        delta = Claim("coupon") ? -couponAmount : 0m;
                    }
                    break;
                case "customDiscount":
                {
                    string mode = GetString(node, "mode") ?? "percent";
                    decimal value = GetDecimal(node, "value") ?? 0m;
                    decimal minSubtotal = GetDecimal(node, "minSubtotal") ?? 0m;
                    string requiredTier = GetString(node, "requiredTier") ?? "";
                    bool tierOk = requiredTier.Length == 0 ||
                        string.Equals(requiredTier, request.Customer.Tier, StringComparison.OrdinalIgnoreCase);
                    bool eligible = subtotal >= minSubtotal && tierOk;
                    if (!eligible || value <= 0)
                    {
                        outcome = "notApplied";
                        text = value <= 0
                            ? $"Bước '{node.Label}' chưa đặt mức giảm — bấm vào bước để cấu hình, nên chưa giảm đồng nào."
                            : subtotal < minSubtotal
                                ? $"Bước '{node.Label}' không áp dụng: tạm tính {VndMoney.Format(subtotal, shop.Currency)} " +
                                  $"nhỏ hơn ngưỡng {VndMoney.Format(minSubtotal, shop.Currency)} của bước này" +
                                  (mode == "fixed"
                                      ? $" (giảm cố định {VndMoney.Format(value, shop.Currency)} chỉ áp cho đơn từ {VndMoney.Format(minSubtotal, shop.Currency)})."
                                      : $" (giảm {value:0.##}% chỉ áp cho đơn từ {VndMoney.Format(minSubtotal, shop.Currency)}).")
                                : $"Bước '{node.Label}' không áp dụng: bước này chỉ dành cho hạng " +
                                  $"{requiredTier.ToUpperInvariant()}, khách hiện tại hạng {request.Customer.Tier.ToUpperInvariant()}.";
                        customLines.Add(new ExtraDiscountLine(
                            $"custom-discount-{node.Id}", node.Label, 0m, false, text));
                        explanations.Add(text);
                    }
                    else
                    {
                        decimal amount = mode == "fixed"
                            ? Math.Min(value, subtotal)
                            : VndMoney.Round(subtotal * value / 100m);
                        customDiscount += amount;
                        delta = -amount;
                        text = mode == "fixed"
                            ? $"Bước '{node.Label}': giảm cố định {VndMoney.Format(amount, shop.Currency)}" +
                              (minSubtotal > 0 ? $" vì tạm tính {VndMoney.Format(subtotal, shop.Currency)} đạt ngưỡng {VndMoney.Format(minSubtotal, shop.Currency)}." : ".")
                            : $"Bước '{node.Label}': giảm {value:0.##}% × tạm tính {VndMoney.Format(subtotal, shop.Currency)} = {VndMoney.Format(amount, shop.Currency)}" +
                              (minSubtotal > 0 ? $" (đơn đạt ngưỡng {VndMoney.Format(minSubtotal, shop.Currency)})." : ".");
                        customLines.Add(new ExtraDiscountLine(
                            $"custom-discount-{node.Id}", node.Label, amount, true, text));
                        explanations.Add(text);
                    }
                    break;
                }
                case "shipping":
                {
                    string mode = GetString(node, "mode") ?? "threshold";
                    decimal threshold = GetDecimal(node, "freeShippingThreshold") ?? 0m;
                    decimal flatFee = GetDecimal(node, "flatFee") ?? 0m;
                    if (mode == "flat" && flatFee > 0)
                    {
                        shipping = flatFee;
                        text = $"Phí vận chuyển cố định {VndMoney.Format(shipping, shop.Currency)} theo cấu hình bước '{node.Label}'.";
                        shippingNote = text;
                    }
                    else if (threshold > 0 && Merchandise() >= threshold)
                    {
                        shipping = 0m;
                        text = $"Miễn phí vận chuyển: tiền hàng sau giảm {VndMoney.Format(Merchandise(), shop.Currency)} " +
                               $"đạt ngưỡng miễn phí {VndMoney.Format(threshold, shop.Currency)} của bước '{node.Label}'.";
                        shippingNote = text;
                        explanations.Add(text);
                    }
                    else if (threshold > 0 && shipping > 0)
                    {
                        text = $"Chưa miễn phí vận chuyển: tiền hàng sau giảm {VndMoney.Format(Merchandise(), shop.Currency)} " +
                               $"nhỏ hơn ngưỡng miễn phí {VndMoney.Format(threshold, shop.Currency)}; " +
                               $"phí vận chuyển {VndMoney.Format(shipping, shop.Currency)} theo bảng phí khu vực {request.Region}.";
                        shippingNote = text;
                    }
                    else
                    {
                        text = shipping == 0
                            ? $"Miễn phí vận chuyển: tạm tính {VndMoney.Format(subtotal, shop.Currency)} đạt ngưỡng miễn phí " +
                              $"của khu vực {request.Region} trong bảng phí của shop (hoặc nhờ coupon miễn phí vận chuyển)."
                            : $"Phí vận chuyển {VndMoney.Format(shipping, shop.Currency)} theo khu vực {request.Region} " +
                              "trong bảng phí của shop (tạm tính chưa đạt ngưỡng miễn phí của khu vực này).";
                        shippingNote ??= text;
                    }
                    if (Claim("shipping")) shippingEffectIndex = effects.Count;
                    delta = shippingEffectIndex == effects.Count ? shipping : 0m;
                    break;
                }
                case "tax":
                {
                    decimal? overrideRate = GetDecimal(node, "taxRatePercent");
                    if (overrideRate is { } pct)
                    {
                        taxRate = pct / 100m;
                        taxSourceNote = $"theo cấu hình bước '{node.Label}' trong quy trình";
                        text = $"Thuế suất tuỳ chỉnh {pct:0.##}% (bước '{node.Label}'), tính trên tiền hàng sau giảm.";
                        explanations.Add(text);
                    }
                    else text = $"Thuế suất {VndMoney.Percent(taxRate)} theo quốc gia {request.Country} " +
                                "(bảng thuế của shop), tính trên tiền hàng sau giảm.";
                    // Impact line patched to the final tax amount below.
                    if (Claim("tax")) taxEffectIndex = effects.Count;
                    break;
                }
                case "risk":
                {
                    int? threshold = GetInt(node, "reviewThreshold");
                    if (threshold is { } t) riskThreshold = t;
                    bool risky = baseline.RiskScore >= riskThreshold;
                    bool highValue = subtotal >= shop.HighValueThreshold;
                    // Both manual-review gates, named (P6-A): the risk node
                    // must not read "an toàn / Không" while the final
                    // decision is "Cần duyệt tay: Có" because of the
                    // high-value threshold.
                    text = $"Điểm rủi ro {baseline.RiskScore} " +
                           (risky
                               ? $"đạt/vượt ngưỡng duyệt tay {riskThreshold} — cần duyệt tay vì rủi ro. "
                               : $"dưới ngưỡng duyệt tay {riskThreshold} — không cần duyệt tay vì rủi ro. ") +
                           $"Ngưỡng giá trị đơn: tạm tính {VndMoney.Format(subtotal, shop.Currency)} " +
                           (highValue
                               ? $"đạt/vượt ngưỡng duyệt tay {VndMoney.Format(shop.HighValueThreshold, shop.Currency)} " +
                                 "của shop — đây là lý do đơn cần duyệt tay ở bước Tổng kết, " +
                                 "dù điểm rủi ro không đạt ngưỡng."
                               : $"dưới ngưỡng duyệt tay {VndMoney.Format(shop.HighValueThreshold, shop.Currency)} của shop.") +
                           (risky || highValue
                               ? " Kết luận: cần duyệt tay trước khi chốt đơn."
                               : " Kết luận: không cần duyệt tay.");
                    ok = !(risky || highValue);
                    break;
                }
                case "final":
                    text = "Chốt tổng tiền và quyết định duyệt / duyệt tay / từ chối.";
                    break;
                case "pdfOutput":
                    pdfType = GetString(node, "documentType") ?? "invoice";
                    text = $"Sẽ xuất PDF: {PdfLabel(pdfType)}.";
                    break;
                default:
                    text = node.Label;
                    break;
            }
            effects.Add(new NodeEffect(node.Id, node.Type, node.Label, step, text, delta, ok));
            nodeOutcomes.Add(outcome);
            nodeChildren.Add(traceChild);
        }

        // Recompute totals with FINAL_PRICING formulas.
        decimal totalRate = Math.Min(tierRate + extraRate + generatedRate, shop.MaxDiscountRate);
        decimal discountAmount = VndMoney.Round(subtotal * totalRate);
        decimal merchandise = Math.Max(0m, subtotal - discountAmount - couponAmount - autoAmount - customDiscount);
        decimal taxAmount = VndMoney.Round(merchandise * taxRate);
        decimal grandTotal = merchandise + shipping + taxAmount;
        bool hardReject = baseline.Decision == "reject";
        // Same rule as FINAL_PRICING: threshold on pre-discount subtotal.
        bool requiresReview = baseline.RiskScore >= riskThreshold || subtotal >= shop.HighValueThreshold;
        string decision = hardReject ? "reject" : requiresReview ? "review" : "approve";
        if (!hardReject && subtotal >= shop.HighValueThreshold &&
            !explanations.Any(e => e.Contains("giá trị cao")))
            explanations.Add($"Đơn giá trị cao: tạm tính {VndMoney.Format(subtotal, shop.Currency)} đạt ngưỡng duyệt tay {VndMoney.Format(shop.HighValueThreshold, shop.Currency)} — cần duyệt tay trước khi xác nhận.");

        // Rebuild the full breakdown from the simulated state so every money
        // line reconciles with the result total.
        if (couponNode is null && enteredCoupon is null)
        {
            couponStatus = "none";
            couponNote ??= "Không áp coupon: ô mã giảm giá để trống (coupon chỉ áp khi bạn nhập mã).";
        }
        couponNote ??= baseline.Breakdown.FirstOrDefault(l => l.Code == "coupon")?.Note
            ?? "Không áp coupon: ô mã giảm giá để trống (coupon chỉ áp khi bạn nhập mã).";
        shippingNote ??= baseline.Breakdown.FirstOrDefault(l => l.Code == "shipping")?.Note
            ?? $"Phí vận chuyển {VndMoney.Format(shipping, shop.Currency)}.";
        PricingExplanation explanation = PricingExplanationBuilder.Build(new PricingExplanationInput
        {
            Currency = shop.Currency,
            Subtotal = subtotal,
            Components = PricingExplanationBuilder.Components(
                request.Customer.Tier, tierRate, extraRate,
                loyaltyRate, seasonalRate, firstOrderRate,
                request.Customer.LoyaltyYears, request.IsCampaignPeriod, request.Customer.IsFirstOrder),
            MaxDiscountRate = shop.MaxDiscountRate,
            RateDiscountAmount = discountAmount,
            ExtraDiscounts = [.. autoLines, .. customLines],
            CouponCode = enteredCoupon,
            CouponStatus = couponStatus,
            CouponAmount = couponAmount,
            CouponNote = couponNote,
            ShippingFee = shipping,
            ShippingNote = shippingNote,
            TaxRate = taxRate,
            TaxAmount = taxAmount,
            TaxSourceNote = taxSourceNote,
            MerchandiseTotal = merchandise,
            GrandTotal = grandTotal,
            Decision = decision,
            RejectNote = baseline.Reasons.FirstOrDefault(r =>
                r.Contains("Hết hàng") || r.Contains("Giỏ hàng không hợp lệ")),
            RiskScore = baseline.RiskScore,
            RiskThreshold = riskThreshold,
            RiskFlags = baseline.Facts.TryGetValue("riskFlags", out object? rf) && rf is List<string> flags
                ? flags : [],
            HighValueThreshold = shop.HighValueThreshold,
            ReviewBasisAmount = subtotal,
            ReviewBasisLabel = "tạm tính"
        });
        explanations = new List<string>(explanation.Explanations);
        // P6-A impact reconciliation: patch shipping/tax impact lines to
        // the final amounts, then the final node carries only the
        // remainder no canvas node represents (auto promotions, shop
        // discount cap, merchandise floor, rounding) — labelled, so the
        // impact lines sum exactly to the grand total and the final node
        // never double-counts it.
        if (shippingEffectIndex is { } shipIdx && shipIdx < effects.Count)
            effects[shipIdx] = effects[shipIdx] with { AmountDelta = shipping };
        if (taxEffectIndex is { } taxIdx && taxIdx < effects.Count)
            effects[taxIdx] = effects[taxIdx] with
            {
                AmountDelta = taxAmount,
                EffectText = effects[taxIdx].EffectText +
                    $" Thuế {VndMoney.Percent(taxRate)} × tiền hàng sau giảm " +
                    $"{VndMoney.Format(merchandise, shop.Currency)} = " +
                    $"{VndMoney.Format(taxAmount, shop.Currency)}."
            };
        decimal impactSum = effects
            .Where(e => e.Type != "final")
            .Sum(e => e.AmountDelta ?? 0m);
        decimal remainder = grandTotal - impactSum;
        bool finalPatched = false;
        for (int i = 0; i < effects.Count; i++)
            if (effects[i].Type == "final" && !finalPatched)
            {
                finalPatched = true;
                effects[i] = effects[i] with
                {
                    EffectText = $"Tổng cộng {VndMoney.Format(grandTotal, shop.Currency)} " +
                        "= cộng các dòng “Ảnh hưởng lên tổng tiền” của từng bước ở trên" +
                        (remainder != 0m
                            ? $", gồm {(remainder < 0 ? "−" : "+")}{VndMoney.Format(Math.Abs(remainder), shop.Currency)} " +
                              "từ các khoản nền của shop không có bước riêng trên canvas " +
                              "(khuyến mãi tự động, giới hạn giảm tối đa, làm tròn — xem bảng " +
                              "“Vì sao ra số này?”). Bước Tổng kết chỉ chốt số, không cộng " +
                              "tổng tiền thêm lần nữa. "
                            : ". Bước Tổng kết chỉ chốt số, không cộng tổng tiền thêm lần nữa. ") +
                        explanation.DecisionExplanation,
                    AmountDelta = remainder
                };
            }

        response.Result = new PricingResponse
        {
            ExecutionId = baseline.ExecutionId,
            Kind = "studio-simulation",
            TenantId = baseline.TenantId,
            Currency = baseline.Currency,
            Decision = decision,
            Subtotal = subtotal,
            TotalDiscountRate = totalRate,
            DiscountAmount = discountAmount + customDiscount + autoAmount,
            TotalDiscountAmount = discountAmount + customDiscount + autoAmount + couponAmount,
            CouponCode = enteredCoupon,
            CouponStatus = couponStatus,
            CouponDiscountAmount = couponAmount,
            AutoPromotionDiscountAmount = autoAmount,
            AutoPromotions = autoLines,
            MerchandiseTotal = merchandise,
            ShippingFee = shipping,
            TaxRate = taxRate,
            TaxAmount = taxAmount,
            GrandTotal = grandTotal,
            RequiresReview = requiresReview && !hardReject,
            RiskScore = baseline.RiskScore,
            Reasons = explanations,
            Breakdown = explanation.Lines,
            DecisionExplanation = explanation.DecisionExplanation,
            // Facts/trace phải chốt theo kết quả mô phỏng cuối cùng,
            // không giữ tổng/coupon của baseline (blind vòng 8: tổng
            // nội bộ 486.000đ lệch tổng hiển thị 408.240đ).
            Facts = SimulatedFacts(baseline.Facts, couponStatus,
                couponAmount, merchandise, shipping, taxAmount, grandTotal,
                decision, discountAmount + customDiscount + autoAmount +
                couponAmount),
            Trace = baseline.Trace,
            DecisionTrace = baseline.DecisionTrace is not null
                ? DecisionTraceViewBuilder.WithWorkflowNodes(
                    DecisionTraceViewBuilder.ReconcileSimulation(
                        baseline.DecisionTrace, shop.Currency,
                        couponStatus, couponNote, couponAmount,
                        merchandise, shipping, taxAmount, grandTotal,
                        decision, explanation.DecisionExplanation),
                    effects, nodeOutcomes, shop.Currency,
                    explanation.DecisionExplanation, nodeChildren)
                : null,
            DurationMs = baseline.DurationMs,
            EvaluatedAt = baseline.EvaluatedAt
        };
        response.DeltaVsBaseline = VndMoney.Round(grandTotal - baseline.GrandTotal);
        response.DecisionTrace = response.Result.DecisionTrace;
        response.NodeEffects = effects;
        response.Explanations = explanations;
        response.PdfDocumentType = pdfType;
        return response;
    }

    /// <summary>Baseline facts with the simulated money/coupon/decision
    /// written over them, so Advanced JSON and any fact reader see the
    /// same totals the result panel shows.</summary>
    private static Dictionary<string, object?> SimulatedFacts(
        IReadOnlyDictionary<string, object?> baselineFacts,
        string couponStatus, decimal couponAmount, decimal merchandise,
        decimal shipping, decimal taxAmount, decimal grandTotal,
        string decision, decimal totalDiscountAmount)
    {
        var facts = new Dictionary<string, object?>(
            baselineFacts, StringComparer.OrdinalIgnoreCase)
        {
            ["couponStatus"] = couponStatus,
            ["couponDiscountAmount"] = couponAmount,
            ["merchandiseTotal"] = merchandise,
            ["shippingFeeFinal"] = shipping,
            ["taxAmount"] = taxAmount,
            ["grandTotal"] = grandTotal,
            ["decision"] = decision,
            ["totalDiscountAmount"] = totalDiscountAmount
        };
        return facts;
    }

    private async Task<(string Effect, decimal? Amount, TraceNodeView? TableTrace)> ApplyDecisionTableAsync(
        string tableId, PricingRequest request, decimal subtotal,
        Action<decimal> setExtraRate, Action<decimal> setShipping, Action<decimal> setTaxRate,
        CancellationToken ct)
    {
        DecisionTableRecord? record =
            await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == request.TenantId && t.TableId == tableId, ct)
            ?? await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == "default" && t.TableId == tableId, ct);
        if (record is null) return ($"Không tìm thấy bảng quyết định '{tableId}'.", null, null);

        DecisionTable table = JsonSerializer.Deserialize<DecisionTable>(record.TableJson, SeedData.JsonOptions)
            ?? throw new InvalidOperationException($"Decision table '{tableId}' is corrupted.");
        var inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["tier"] = request.Customer.Tier.Trim().ToLowerInvariant(),
            ["subtotal"] = subtotal,
            ["region"] = request.Region,
            ["country"] = request.Country
        };
        // Traced: the table tree (rows áp/không áp + điều kiện) nests under
        // this workflow node in the explanation tree.
        DecisionTableExecutionResult result =
            await tableExecutor.ExecuteWithTraceAsync(table, inputs, ct);
        TraceNodeView? tableTrace = result.Trace is not null
            ? DecisionTraceViewBuilder.FromCore(result.Trace, "VND").Root
            : null;
        if (!result.Matched || result.Outputs.Count == 0)
            return ("Bảng quyết định không khớp dòng nào cho đơn này.", null, tableTrace);
        var outputs = result.Outputs[0].Outputs;
        decimal Val(string key) => outputs.TryGetValue(key, out object? v) && v is not null
            ? Convert.ToDecimal(v, CultureInfo.InvariantCulture) : 0m;

        if (outputs.ContainsKey("extraDiscountRate"))
        {
            decimal rate = Val("extraDiscountRate");
            setExtraRate(rate);
            return ($"Bảng quyết định: giảm thêm {VndMoney.Percent(rate)} theo hạng khách và giá trị đơn.",
                -VndMoney.Round(subtotal * rate), tableTrace);
        }
        if (outputs.ContainsKey("shippingFee"))
        {
            decimal fee = Val("shippingFee");
            setShipping(fee);
            return ($"Bảng quyết định: phí vận chuyển {VndMoney.Format(fee)}.", fee, tableTrace);
        }
        if (outputs.ContainsKey("taxRate"))
        {
            decimal rate = Val("taxRate");
            setTaxRate(rate);
            return ($"Bảng quyết định: thuế suất {VndMoney.Percent(rate)}.", null, tableTrace);
        }
        return ("Bảng quyết định đã chạy.", null, tableTrace);
    }

    private static HashSet<string> ReachableNodeIds(WorkflowGraph graph, List<WorkflowNode> ordered)
    {
        var cart = ordered.FirstOrDefault(n => n.Type == "cart");
        if (cart is null) return ordered.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outgoing = ordered.ToDictionary(n => n.Id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowEdge e in graph.Edges ?? [])
            if (outgoing.ContainsKey(e.From)) outgoing[e.From].Add(e.To);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cart.Id };
        var queue = new Queue<string>([cart.Id]);
        while (queue.Count > 0)
            foreach (string to in outgoing[queue.Dequeue()])
                if (seen.Add(to)) queue.Enqueue(to);
        return seen;
    }

    private static string PdfLabel(string type) => type switch
    {
        "quotation" => "Báo giá",
        "decision-report" => "Báo cáo quyết định giá",
        _ => "Hoá đơn"
    };

    // ── Config readers (known keys only) ────────────────────────────────────
    private static string? GetString(WorkflowNode node, string key) =>
        node.Config.TryGetValue(key, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static decimal? GetDecimal(WorkflowNode node, string key) =>
        node.Config.TryGetValue(key, out JsonElement v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDecimal() : null;

    private static int? GetInt(WorkflowNode node, string key) =>
        node.Config.TryGetValue(key, out JsonElement v) && v.ValueKind == JsonValueKind.Number
            ? (int)v.GetDecimal() : null;

    private static bool? GetBool(WorkflowNode node, string key) =>
        node.Config.TryGetValue(key, out JsonElement v) &&
        v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}
