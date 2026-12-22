using System.Globalization;
using Muonroi.RuleEngine.Abstractions;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// One before/after value change in the explanation tree, already formatted
/// for a shop owner ("Tạm tính: chưa có → 600.000đ"). <see cref="Before"/>/
/// <see cref="After"/> keep the raw values for the Advanced JSON view only.
/// </summary>
public sealed record TraceChangeView(
    string Key, string Label, string BeforeText, string AfterText,
    object? Before, object? After);

/// <summary>
/// One node of the "Vì sao ra kết quả này?" explanation tree. This is the
/// demo's presentation contract over the core <see cref="TraceNode"/>:
/// same tree shape (code/kind/outcome/reason/changes/children), but every
/// label and reason is Vietnamese and end-user readable — raw codes and
/// JSON stay in the Advanced section of the UI.
/// </summary>
public sealed record TraceNodeView(
    string NodeId, string Code, string Name, string Kind, string KindLabel,
    string Outcome, string OutcomeLabel, bool Applied, string Reason,
    double DurationMs, IReadOnlyList<TraceChangeView> Changes,
    IReadOnlyList<TraceNodeView> Children,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>Explanation tree for one pricing / workflow-simulate execution.</summary>
public sealed record DecisionTraceView(
    string TraceId, string Source, string SourceLabel,
    DateTimeOffset StartedAt, double DurationMs, TraceNodeView Root);

/// <summary>
/// Maps the core DecisionTrace (Muonroi.RuleEngine.Abstractions, emitted by
/// RuleOrchestrator.ExecuteWithTraceAsync and the decision-table executor)
/// into <see cref="DecisionTraceView"/>. When the core trace is unavailable
/// (package without DecisionTrace — i.e. before the local feed from
/// docs/LOCAL-NUGET-FEED.md is built), <see cref="FromLegacy"/> adapts the
/// demo's flat RuleTraceEntry list + price breakdown into the same contract
/// so the UI never has two shapes to render.
/// </summary>
public static class DecisionTraceViewBuilder
{
    /// <summary>Core trace -> Vietnamese explanation tree. Breakdown lines
    /// enrich rule nodes with the reconciled money amount/reason (the core
    /// knows the rule ran; the breakdown knows what it cost).</summary>
    public static DecisionTraceView FromCore(
        DecisionTrace trace, string currency,
        IReadOnlyList<PriceBreakdownLine>? breakdown = null,
        string? decisionExplanation = null)
    {
        var ctx = new MapContext(currency, breakdown ?? [], decisionExplanation);
        return new DecisionTraceView(
            trace.TraceId, trace.Source,
            "Cây giải thích từ lõi Muonroi (DecisionTrace)",
            trace.StartedAt, Math.Round(trace.Duration.TotalMilliseconds, 2),
            MapNode(trace.Root, ctx, isRoot: true));
    }

    /// <summary>Adapter fallback: flat legacy trace + breakdown -> same tree
    /// contract. Used only when the orchestrator returned no core trace
    /// (old package); the source label says so honestly.</summary>
    public static DecisionTraceView FromLegacy(
        IReadOnlyList<RuleTraceEntry> legacyTrace, string currency,
        IReadOnlyList<PriceBreakdownLine>? breakdown = null,
        string? decisionExplanation = null)
    {
        var ctx = new MapContext(currency, breakdown ?? [], decisionExplanation);
        var children = legacyTrace.OrderBy(t => t.Order).Select(t =>
        {
            TraceOutcome outcome = t.IsSuccess ? TraceOutcome.Applied : TraceOutcome.Failed;
            string reason = t.Errors.Count > 0
                ? TranslateReason(string.Join("; ", t.Errors), t.RuleCode, outcome)
                : EnrichReason(t.RuleCode, null, ctx)
                  ?? DefaultReason(t.RuleCode, outcome);
            return new TraceNodeView(
                Guid.NewGuid().ToString("N"), t.RuleCode, RuleName(t.RuleCode),
                nameof(TraceNodeKind.Rule), KindLabel(TraceNodeKind.Rule),
                outcome.ToString(), OutcomeLabel(outcome),
                outcome == TraceOutcome.Applied, reason,
                Math.Round(t.DurationMs, 2), [], [],
                new Dictionary<string, string> { ["order"] = t.Order.ToString(CultureInfo.InvariantCulture) });
        }).ToList();
        bool anyFailed = children.Any(c => c.Outcome == nameof(TraceOutcome.Failed));
        var root = new TraceNodeView(
            Guid.NewGuid().ToString("N"), "pricing", "Tính giá đơn hàng",
            nameof(TraceNodeKind.Execution), KindLabel(TraceNodeKind.Execution),
            (anyFailed ? TraceOutcome.Failed : TraceOutcome.Applied).ToString(),
            OutcomeLabel(anyFailed ? TraceOutcome.Failed : TraceOutcome.Applied),
            !anyFailed,
            decisionExplanation ?? "Các quy tắc tính giá đã chạy theo thứ tự bên dưới.",
            Math.Round(children.Sum(c => c.DurationMs), 2), [], children,
            new Dictionary<string, string>());
        return new DecisionTraceView(
            Guid.NewGuid().ToString("N"), "demo-legacy-adapter",
            "Cây giải thích dựng từ trace cũ của demo (chờ package lõi có " +
            "DecisionTrace qua local feed — xem docs/LOCAL-NUGET-FEED.md)",
            DateTimeOffset.UtcNow, root.DurationMs, root);
    }

    /// <summary>
    /// Workflow simulate tree: the core pricing tree (baseline) and the
    /// Studio nodes the user configured, as two readable groups under one
    /// root. <paramref name="nodeOutcomes"/> is parallel to
    /// <paramref name="effects"/> (applied | notApplied | skipped | failed),
    /// decided by the simulation where the eligibility context lives.
    /// </summary>
    public static DecisionTraceView WithWorkflowNodes(
        DecisionTraceView baseline, IReadOnlyList<NodeEffect> effects,
        IReadOnlyList<string> nodeOutcomes, string currency,
        string? decisionExplanation = null,
        IReadOnlyList<TraceNodeView?>? nodeChildren = null)
    {
        var workflowChildren = effects.Select((effect, i) =>
        {
            TraceOutcome outcome = (i < nodeOutcomes.Count ? nodeOutcomes[i] : "applied") switch
            {
                "notApplied" => TraceOutcome.NotApplied,
                "skipped" => TraceOutcome.Skipped,
                "failed" => TraceOutcome.Failed,
                _ => TraceOutcome.Applied
            };
            // Every money step shows its impact, including 0đ (free
            // shipping / no tax) — a missing line reads as "not counted".
            // The impact lines sum exactly to the grand total (P6-A).
            var changes = effect.AmountDelta is { } delta
                ? new List<TraceChangeView>
                {
                    new("amountDelta", "Ảnh hưởng lên tổng tiền",
                        "—", delta == 0m
                            ? MoneyText.Format(0m, currency) + " (không đổi tổng)"
                            : (delta < 0 ? "−" : "+") + MoneyText.Format(Math.Abs(delta), currency),
                        null, delta)
                }
                : [];
            return new TraceNodeView(
                effect.NodeId, effect.Type, effect.Label,
                nameof(TraceNodeKind.Rule), "Bước trong quy trình",
                outcome.ToString(), OutcomeLabel(outcome),
                outcome == TraceOutcome.Applied, effect.EffectText,
                0, changes,
                nodeChildren is not null && i < nodeChildren.Count &&
                nodeChildren[i] is { } child ? [child] : [],
                new Dictionary<string, string>
                {
                    ["step"] = effect.Step.ToString(CultureInfo.InvariantCulture),
                    ["nodeType"] = effect.Type
                });
        }).ToList();

        TraceNodeView Group(string code, string name, string reason,
            IReadOnlyList<TraceNodeView> children) => new(
            Guid.NewGuid().ToString("N"), code, name,
            nameof(TraceNodeKind.SubFlow), KindLabel(TraceNodeKind.SubFlow),
            TraceOutcome.Applied.ToString(), OutcomeLabel(TraceOutcome.Applied),
            true, reason, 0, [], children, new Dictionary<string, string>());

        bool anyFailed = workflowChildren.Any(c => c.Outcome == nameof(TraceOutcome.Failed))
            || baseline.Root.Outcome == nameof(TraceOutcome.Failed);
        var root = new TraceNodeView(
            baseline.Root.NodeId, "workflow-simulation", "Chạy thử quy trình tính giá",
            nameof(TraceNodeKind.Execution), KindLabel(TraceNodeKind.Execution),
            (anyFailed ? TraceOutcome.Failed : TraceOutcome.Applied).ToString(),
            OutcomeLabel(anyFailed ? TraceOutcome.Failed : TraceOutcome.Applied),
            !anyFailed,
            decisionExplanation ?? baseline.Root.Reason,
            baseline.DurationMs, [],
            [
                Group("core-pricing", "Tính giá gốc bằng lõi Muonroi",
                    "Quy tắc có sẵn của shop chạy thật trên giỏ hàng mẫu: hạng khách, " +
                    "bảng quyết định, coupon, khuyến mãi tự động, rủi ro và chốt tổng.",
                    baseline.Root.Children),
                Group("workflow-nodes", "Các bước bạn cấu hình trong quy trình",
                    "Từng bước trên canvas theo thứ tự chạy: bước nào áp dụng, " +
                    "bước nào không và vì sao. Cộng các dòng “Ảnh hưởng lên " +
                    "tổng tiền” của từng bước sẽ ra đúng tổng cộng — bước " +
                    "Tổng kết chỉ chốt số, không cộng thêm lần nữa.",
                    workflowChildren)
            ],
            baseline.Root.Metadata);
        return baseline with { Root = root };
    }

    /// <summary>
    /// P6-B (blind vòng 8, preset VIP + WELCOME10): cây giải thích của
    /// lượt chạy thử từng tự mâu thuẫn — nhóm tính giá gốc giữ nguyên
    /// chốt tổng của baseline (vd 486.000đ) và trạng thái coupon của
    /// baseline, trong khi tổng hiển thị đã gồm bước giảm trên canvas /
    /// coupon bị gate bởi quy trình (vd 408.240đ, coupon không áp).
    /// Hàm này chốt lại hai nút COUPON_PROMOTION + FINAL_PRICING theo
    /// đúng kết quả mô phỏng cuối cùng, để cây, bảng tiền và tổng
    /// hiển thị luôn cùng một con số.
    /// </summary>
    public static DecisionTraceView ReconcileSimulation(
        DecisionTraceView baseline, string currency,
        string couponStatus, string couponNote, decimal couponAmount,
        decimal merchandiseTotal, decimal shippingFee, decimal taxAmount,
        decimal grandTotal,
        string decision, string decisionExplanation)
    {
        TraceChangeView MoneyChange(string key, string label, decimal value) =>
            new(key, label, "—", MoneyText.Format(value, currency), null, value);

        TraceNodeView Map(TraceNodeView node)
        {
            if (node.Code.Equals("COUPON_PROMOTION",
                    StringComparison.OrdinalIgnoreCase))
            {
                bool applied = couponStatus == "applied" && couponAmount > 0;
                return node with
                {
                    Outcome = (applied
                        ? TraceOutcome.Applied : TraceOutcome.NotApplied).ToString(),
                    OutcomeLabel = OutcomeLabel(applied
                        ? TraceOutcome.Applied : TraceOutcome.NotApplied),
                    Applied = applied,
                    Reason = couponNote,
                    Changes =
                    [
                        MoneyChange("couponDiscountAmount",
                            "Tiền giảm từ coupon", couponAmount),
                        new TraceChangeView("couponStatus", "Trạng thái coupon",
                            "—", CouponStatusLabel(couponStatus),
                            null, couponStatus)
                    ],
                    Children = []
                };
            }
            if (node.Code.Equals("FINAL_PRICING",
                    StringComparison.OrdinalIgnoreCase))
            {
                return node with
                {
                    Reason = $"Tổng cộng {MoneyText.Format(grandTotal, currency)} " +
                             $"(tiền hàng sau giảm {MoneyText.Format(merchandiseTotal, currency)}" +
                             $" + phí vận chuyển {MoneyText.Format(shippingFee, currency)}" +
                             $" + thuế {MoneyText.Format(taxAmount, currency)}). " +
                             decisionExplanation,
                    Changes =
                    [
                        MoneyChange("merchandiseTotal",
                            "Tiền hàng sau giảm", merchandiseTotal),
                        MoneyChange("taxAmount", "Tiền thuế", taxAmount),
                        MoneyChange("grandTotal", "Tổng cộng", grandTotal),
                        new TraceChangeView("decision", "Quyết định", "—",
                            decision switch
                            {
                                "approve" => "Duyệt tự động",
                                "review" => "Cần duyệt tay",
                                "reject" => "Từ chối",
                                _ => decision
                            }, null, decision)
                    ],
                    Children = []
                };
            }
            return node.Children.Count == 0
                ? node
                : node with { Children = node.Children.Select(Map).ToList() };
        }

        return baseline with { Root = Map(baseline.Root) };
    }

    private static string CouponStatusLabel(string status) => status switch
    {
        "applied" => "Đã áp dụng",
        "none" => "Không nhập mã",
        "rejected" => "Mã không dùng được",
        "disabled" => "Đang tắt / quy trình chưa có bước Coupon",
        "mismatch" => "Sai mã quy trình chấp nhận",
        _ => status
    };

    // ── Core node mapping ───────────────────────────────────────────────────

    private sealed record MapContext(
        string Currency, IReadOnlyList<PriceBreakdownLine> Breakdown,
        string? DecisionExplanation);

    private static TraceNodeView MapNode(TraceNode node, MapContext ctx, bool isRoot = false)
    {
        string reason = EnrichReason(node.Code, node.Reason, ctx)
            ?? TranslateReason(node.Reason, node.Code, node.Outcome, node);
        if (isRoot && ctx.DecisionExplanation is { Length: > 0 } decision)
            reason = decision;
        // P6-A: the risk node alone must not read "Cần duyệt tay: Không"
        // while the final decision is "Có" — name the second gate (order
        // value threshold) right on the risk node.
        if (node.Code.Equals("RISK_ASSESSMENT", StringComparison.OrdinalIgnoreCase) &&
            ctx.DecisionExplanation is { Length: > 0 } decisionText &&
            decisionText.Contains("ngưỡng duyệt tay"))
            reason += $" Lưu ý hai cổng duyệt tay: bước này chỉ xét điểm rủi ro; " +
                      $"kết luận cuối còn xét ngưỡng giá trị đơn. {decisionText}";
        // Root changes duplicate every child's before/after; the children
        // carry the readable detail, so the root stays a summary.
        var changes = isRoot
            ? []
            : node.Changes
                .Where(c => !HiddenChangeKeys.Contains(c.Key))
                .Select(c => MapChange(c, ctx.Currency, node.Code))
                .ToList();
        return new TraceNodeView(
            node.NodeId, node.Code, NodeName(node), node.Kind.ToString(),
            KindLabel(node.Kind), node.Outcome.ToString(),
            OutcomeLabel(node.Outcome), node.Outcome == TraceOutcome.Applied,
            reason, Math.Round(node.Duration.TotalMilliseconds, 2),
            changes,
            node.Children.Select(c => MapNode(c, ctx)).ToList(),
            node.Metadata);
    }

    private static readonly HashSet<string> HiddenChangeKeys =
        new(StringComparer.OrdinalIgnoreCase) { "reasons", "decisionTableRows" };

    /// <summary>Breakdown line that explains a rule's money effect, if any.</summary>
    private static string? EnrichReason(string code, string? coreReason, MapContext ctx)
    {
        string? breakdownCode = code.ToUpperInvariant() switch
        {
            "CUSTOMER_TIER" => "tier-discount",
            "LOYALTY_DISCOUNT" => "loyalty-discount",
            "SEASONAL_DISCOUNT" => "seasonal-discount",
            "FIRST_ORDER_DISCOUNT" => "first-order-discount",
            "DECISION_TABLE_PRICING" => "decision-table-discount",
            "COUPON_PROMOTION" => "coupon",
            "FINAL_PRICING" => "grand-total",
            _ => null
        };
        if (breakdownCode is not null)
        {
            PriceBreakdownLine? line = ctx.Breakdown.FirstOrDefault(l => l.Code == breakdownCode);
            if (line is not null)
                return code.Equals("FINAL_PRICING", StringComparison.OrdinalIgnoreCase)
                    && ctx.DecisionExplanation is { Length: > 0 } decision
                    ? $"{line.Note} {decision}"
                    : line.Note;
        }
        if (code.Equals("AUTO_PROMOTION", StringComparison.OrdinalIgnoreCase))
        {
            // Auto-promotion lines are the breakdown discount lines that are
            // not one of the five stacked components / coupon / cap.
            var auto = ctx.Breakdown.Where(l => l.Kind == "discount" &&
                l.Code is not ("tier-discount" or "decision-table-discount" or
                    "loyalty-discount" or "seasonal-discount" or
                    "first-order-discount" or "discount-cap")).ToList();
            if (auto.Count > 0)
                return string.Join(" ", auto.Select(l => l.Note));
        }
        return null;
    }

    // ── Vietnamese labels ───────────────────────────────────────────────────

    public static string OutcomeLabel(TraceOutcome outcome) => outcome switch
    {
        TraceOutcome.Applied => "Đã áp dụng",
        TraceOutcome.NotApplied => "Không áp dụng",
        TraceOutcome.Skipped => "Không chạy",
        TraceOutcome.Failed => "Không đạt",
        TraceOutcome.Error => "Có lỗi",
        _ => outcome.ToString()
    };

    private static string KindLabel(TraceNodeKind kind) => kind switch
    {
        TraceNodeKind.Execution => "Lượt tính",
        TraceNodeKind.Rule => "Quy tắc",
        TraceNodeKind.DecisionTable => "Bảng quyết định",
        TraceNodeKind.DecisionTableRow => "Dòng trong bảng",
        TraceNodeKind.Condition => "Điều kiện",
        TraceNodeKind.SubFlow => "Nhóm bước",
        _ => kind.ToString()
    };

    private static string NodeName(TraceNode node) => node.Kind switch
    {
        TraceNodeKind.Execution => "Tính giá đơn hàng",
        TraceNodeKind.Rule => RuleName(node.Code, node.Name),
        TraceNodeKind.DecisionTable => TableName(node.Code, node.Name),
        TraceNodeKind.DecisionTableRow =>
            string.IsNullOrWhiteSpace(node.Name) ? $"Dòng {node.Code}" : node.Name!,
        TraceNodeKind.Condition => FactLabel(node.Code),
        _ => string.IsNullOrWhiteSpace(node.Name) ? node.Code : node.Name!
    };

    private static string RuleName(string code, string? fallback = null) =>
        code.ToUpperInvariant() switch
        {
            "CART_VALIDATION" => "Kiểm tra giỏ hàng",
            "STOCK_ELIGIBILITY" => "Kiểm tra tồn kho",
            "CUSTOMER_TIER" => "Giảm theo hạng khách",
            "LOYALTY_DISCOUNT" => "Giảm thân thiết",
            "SEASONAL_DISCOUNT" => "Giảm mùa vụ/campaign",
            "FIRST_ORDER_DISCOUNT" => "Giảm đơn đầu tiên",
            "DECISION_TABLE_PRICING" => "Bảng quyết định của shop (giảm thêm, vận chuyển, thuế)",
            "COUPON_PROMOTION" => "Coupon khách đã nhập",
            "AUTO_PROMOTION" => "Khuyến mãi tự động (không cần mã)",
            "RISK_ASSESSMENT" => "Đánh giá rủi ro / duyệt tay",
            "FINAL_PRICING" => "Chốt tổng tiền và quyết định",
            _ => string.IsNullOrWhiteSpace(fallback) ? code : fallback!
        };

    private static string TableName(string code, string? fallback = null) =>
        code.ToLowerInvariant() switch
        {
            "discount-pricing" => "Bảng giảm thêm theo hạng khách và giá trị đơn",
            "shipping-pricing" => "Bảng phí vận chuyển theo khu vực và giá trị đơn",
            "tax-pricing" => "Bảng thuế suất theo quốc gia",
            _ => string.IsNullOrWhiteSpace(fallback) ? code : fallback!
        };

    private static string DefaultReason(string code, TraceOutcome outcome) => outcome switch
    {
        TraceOutcome.Applied => $"{RuleName(code)} đã áp dụng cho đơn này.",
        TraceOutcome.NotApplied => $"{RuleName(code)} đã được xét nhưng không áp dụng cho đơn này.",
        TraceOutcome.Skipped => $"{RuleName(code)} không chạy trong lượt này.",
        TraceOutcome.Failed => $"{RuleName(code)} không đạt.",
        _ => $"{RuleName(code)} gặp lỗi khi chạy."
    };

    /// <summary>Translates the core's English trace reasons (decision-table
    /// rows/conditions, skipped rules, validation failures) into Vietnamese.
    /// Reasons already in Vietnamese pass through untouched.</summary>
    private static string TranslateReason(
        string? reason, string code, TraceOutcome outcome, TraceNode? node = null)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return node?.Kind switch
            {
                TraceNodeKind.DecisionTableRow => outcome == TraceOutcome.Applied
                    ? "Dòng này khớp mọi điều kiện và được chọn."
                    : "Dòng này không được chọn cho đơn này.",
                TraceNodeKind.Condition => outcome == TraceOutcome.Applied
                    ? "Điều kiện này khớp giá trị của đơn."
                    : "Điều kiện này không khớp giá trị của đơn.",
                TraceNodeKind.DecisionTable => outcome == TraceOutcome.Applied
                    ? "Bảng có dòng khớp đơn này."
                    : "Bảng không có dòng nào khớp đơn này.",
                _ => DefaultReason(code, outcome)
            };
        string r = reason.Trim();

        // Decision-table root / rows / conditions (core wording).
        if (r.StartsWith("Matched row(s): ", StringComparison.Ordinal))
            return $"Bảng đã chọn dòng {r["Matched row(s): ".Length..].TrimEnd('.')} cho đơn này.";
        if (r == "No row matched.")
            return "Không có dòng nào trong bảng khớp đơn này nên bảng không cho kết quả nào.";
        if (r == "Row is disabled.")
            return "Dòng này đang tắt nên không được xét.";
        if (r == "Row did not match.")
            return "Dòng này không khớp điều kiện của đơn.";
        if (r.StartsWith("Hit policy ", StringComparison.Ordinal) &&
            r.Contains(" selected row(s): "))
        {
            string policy = Between(r, "Hit policy ", " selected row(s): ");
            string rows = r[(r.IndexOf(" selected row(s): ", StringComparison.Ordinal) + 18)..].TrimEnd('.');
            return $"Bảng đã chọn dòng {rows} theo cách chọn dòng \"{HitPolicyLabel(policy)}\".";
        }
        if (r.StartsWith("All conditions matched; selected by hit policy ", StringComparison.Ordinal))
        {
            string policy = r["All conditions matched; selected by hit policy ".Length..].TrimEnd('.');
            return $"Mọi điều kiện của dòng đều khớp; dòng được chọn theo cách \"{HitPolicyLabel(policy)}\".";
        }
        if (r.StartsWith("Row matched but hit policy ", StringComparison.Ordinal))
        {
            string policy = Between(r, "Row matched but hit policy ", " selected another row");
            return $"Dòng này cũng khớp, nhưng cách chọn dòng \"{HitPolicyLabel(policy)}\" đã chọn dòng khác nên dòng này không áp dụng.";
        }
        if (r.StartsWith("Condition on '", StringComparison.Ordinal))
        {
            string column = Between(r, "Condition on '", "'");
            string expression = Between(r, "expression '", "'");
            string actual = Between(r, "against value '", "'");
            return $"Điều kiện \"{FactLabel(column)}\" không khớp: bảng yêu cầu {ExpressionText(column, expression)}, " +
                   $"giá trị của đơn là {ActualText(column, actual)}.";
        }
        if (r.StartsWith("Expression '", StringComparison.Ordinal))
        {
            string expression = Between(r, "Expression '", "'");
            bool matched = r.Contains(" matched value ");
            string actual = Between(r, matched ? " matched value '" : " did not match value '", "'");
            return matched
                ? $"Điều kiện {ExpressionText(code, expression)} khớp với giá trị {ActualText(code, actual)} của đơn."
                : $"Điều kiện {ExpressionText(code, expression)} không khớp với giá trị {ActualText(code, actual)} của đơn.";
        }
        if (r.StartsWith("Filtered out:", StringComparison.Ordinal))
            return "Không chạy: quy tắc này không thuộc nhóm được chọn trong lượt này.";
        if (r.StartsWith("Out of stock:", StringComparison.Ordinal))
            return $"Hết hàng: {r["Out of stock:".Length..].Trim()} — đơn sẽ bị từ chối.";
        if (r.StartsWith("Cart is empty", StringComparison.Ordinal))
            return "Giỏ hàng không hợp lệ (rỗng hoặc số lượng/giá sai) — đơn sẽ bị từ chối.";
        return r;
    }

    private static string Between(string text, string start, string end)
    {
        int from = text.IndexOf(start, StringComparison.Ordinal);
        if (from < 0) return string.Empty;
        from += start.Length;
        int to = text.IndexOf(end, from, StringComparison.Ordinal);
        return to < 0 ? text[from..] : text[from..to];
    }

    private static string HitPolicyLabel(string policy) => policy switch
    {
        "First" => "Dòng khớp đầu tiên thắng",
        "Unique" => "Chỉ một dòng được khớp",
        "Any" => "Các dòng khớp phải cho cùng kết quả",
        "RuleOrder" => "Mọi dòng khớp, theo thứ tự dòng",
        "OutputOrder" => "Mọi dòng khớp, sắp theo kết quả",
        "Collect" => "Gom mọi dòng khớp",
        "CollectSum" => "Cộng dồn mọi dòng khớp",
        "CollectMin" => "Lấy giá trị nhỏ nhất trong các dòng khớp",
        "CollectMax" => "Lấy giá trị lớn nhất trong các dòng khớp",
        "CollectCount" => "Đếm số dòng khớp",
        _ => policy
    };

    /// <summary>FEEL-ish cell expression -> readable Vietnamese, e.g.
    /// ">= 500000" on subtotal -> "tạm tính lớn hơn hoặc bằng 500.000đ".</summary>
    private static string ExpressionText(string column, string expression)
    {
        string expr = expression.Trim().Trim('"');
        if (expr is "-" or "" or "null") return "không yêu cầu gì (luôn khớp)";
        foreach ((string op, string label) in new[]
                 { (">=", "lớn hơn hoặc bằng"), ("<=", "nhỏ hơn hoặc bằng"),
                   (">", "lớn hơn"), ("<", "nhỏ hơn"), ("=", "bằng"), ("!=", "khác") })
        {
            if (expr.StartsWith(op, StringComparison.Ordinal))
                return $"{FactLabel(column)} {label} {ActualText(column, expr[op.Length..].Trim().Trim('"'))}";
        }
        return $"{FactLabel(column)} là {ActualText(column, expr)}";
    }

    private static string ActualText(string column, string actual)
    {
        string value = actual.Trim().Trim('"');
        if (value is "<null>" or "") return "(trống)";
        if (column.Equals("tier", StringComparison.OrdinalIgnoreCase))
            return PricingLabels.Tier(value);
        if (column.Equals("region", StringComparison.OrdinalIgnoreCase))
            return value switch
            {
                "VN-HCM" => "TP.HCM",
                "VN-HN" => "Hà Nội",
                "VN-OTHER" => "Tỉnh khác",
                "INTL" => "Quốc tế",
                _ => value
            };
        if (column.Equals("country", StringComparison.OrdinalIgnoreCase))
            return value switch
            {
                "VN" => "Việt Nam",
                "US" => "Hoa Kỳ",
                "DE" => "Đức",
                _ => value
            };
        if (decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal number)
            && MoneyKeys.Contains(column))
            return MoneyText.Format(number, "VND");
        return value;
    }

    // ── Fact labels + value formatting ──────────────────────────────────────

    private static readonly HashSet<string> MoneyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "subtotal", "discountAmount", "rateDiscountAmount", "couponDiscountAmount",
        "autoPromotionAmount", "merchandiseTotal", "shippingFee", "shippingFeeFinal",
        "taxAmount", "grandTotal", "amountDelta"
    };

    private static readonly HashSet<string> RateKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tierDiscountRate", "extraDiscountRate", "totalDiscountRate", "taxRate",
        "LOYALTY_DISCOUNT:result", "SEASONAL_DISCOUNT:result", "FIRST_ORDER_DISCOUNT:result"
    };

    private static string FactLabel(string key) => key switch
    {
        "subtotal" => "Tạm tính",
        "itemCount" => "Số sản phẩm",
        "distinctSkus" => "Số mã hàng khác nhau",
        "dominantCategory" => "Danh mục chính",
        "cartValid" => "Giỏ hàng hợp lệ",
        "stockOk" => "Đủ tồn kho",
        "outOfStockSkus" => "Mã hàng hết hàng",
        "tier" => "Hạng khách",
        "tierDiscountRate" => "Mức giảm theo hạng",
        "extraDiscountRate" => "Mức giảm thêm theo bảng quyết định",
        "LOYALTY_DISCOUNT:result" => "Mức giảm thân thiết",
        "SEASONAL_DISCOUNT:result" => "Mức giảm mùa vụ/campaign",
        "FIRST_ORDER_DISCOUNT:result" => "Mức giảm đơn đầu tiên",
        "shippingFee" => "Phí vận chuyển (theo bảng phí)",
        "shippingFeeFinal" => "Phí vận chuyển",
        "taxRate" => "Thuế suất",
        "couponCode" => "Mã coupon khách nhập",
        "couponStatus" => "Trạng thái coupon",
        "couponNote" => "Ghi chú coupon",
        "couponVersion" => "Phiên bản coupon",
        "couponDiscountAmount" => "Tiền giảm từ coupon",
        "freeShippingCoupon" => "Coupon miễn phí vận chuyển",
        "autoPromotionAmount" => "Tiền giảm khuyến mãi tự động",
        "autoPromotionLines" => "Từng khuyến mãi tự động",
        "riskScore" => "Điểm rủi ro",
        "riskFlags" => "Cờ rủi ro",
        "recentExecutionsLastHour" => "Số lượt tính giá trong 1 giờ qua",
        "requiresReview" => "Cần duyệt tay",
        "totalDiscountRate" => "Tổng mức giảm theo %",
        "rateDiscountAmount" => "Tiền giảm theo %",
        "discountAmount" => "Tổng tiền giảm (chưa gồm coupon)",
        "merchandiseTotal" => "Tiền hàng sau giảm",
        "taxAmount" => "Tiền thuế",
        "grandTotal" => "Tổng cộng",
        "decision" => "Quyết định",
        "region" => "Khu vực giao",
        "country" => "Quốc gia giao hàng",
        "amountDelta" => "Ảnh hưởng lên tổng tiền",
        _ => key
    };

    private static TraceChangeView MapChange(
        TraceValueChange change, string currency, string? nodeCode = null) => new(
        change.Key,
        // Same fact, two gates: label whose conclusion it is (P6-A).
        change.Key == "requiresReview" &&
        nodeCode?.Equals("RISK_ASSESSMENT", StringComparison.OrdinalIgnoreCase) == true
            ? "Cần duyệt tay do điểm rủi ro"
            : change.Key == "requiresReview" &&
              nodeCode?.Equals("FINAL_PRICING", StringComparison.OrdinalIgnoreCase) == true
                ? "Cần duyệt tay (kết luận cuối, gồm ngưỡng giá trị đơn)"
                : FactLabel(change.Key),
        change.BeforeExists ? ValueText(change.Key, change.Before, currency) : "chưa có",
        change.AfterExists ? ValueText(change.Key, change.After, currency) : "đã xoá",
        change.Before, change.After);

    private static string ValueText(string key, object? value, string currency)
    {
        switch (value)
        {
            case null: return "(trống)";
            case bool flag: return flag ? "Có" : "Không";
            case string text:
                return key switch
                {
                    "decision" => text switch
                    {
                        "approve" => "Duyệt tự động",
                        "review" => "Cần duyệt tay",
                        "reject" => "Từ chối",
                        _ => text
                    },
                    "tier" => PricingLabels.Tier(text),
                    "dominantCategory" => PricingLabels.Category(text),
                    "couponStatus" => text switch
                    {
                        "none" => "Không nhập mã",
                        "applied" => "Đã áp dụng",
                        "rejected" => "Mã không dùng được",
                        "disabled" => "Đang tắt",
                        "mismatch" => "Sai mã quy trình chấp nhận",
                        _ => text
                    },
                    _ => text
                };
            case IEnumerable<string> strings:
            {
                var list = strings.ToList();
                if (list.Count == 0) return "(không có)";
                return key == "riskFlags"
                    ? string.Join(", ", list.Select(PricingLabels.RiskFlag))
                    : string.Join(", ", list);
            }
            case IEnumerable<ExtraDiscountLine> lines:
            {
                var list = lines.ToList();
                return list.Count == 0
                    ? "(không có)"
                    : string.Join("; ", list.Select(l => l.Applied
                        ? $"{l.Label}: −{MoneyText.Format(l.Amount, currency)}"
                        : $"{l.Label}: không áp dụng"));
            }
            case decimal or double or float or int or long:
            {
                decimal number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                if (MoneyKeys.Contains(key)) return MoneyText.Format(number, currency);
                if (RateKeys.Contains(key)) return MoneyText.Percent(number);
                return number.ToString("#,##0.##", CultureInfo.GetCultureInfo("vi-VN"));
            }
            default:
                return value.ToString() ?? "(trống)";
        }
    }
}
