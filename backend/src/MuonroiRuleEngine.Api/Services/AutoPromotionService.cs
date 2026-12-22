using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;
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
        // Label carries the promotion's own rate/amount (P6-A): an invoice
        // line "Khuyến mãi tự động … (10%) −110.000đ" must never borrow the
        // rate of a different stacked discount.
        public ExtraDiscountLine ToLine() => new(
            $"auto-promo-{Rule.Id}",
            $"Khuyến mãi tự động “{Name}” (không cần mã, " +
            (Rule.DiscountType == "Fixed"
                ? $"giảm cố định {VndMoney.Format(Rule.Value)})"
                : $"giảm {VndMoney.Percent(Rule.Value)})"),
            Amount, Applied, Note);
    }

    public sealed record Result(
        IReadOnlyList<Evaluation> Evaluations, decimal TotalAmount)
    {
        public IReadOnlyList<Evaluation> Applied =>
            Evaluations.Where(e => e.Applied).ToList();
        public IReadOnlyList<ExtraDiscountLine> Lines =>
            Evaluations.Select(e => e.ToLine()).ToList();
        /// <summary>Row ids the core CollectSum table matched (one per
        /// applied promotion); empty when the total came from the plain
        /// in-memory evaluation (unit tests / no executor supplied).</summary>
        public IReadOnlyList<string> CollectMatchedRowIds { get; init; } = [];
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

    /// <summary>
    /// Same evaluation as <see cref="Evaluate"/>, but the stacked total is
    /// produced by the core decision-table engine: every applied promotion
    /// becomes one row of a CollectSum table (input cells = its minimum
    /// subtotal + required tier, output cell = its discount amount for this
    /// order) and the core aggregates the matched rows. The demo no longer
    /// hand-sums stacked discounts; per-promotion Vietnamese notes/amounts
    /// still come from <see cref="EvaluateOne"/> so the breakdown explains
    /// each khoản giảm, and the CollectSum total is cross-checked against
    /// them — a mismatch is an engine bug and throws instead of silently
    /// charging a different total than the breakdown shows.
    /// </summary>
    public static async Task<Result> EvaluateCollectAsync(
        IDecisionTableExecutor executor,
        IReadOnlyList<PromotionRule> promotions, decimal subtotal,
        string? tier, string? excludeName = null, CancellationToken ct = default)
    {
        Result evaluated = Evaluate(promotions, subtotal, tier, excludeName);
        if (evaluated.Applied.Count == 0)
            return evaluated;

        DecisionTableModel table = BuildCollectTable(evaluated.Applied);
        var facts = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["subtotal"] = subtotal,
            ["tier"] = (tier ?? "").Trim().ToLowerInvariant()
        };
        DecisionTableExecutionResult exec =
            await executor.ExecuteAsync(table, facts, ct);
        decimal total = exec.Matched && exec.Outputs.Count > 0 &&
                        exec.Outputs[0].Outputs.TryGetValue("discountAmount", out object? raw) &&
                        raw is not null
            ? Convert.ToDecimal(raw, CultureInfo.InvariantCulture)
            : 0m;
        if (total != evaluated.TotalAmount ||
            exec.MatchedRowIds.Count != evaluated.Applied.Count)
            throw new InvalidOperationException(
                "Bảng quyết định cộng dồn khuyến mãi (CollectSum) cho tổng " +
                $"{VndMoney.Format(total)} với {exec.MatchedRowIds.Count} dòng khớp, " +
                $"khác tổng từng khoản {VndMoney.Format(evaluated.TotalAmount)} " +
                $"({evaluated.Applied.Count} khuyến mãi). Không áp đơn để tránh " +
                "tính tiền khác bảng chi tiết.");
        return evaluated with
        {
            TotalAmount = total,
            CollectMatchedRowIds = exec.MatchedRowIds
        };
    }

    /// <summary>The CollectSum table behind <see cref="EvaluateCollectAsync"/>:
    /// one row per applied promotion, so the core — not demo code — cộng
    /// dồn nhiều khoản giảm. Row id = promotion rule id.</summary>
    public static DecisionTableModel BuildCollectTable(IReadOnlyList<Evaluation> applied)
    {
        var subtotalCol = new DecisionTableColumn
            { Id = "in-subtotal", Name = "subtotal", DataType = "number" };
        var tierCol = new DecisionTableColumn
            { Id = "in-tier", Name = "tier", DataType = "string" };
        var amountCol = new DecisionTableColumn
            { Id = "out-discount", Name = "discountAmount", DataType = "number" };
        return new DecisionTableModel
        {
            Id = "auto-promotion-collect",
            Name = "Khuyến mãi tự động cộng dồn (CollectSum)",
            Description = "Mỗi khuyến mãi không mã đang bật là một dòng; " +
                          "engine cộng dồn mọi dòng khớp.",
            HitPolicy = HitPolicy.CollectSum,
            InputColumns = [subtotalCol, tierCol],
            OutputColumns = [amountCol],
            Rows = [.. applied.Select((e, i) => new DecisionTableRow
            {
                Id = $"auto-promo-{e.Rule.Id}",
                Order = i + 1,
                InputCells =
                [
                    new DecisionTableCell
                    {
                        ColumnId = subtotalCol.Id,
                        Expression = e.Rule.MinSubtotal > 0
                            ? ">= " + e.Rule.MinSubtotal.ToString(
                                CultureInfo.InvariantCulture)
                            : "-"
                    },
                    new DecisionTableCell
                    {
                        ColumnId = tierCol.Id,
                        Expression = e.Rule.RequiredTier is { Length: > 0 } required
                            ? "\"" + required.Trim().ToLowerInvariant() + "\""
                            : "-"
                    }
                ],
                OutputCells =
                [
                    new DecisionTableCell
                    {
                        ColumnId = amountCol.Id,
                        Expression = e.Amount.ToString(CultureInfo.InvariantCulture)
                    }
                ]
            })]
        };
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
    /// (Dữ liệu → Đơn hàng, or an imported Excel/CSV row) and price it
    /// exactly like the wizard preview / pricing quote (P6-A, blind
    /// round 8): the entered "total" is the pre-discount subtotal
    /// (originalTotal); the record stores every money component —
    /// promotionDiscount, merchandiseTotal, shippingFee, taxRate,
    /// taxAmount — and "total" becomes the payable grand total including
    /// tax and shipping from the same shipping-pricing / tax-pricing
    /// decision tables the preview uses (600.000đ − 10% + thuế 8%
    /// 43.200đ = 583.200đ both places, never 540.000đ on the real order).
    /// Region/country come from the record when present; otherwise the
    /// wizard sample assumption (VN-HCM / VN) is stored on the record and
    /// named in the note, never hidden. Re-editing an already-priced
    /// order without changing its displayed total reuses originalTotal
    /// as the base, so saving twice never discounts/taxes twice.
    /// Returns the promotion discount taken (0 = none).
    /// </summary>
    public static async Task<decimal> ApplyToOrderRecordAsync(
        AppDbContext db, string tenantId, Dictionary<string, object?> record,
        IReadOnlyDictionary<string, object?>? previous, CancellationToken ct,
        IReadOnlyList<PromotionRule>? promotions = null,
        IDecisionTableExecutor? executor = null)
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
                 (entered == original - priorDiscount && priorDiscount > 0 ||
                  // Exported/re-imported priced order: total already is the
                  // payable (merchandise + shipping + tax) of originalTotal.
                  entered == Math.Max(0m, original - priorDiscount)
                      + (Number(record, "shippingFee") ?? 0m)
                      + (Number(record, "taxAmount") ?? 0m) &&
                  (priorDiscount > 0 || (Number(record, "taxAmount") ?? 0m) > 0 ||
                   (Number(record, "shippingFee") ?? 0m) > 0)))
            baseTotal = original;

        promotions ??= await LatestAsync(db, tenantId, ct);
        string? tier = promotions.Any(p => p.RequiredTier is { Length: > 0 })
            ? await CustomerTierAsync(db, tenantId, record, ct) : null;
        // Stacked total via the core CollectSum table (limits: core
        // defaults — the DI executor is configured in Program.cs; the
        // fallback executor here carries the same defaults explicitly).
        IDecisionTableExecutor tableExecutor = executor ??
            new DecisionTableExecutor(limits: RuleExecutionLimits.Default);
        Result result = await EvaluateCollectAsync(
            tableExecutor, promotions, baseTotal, tier, ct: ct);

        // Tax + shipping from the same decision tables as the pricing
        // quote / wizard preview, so preview and real order agree to the
        // đồng. Missing region/country defaults to the wizard sample
        // (VN-HCM / VN) and is named as an assumption in the note.
        string? region = Text(record, "region");
        string? country = Text(record, "country");
        bool assumedPlace = region is null || country is null;
        region ??= "VN-HCM";
        country ??= "VN";
        decimal merchandise = Math.Max(0m, baseTotal - result.TotalAmount);
        decimal shippingFee = VndMoney.Round(await TableValueAsync(
            db, tenantId, "shipping-pricing", tableExecutor,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                { ["region"] = region, ["subtotal"] = baseTotal },
            "shippingFee", ct));
        decimal taxRate = await TableValueAsync(
            db, tenantId, "tax-pricing", tableExecutor,
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                { ["country"] = country },
            "taxRate", ct);
        decimal taxAmount = VndMoney.Round(merchandise * taxRate);
        decimal payable = merchandise + shippingFee + taxAmount;

        record["region"] = region;
        record["country"] = country;
        record["originalTotal"] = baseTotal;
        record["promotionDiscount"] = result.TotalAmount;
        record["merchandiseTotal"] = merchandise;
        record["shippingFee"] = shippingFee;
        record["taxRate"] = taxRate;
        record["taxAmount"] = taxAmount;
        record["total"] = payable;
        string placeNote = assumedPlace
            ? $" Đơn chưa ghi khu vực/quốc gia giao hàng nên tính như {RegionLabel(region)}, " +
              $"{CountryLabel(country)} — cùng giả định đơn mẫu của wizard khuyến mãi; " +
              "sửa hai ô Khu vực giao/Quốc gia trên đơn nếu giao nơi khác."
            : "";
        record["promotionNote"] =
            (result.Evaluations.Count == 0
                ? "Shop chưa có khuyến mãi tự động (không cần mã) nào đang bật nên đơn không giảm khoản này."
                : string.Join(" ", result.Evaluations.Select(e => e.Note))) +
            $" Tiền đơn: tạm tính {VndMoney.Format(baseTotal)}" +
            (result.TotalAmount > 0
                ? $" − giảm khuyến mãi {VndMoney.Format(result.TotalAmount)}" : "") +
            $" = tiền hàng sau giảm {VndMoney.Format(merchandise)}" +
            $" + phí vận chuyển {VndMoney.Format(shippingFee)}" +
            (shippingFee == 0 ? " (miễn phí theo bảng phí khu vực)" : "") +
            $" + thuế {VndMoney.Percent(taxRate)} × tiền hàng sau giảm = {VndMoney.Format(taxAmount)}" +
            $" → tổng phải trả {VndMoney.Format(payable)}." + placeNote;
        return result.TotalAmount;
    }

    /// <summary>One output value from a seeded pricing decision table
    /// (tenant table wins, "default" tenant fallback — same resolution as
    /// DecisionTablePricingRule). No table / no match = 0.</summary>
    private static async Task<decimal> TableValueAsync(
        AppDbContext db, string tenantId, string tableId,
        IDecisionTableExecutor executor,
        IReadOnlyDictionary<string, object?> inputs, string outputKey,
        CancellationToken ct)
    {
        DecisionTableRecord? record =
            await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == tenantId && t.TableId == tableId, ct)
            ?? await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == "default" && t.TableId == tableId, ct);
        if (record is null) return 0m;
        DecisionTableModel table = System.Text.Json.JsonSerializer
            .Deserialize<DecisionTableModel>(record.TableJson, SeedData.JsonOptions)
            ?? throw new InvalidOperationException($"Decision table '{tableId}' is corrupted.");
        DecisionTableExecutionResult exec = await executor.ExecuteAsync(table, inputs, ct);
        if (!exec.Matched || exec.Outputs.Count == 0) return 0m;
        object? raw = exec.Outputs[0].Outputs.TryGetValue(outputKey, out object? v) ? v : null;
        return Convert.ToDecimal(raw ?? 0m, CultureInfo.InvariantCulture);
    }

    private static string RegionLabel(string region) => region switch
    {
        "VN-HCM" => "TP.HCM",
        "VN-HN" => "Hà Nội",
        "VN-OTHER" => "tỉnh khác",
        "INTL" => "quốc tế",
        _ => region
    };

    private static string CountryLabel(string country) => country switch
    {
        "VN" => "Việt Nam",
        "US" => "Hoa Kỳ",
        "DE" => "Đức",
        _ => country
    };

    private static string? Text(
        IReadOnlyDictionary<string, object?> record, string field) =>
        record.TryGetValue(field, out object? v) &&
        !string.IsNullOrWhiteSpace(v?.ToString()) ? v!.ToString()!.Trim() : null;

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
