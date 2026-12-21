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

        // Coupon / tier nodes override the sample cart before the real engine runs.
        foreach (WorkflowNode n in ordered.Where(Active))
        {
            if (n.Type == "coupon" && GetString(n, "code") is { Length: > 0 } code)
                request.CouponCode = code;
            if (n.Type == "tier" && GetString(n, "tierOverride") is { Length: > 0 } tier)
                request.Customer.Tier = tier;
        }

        (PricingResponse baseline, ShopSettings shop) =
            await pricing.EvaluateAsync(request, "studio-simulation", ct, persistAudit: false);
        response.Baseline = baseline;

        // Mutable pricing state seeded from real engine facts.
        decimal Fact(string key) => baseline.Facts.TryGetValue(key, out object? v) && v is not null
            ? Convert.ToDecimal(v, CultureInfo.InvariantCulture) : 0m;
        decimal subtotal = baseline.Subtotal;
        decimal tierRate = Fact("tierDiscountRate");
        decimal extraRate = Fact("extraDiscountRate");
        decimal generatedRate = Fact("LOYALTY_DISCOUNT:result")
                              + Fact("SEASONAL_DISCOUNT:result")
                              + Fact("FIRST_ORDER_DISCOUNT:result");
        decimal couponAmount = baseline.CouponDiscountAmount;
        decimal customDiscount = 0m;
        decimal shipping = baseline.ShippingFee;
        decimal taxRate = baseline.TaxRate;
        int riskThreshold = shop.ReviewRiskScoreThreshold;
        string pdfType = "invoice";
        var explanations = new List<string>(baseline.Reasons);
        var effects = new List<NodeEffect>();
        int step = 0;

        decimal Merchandise()
        {
            decimal rate = Math.Min(tierRate + extraRate + generatedRate, shop.MaxDiscountRate);
            decimal discount = VndMoney.Round(subtotal * rate);
            return Math.Max(0m, subtotal - discount - couponAmount - customDiscount);
        }

        foreach (WorkflowNode node in ordered)
        {
            step++;
            bool active = Active(node);
            string text;
            decimal? delta = null;
            bool ok = true;
            if (!active)
            {
                text = "Chưa nối vào quy trình — không áp dụng.";
                ok = false;
            }
            else switch (node.Type)
            {
                case "cart":
                    text = $"Giỏ hàng {VndMoney.Format(subtotal, shop.Currency)} ({request.Items.Sum(i => i.Quantity)} sản phẩm).";
                    delta = subtotal;
                    break;
                case "stock":
                    ok = baseline.Decision != "reject" || !baseline.Reasons.Any(r => r.Contains("Hết hàng"));
                    text = ok ? "Đủ tồn kho cho mọi sản phẩm." : "Có sản phẩm hết hàng — đơn sẽ bị từ chối.";
                    break;
                case "tier":
                    text = tierRate > 0
                        ? $"Hạng {PricingLabels.Tier(request.Customer.Tier)}: giảm {VndMoney.Percent(tierRate)}."
                        : $"Hạng {PricingLabels.Tier(request.Customer.Tier)}: chưa có giảm giá theo hạng.";
                    delta = -VndMoney.Round(subtotal * tierRate);
                    break;
                case "generatedDiscount":
                    text = "Quy tắc giảm giá tự động đã chạy trong hệ thống tính giá thật.";
                    break;
                case "decisionTable":
                {
                    string tableId = GetString(node, "tableId") ?? "discount-pricing";
                    (string effect, decimal? amount) = await ApplyDecisionTableAsync(
                        tableId, request, subtotal,
                        v => extraRate = v, v => shipping = v, v => taxRate = v, ct);
                    text = effect; delta = amount;
                    break;
                }
                case "coupon":
                    if (GetBool(node, "enabled") == false)
                    {
                        delta = couponAmount; couponAmount = 0m;
                        text = "Coupon đã tắt trong quy trình — không giảm nữa.";
                    }
                    else
                    {
                        text = couponAmount > 0
                            ? $"Mã giảm giá {request.CouponCode}: giảm {VndMoney.Format(couponAmount, shop.Currency)}."
                            : $"Mã giảm giá {request.CouponCode ?? "(không có)"}: không áp dụng được.";
                        delta = -couponAmount;
                    }
                    break;
                case "customDiscount":
                {
                    string mode = GetString(node, "mode") ?? "percent";
                    decimal value = GetDecimal(node, "value") ?? 0m;
                    decimal minSubtotal = GetDecimal(node, "minSubtotal") ?? 0m;
                    string requiredTier = GetString(node, "requiredTier") ?? "";
                    bool eligible = subtotal >= minSubtotal &&
                        (requiredTier.Length == 0 ||
                         string.Equals(requiredTier, request.Customer.Tier, StringComparison.OrdinalIgnoreCase));
                    if (!eligible || value <= 0)
                    {
                        text = value <= 0
                            ? "Chưa đặt mức giảm — bấm vào bước để cấu hình."
                            : "Đơn chưa đủ điều kiện cho mức giảm này.";
                    }
                    else
                    {
                        decimal amount = mode == "fixed"
                            ? Math.Min(value, subtotal)
                            : VndMoney.Round(subtotal * value / 100m);
                        customDiscount += amount;
                        delta = -amount;
                        text = mode == "fixed"
                            ? $"Giảm cố định {VndMoney.Format(amount, shop.Currency)}."
                            : $"Giảm thêm {value:0.##}% = {VndMoney.Format(amount, shop.Currency)}.";
                        explanations.Add($"Bước '{node.Label}': {text}");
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
                        text = $"Phí vận chuyển cố định {VndMoney.Format(shipping, shop.Currency)}.";
                    }
                    else if (threshold > 0 && Merchandise() >= threshold)
                    {
                        shipping = 0m;
                        text = $"Miễn phí vận chuyển vì đơn từ {VndMoney.Format(threshold, shop.Currency)}.";
                        explanations.Add(text);
                    }
                    else
                    {
                        text = shipping == 0
                            ? "Miễn phí vận chuyển theo bảng giá/coupon."
                            : $"Phí vận chuyển {VndMoney.Format(shipping, shop.Currency)}.";
                    }
                    delta = shipping;
                    break;
                }
                case "tax":
                {
                    decimal? overrideRate = GetDecimal(node, "taxRatePercent");
                    if (overrideRate is { } pct)
                    {
                        taxRate = pct / 100m;
                        text = $"Thuế suất tuỳ chỉnh {pct:0.##}%.";
                        explanations.Add(text);
                    }
                    else text = $"Thuế suất {VndMoney.Percent(taxRate)} theo quốc gia {request.Country}.";
                    break;
                }
                case "risk":
                {
                    int? threshold = GetInt(node, "reviewThreshold");
                    if (threshold is { } t) riskThreshold = t;
                    bool review = baseline.RiskScore >= riskThreshold;
                    text = $"Điểm rủi ro {baseline.RiskScore} (ngưỡng duyệt {riskThreshold})" +
                           (review ? " — cần duyệt tay." : " — an toàn.");
                    ok = !review;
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
        }

        // Recompute totals with FINAL_PRICING formulas.
        decimal totalRate = Math.Min(tierRate + extraRate + generatedRate, shop.MaxDiscountRate);
        decimal discountAmount = VndMoney.Round(subtotal * totalRate);
        decimal merchandise = Math.Max(0m, subtotal - discountAmount - couponAmount - customDiscount);
        decimal taxAmount = VndMoney.Round(merchandise * taxRate);
        decimal grandTotal = merchandise + shipping + taxAmount;
        bool hardReject = baseline.Decision == "reject";
        // Same rule as FINAL_PRICING: threshold on pre-discount subtotal.
        bool requiresReview = baseline.RiskScore >= riskThreshold || subtotal >= shop.HighValueThreshold;
        string decision = hardReject ? "reject" : requiresReview ? "review" : "approve";
        if (!hardReject && subtotal >= shop.HighValueThreshold &&
            !explanations.Any(e => e.Contains("giá trị cao")))
            explanations.Add($"Đơn giá trị cao: tạm tính {VndMoney.Format(subtotal, shop.Currency)} đạt ngưỡng duyệt tay {VndMoney.Format(shop.HighValueThreshold, shop.Currency)} — cần duyệt tay trước khi xác nhận.");

        response.Result = new PricingResponse
        {
            ExecutionId = baseline.ExecutionId,
            Kind = "studio-simulation",
            TenantId = baseline.TenantId,
            Currency = baseline.Currency,
            Decision = decision,
            Subtotal = subtotal,
            TotalDiscountRate = totalRate,
            DiscountAmount = discountAmount + customDiscount,
            CouponDiscountAmount = couponAmount,
            MerchandiseTotal = merchandise,
            ShippingFee = shipping,
            TaxRate = taxRate,
            TaxAmount = taxAmount,
            GrandTotal = grandTotal,
            RequiresReview = requiresReview && !hardReject,
            RiskScore = baseline.RiskScore,
            Reasons = explanations,
            Facts = baseline.Facts,
            Trace = baseline.Trace,
            DurationMs = baseline.DurationMs,
            EvaluatedAt = baseline.EvaluatedAt
        };
        response.DeltaVsBaseline = VndMoney.Round(grandTotal - baseline.GrandTotal);
        response.NodeEffects = effects;
        response.Explanations = explanations;
        response.PdfDocumentType = pdfType;
        return response;
    }

    private async Task<(string Effect, decimal? Amount)> ApplyDecisionTableAsync(
        string tableId, PricingRequest request, decimal subtotal,
        Action<decimal> setExtraRate, Action<decimal> setShipping, Action<decimal> setTaxRate,
        CancellationToken ct)
    {
        DecisionTableRecord? record =
            await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == request.TenantId && t.TableId == tableId, ct)
            ?? await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == "default" && t.TableId == tableId, ct);
        if (record is null) return ($"Không tìm thấy bảng quyết định '{tableId}'.", null);

        DecisionTable table = JsonSerializer.Deserialize<DecisionTable>(record.TableJson, SeedData.JsonOptions)
            ?? throw new InvalidOperationException($"Decision table '{tableId}' is corrupted.");
        var inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["tier"] = request.Customer.Tier.Trim().ToLowerInvariant(),
            ["subtotal"] = subtotal,
            ["region"] = request.Region,
            ["country"] = request.Country
        };
        DecisionTableExecutionResult result = await tableExecutor.ExecuteAsync(table, inputs, ct);
        if (!result.Matched || result.Outputs.Count == 0)
            return ("Bảng quyết định không khớp dòng nào.", null);
        var outputs = result.Outputs[0].Outputs;
        decimal Val(string key) => outputs.TryGetValue(key, out object? v) && v is not null
            ? Convert.ToDecimal(v, CultureInfo.InvariantCulture) : 0m;

        if (outputs.ContainsKey("extraDiscountRate"))
        {
            decimal rate = Val("extraDiscountRate");
            setExtraRate(rate);
            return ($"Bảng quyết định: giảm thêm {VndMoney.Percent(rate)} theo hạng khách và giá trị đơn.",
                -VndMoney.Round(subtotal * rate));
        }
        if (outputs.ContainsKey("shippingFee"))
        {
            decimal fee = Val("shippingFee");
            setShipping(fee);
            return ($"Bảng quyết định: phí vận chuyển {VndMoney.Format(fee)}.", fee);
        }
        if (outputs.ContainsKey("taxRate"))
        {
            decimal rate = Val("taxRate");
            setTaxRate(rate);
            return ($"Bảng quyết định: thuế suất {VndMoney.Percent(rate)}.", null);
        }
        return ("Bảng quyết định đã chạy.", null);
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
