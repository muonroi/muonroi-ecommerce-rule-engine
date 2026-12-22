using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.DecisionTable.Analysis;
using Muonroi.RuleEngine.DecisionTable.Models;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Pre-publish static rule analysis for Studio (branch A): runs the core
/// <see cref="IRuleStaticAnalyzer"/> over the decision tables a workflow
/// references, over stacked custom-discount steps, and over the shop's
/// auto promotions when the wizard publishes a new one. Findings are
/// translated to plain Vietnamese a shop owner can act on (no raw codes
/// or JSON in the message; the code rides along for the UI/tests).
///
/// Publish policy, stated once here: warnings and infos NEVER block —
/// the owner may publish anyway after seeing them. Only a severe
/// conflict (core severity Error: same conditions with different
/// results, or an overlap the table's hit policy forbids) blocks
/// publishing, because the result would otherwise depend on row order
/// or fail at run time. Drafts are never blocked.
/// </summary>
public sealed class RuleStaticAnalysisService(AppDbContext db, IRuleStaticAnalyzer analyzer)
{
    public sealed record Finding(
        string Code,
        string Severity,
        string SeverityLabelVi,
        bool Blocking,
        string TitleVi,
        string MessageVi,
        string SuggestionVi,
        string LocationVi,
        string? NodeId,
        string? NodeLabel,
        IReadOnlyList<int> RowPositions,
        string? ColumnName,
        string? Detail);

    public sealed record Report(
        bool HasBlockingConflicts,
        bool CanPublish,
        string SummaryVi,
        IReadOnlyList<Finding> Findings);

    /// <summary>Analyze one decision table (inline or loaded by id).</summary>
    public Report AnalyzeDecisionTable(
        DecisionTable table,
        IReadOnlyDictionary<string, NumericDomain>? numericDomains = null,
        string? nodeId = null,
        string? nodeLabel = null)
    {
        RuleStaticAnalysisReport core = analyzer.Analyze(table,
            numericDomains is null
                ? null
                : new RuleStaticAnalysisOptions { NumericDomains = numericDomains });
        string tableLabel = string.IsNullOrWhiteSpace(table.Name) ? table.Id : table.Name;
        return ToReport(core.Findings.Select(f => Translate(f,
            pos => $"Dòng {pos} của bảng “{tableLabel}”", nodeId, nodeLabel)).ToList());
    }

    /// <summary>
    /// Analyze a workflow graph before publish: every decision-table
    /// step's table (with the step's hit-policy override) plus stacked
    /// custom-discount steps as a COLLECT ruleset.
    /// </summary>
    public async Task<Report> AnalyzeGraphAsync(
        string tenantId, WorkflowGraph graph, CancellationToken ct)
    {
        var findings = new List<Finding>();
        foreach (WorkflowNode node in graph.Nodes.Where(n => n.Type == "decisionTable"))
        {
            string? tableId = DynamicWorkflowEngine.GetString(node, "tableId");
            if (string.IsNullOrWhiteSpace(tableId)) continue;
            DecisionTable? table = await LoadTableAsync(tenantId, tableId, ct);
            if (table is null)
            {
                findings.Add(new Finding(
                    "TABLE_NOT_FOUND", "warning", "Cảnh báo", false,
                    "Không tìm thấy bảng quyết định",
                    $"Bước “{node.Label}” đang tra bảng “{tableId}” nhưng shop chưa có " +
                    "bảng này, nên bước đó sẽ không cho kết quả khi chạy thật.",
                    "Chọn lại một bảng quyết định đang có trong bước này, hoặc tạo bảng đó trước.",
                    $"Bước “{node.Label}”", node.Id, node.Label, [], null, tableId));
                continue;
            }

            string? hitPolicy = DynamicWorkflowEngine.GetString(node, "hitPolicy");
            if (!string.IsNullOrWhiteSpace(hitPolicy) &&
                Enum.TryParse(hitPolicy, ignoreCase: true, out HitPolicy parsed))
                table.HitPolicy = parsed;
            findings.AddRange(AnalyzeDecisionTable(table, nodeId: node.Id, nodeLabel: node.Label).Findings);
        }

        List<WorkflowNode> discounts = [.. graph.Nodes
            .Where(n => n.Type == "customDiscount")
            .OrderBy(n => n.Order)];
        if (discounts.Count > 1)
        {
            List<StaticRule> rules = discounts.Select((node, i) => new StaticRule(
                node.Id, i + 1,
                [
                    new StaticRuleCondition("subtotal",
                        $">= {(DynamicWorkflowEngine.GetDecimal(node, "minSubtotal") ?? 0)
                            .ToString(CultureInfo.InvariantCulture)}"),
                    new StaticRuleCondition("tier",
                        string.IsNullOrWhiteSpace(DynamicWorkflowEngine.GetString(node, "requiredTier"))
                            ? "-"
                            : $"'{DynamicWorkflowEngine.GetString(node, "requiredTier")}'")
                ],
                new Dictionary<string, string>
                {
                    ["discount"] =
                        $"{DynamicWorkflowEngine.GetString(node, "mode") ?? "percent"}:" +
                        $"{(DynamicWorkflowEngine.GetDecimal(node, "value") ?? 0)
                            .ToString(CultureInfo.InvariantCulture)}"
                })).ToList();
            RuleStaticAnalysisReport core = analyzer.AnalyzeRuleset(rules, HitPolicy.Collect);
            findings.AddRange(core.Findings.Select(f => Translate(f,
                pos => $"Bước “{discounts[pos - 1].Label}”",
                f.RowPositions.Count > 0 ? discounts[f.RowPositions[0] - 1].Id : null,
                f.RowPositions.Count > 0 ? discounts[f.RowPositions[0] - 1].Label : null)));
        }

        return ToReport(findings);
    }

    /// <summary>
    /// Analyze a wizard promotion against the shop's active no-code auto
    /// promotions (they stack, COLLECT). Only findings involving the new
    /// promotion are returned — the owner is publishing this one, not
    /// re-auditing the whole shop. A coupon promotion applies only when
    /// entered, so it cannot stack with auto promotions; it is checked
    /// on its own (duplicate/conflict need a second rule, so a clean
    /// coupon yields no findings).
    /// </summary>
    public async Task<Report> AnalyzePromotionAsync(
        string tenantId, PromotionWizardService.Normalized promo, CancellationToken ct)
    {
        if (promo.CouponCode is not null)
            return ToReport([]);

        string candidateCode = AutoPromotionService.CodeForName(promo.Name);
        IReadOnlyList<PromotionRule> existing = await AutoPromotionService.LatestAsync(db, tenantId, ct);
        List<PromotionRule> active = [.. existing
            .Where(p => p.IsActive && p.Code != candidateCode)];

        List<StaticRule> rules = active.Select((p, i) => new StaticRule(
            p.Code, i + 1,
            [
                new StaticRuleCondition("subtotal",
                    $">= {p.MinSubtotal.ToString(CultureInfo.InvariantCulture)}"),
                new StaticRuleCondition("tier",
                    string.IsNullOrWhiteSpace(p.RequiredTier) ? "-" : $"'{p.RequiredTier}'")
            ],
            new Dictionary<string, string>
            {
                ["discount"] = $"{p.DiscountType}:{p.Value.ToString(CultureInfo.InvariantCulture)}"
            })).ToList();
        int candidatePosition = rules.Count + 1;
        rules.Add(new StaticRule(
            candidateCode, candidatePosition,
            [
                new StaticRuleCondition("subtotal",
                    $">= {promo.MinSubtotal.ToString(CultureInfo.InvariantCulture)}"),
                new StaticRuleCondition("tier",
                    string.IsNullOrWhiteSpace(promo.RequiredTier) ? "-" : $"'{promo.RequiredTier}'")
            ],
            new Dictionary<string, string>
            {
                ["discount"] =
                    $"{(promo.Mode == "fixed" ? "Fixed" : "Percent")}:" +
                    $"{(promo.Mode == "fixed" ? promo.Value : promo.Value / 100m)
                        .ToString(CultureInfo.InvariantCulture)}"
            }));

        List<string> names = [.. active.Select(p => p.Name ?? p.Description), promo.Name];
        RuleStaticAnalysisReport core = analyzer.AnalyzeRuleset(rules, HitPolicy.Collect);
        return ToReport(core.Findings
            .Where(f => f.RowPositions.Contains(candidatePosition))
            .Select(f => Translate(f, pos => $"Khuyến mãi “{names[pos - 1]}”", null, null))
            .ToList());
    }

    private async Task<DecisionTable?> LoadTableAsync(
        string tenantId, string tableId, CancellationToken ct)
    {
        DecisionTableRecord? record =
            await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == tenantId && t.TableId == tableId, ct)
            ?? await db.DecisionTables.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TenantId == "default" && t.TableId == tableId, ct);
        return record is null
            ? null
            : JsonSerializer.Deserialize<DecisionTable>(record.TableJson, SeedData.JsonOptions);
    }

    private static Report ToReport(List<Finding> findings)
    {
        int blocking = findings.Count(f => f.Blocking);
        int warnings = findings.Count(f => f.Severity == "warning");
        string summary = blocking > 0
            ? $"Kiểm tra trước khi xuất bản: có {blocking} xung đột nghiêm trọng — " +
              "cần sửa xong mới xuất bản được, vì kết quả sẽ không xác định " +
              "(phụ thuộc thứ tự dòng) hoặc lỗi khi chạy thật."
            : warnings > 0
                ? $"Kiểm tra trước khi xuất bản: có {warnings} cảnh báo. " +
                  "Bạn vẫn xuất bản được nếu đây là chủ đích — hãy đọc từng cảnh báo bên dưới."
                : findings.Count > 0
                    ? "Kiểm tra trước khi xuất bản: không có xung đột hay cảnh báo; " +
                      "chỉ có ghi chú về các khoản giảm cộng dồn."
                    : "Kiểm tra trước khi xuất bản: không thấy xung đột, chồng chéo, " +
                      "quy tắc không bao giờ chạy hay khoảng trống ngưỡng nào.";
        return new Report(blocking > 0, blocking == 0, summary, findings);
    }

    private static Finding Translate(
        RuleStaticAnalysisFinding f,
        Func<int, string> rowLabel,
        string? nodeId,
        string? nodeLabel)
    {
        string Rows() => string.Join(" và ", f.RowPositions.Select(rowLabel));
        string columnVi = ColumnLabelVi(f.ColumnName);
        (string title, string message, string suggestion) = f.Code switch
        {
            RuleStaticAnalysisCodes.ConflictingOutputs => (
                "Cùng điều kiện nhưng cho kết quả khác nhau",
                $"{Rows()} cùng áp dụng cho một trường hợp nhưng cho kết quả khác nhau, " +
                "nên kết quả phụ thuộc vào thứ tự dòng chứ không phải dữ liệu.",
                "Giữ lại một dòng, hoặc đổi điều kiện để mỗi trường hợp chỉ khớp đúng dòng bạn muốn."),
            RuleStaticAnalysisCodes.OverlapViolatesHitPolicy => (
                "Hai dòng cùng khớp một trường hợp",
                $"{Rows()} có thể cùng khớp một đơn/khách, nhưng bảng này yêu cầu " +
                "chỉ một dòng khớp (hoặc các dòng khớp phải cho cùng kết quả).",
                "Thu hẹp điều kiện của một dòng để hai dòng không còn chồng nhau, " +
                "hoặc đổi cách chọn dòng khớp của bảng nếu bạn muốn cộng dồn."),
            RuleStaticAnalysisCodes.OverlappingRules => (
                "Hai quy tắc chồng nhau",
                $"{Rows()} chồng nhau: với trường hợp khớp cả hai, quy tắc đứng trước " +
                "thắng và kết quả của quy tắc sau không được áp dụng ở phần chồng đó.",
                "Nếu đây là chủ đích thì cứ giữ; nếu không, hãy thu hẹp quy tắc trước " +
                "hoặc đưa quy tắc sau lên trên."),
            RuleStaticAnalysisCodes.OverlappingStacking => (
                "Các khoản giảm sẽ cộng dồn",
                $"{Rows()} có thể cùng áp dụng cho một đơn và sẽ cộng dồn với nhau.",
                "Không cần sửa nếu bạn chủ đích cộng dồn; hãy kiểm tra tổng mức giảm " +
                "vẫn nằm trong biên lợi nhuận của shop."),
            RuleStaticAnalysisCodes.UnreachableRule => (
                "Quy tắc không bao giờ chạy",
                $"{rowLabel(f.RowPositions[0])} sẽ không bao giờ được chọn, vì " +
                "quy tắc đứng trước đã khớp mọi trường hợp mà nó khớp.",
                "Đưa quy tắc này lên trên quy tắc đang che nó, thu hẹp quy tắc phía trên, " +
                "hoặc xoá quy tắc này."),
            RuleStaticAnalysisCodes.UnsatisfiableCondition => (
                "Điều kiện không bao giờ đúng",
                $"{Rows()} không bao giờ khớp được: điều kiện về {columnVi} " +
                "không thể thỏa mãn (ví dụ ngưỡng dưới cao hơn ngưỡng trên).",
                "Sửa lại ngưỡng của điều kiện này, hoặc xoá dòng/quy tắc đó."),
            RuleStaticAnalysisCodes.NumericGap => (
                "Khoảng trống ngưỡng",
                $"Không có dòng nào xử lý {columnVi} trong khoảng {FormatIntervalVi(f.Detail, f.ColumnName)}: " +
                "đơn/khách rơi vào khoảng này sẽ không nhận kết quả nào từ bảng.",
                "Thêm một dòng cho khoảng đó, hoặc nới ngưỡng của dòng kề bên để hai khoảng chạm nhau."),
            RuleStaticAnalysisCodes.DuplicateRow => (
                "Quy tắc bị trùng",
                $"{string.Join(", ", f.RowPositions.Select(rowLabel))} giống hệt nhau: " +
                "cùng điều kiện, cùng kết quả.",
                "Xoá bớt dòng/quy tắc trùng; giữ cả hai chỉ gây khó bảo trì " +
                "(và có thể tính giảm hai lần)."),
            _ => ("Cảnh báo quy tắc", f.Message, f.Suggestion)
        };

        string location = nodeLabel is not null
            ? $"Bước “{nodeLabel}”" + (f.RowPositions.Count > 0
                ? $", {string.Join(", ", f.RowPositions.Select(p => $"dòng {p}"))}"
                : "")
            : f.RowPositions.Count > 0
                ? string.Join(", ", f.RowPositions.Select(rowLabel))
                : columnVi;
        return new Finding(
            f.Code,
            f.Severity.ToString().ToLowerInvariant(),
            f.Severity switch
            {
                RuleStaticAnalysisSeverity.Error => "Xung đột nghiêm trọng",
                RuleStaticAnalysisSeverity.Warning => "Cảnh báo",
                _ => "Ghi chú"
            },
            f.IsBlocking, title, message, suggestion, location,
            nodeId, nodeLabel, f.RowPositions, f.ColumnName, f.Detail);
    }

    private static string ColumnLabelVi(string? column) => column switch
    {
        null => "bảng quyết định",
        "subtotal" or "total" or "amount" => "giá trị đơn",
        "tier" => "hạng khách",
        "region" => "khu vực",
        "country" => "quốc gia",
        "couponType" => "loại mã giảm giá",
        "couponCount" => "số mã giảm giá đã dùng",
        "ordersLastHour" => "số đơn trong 1 giờ qua",
        _ => $"cột “{column}”"
    };

    /// <summary>"[500000, 1000000)" → "từ 500.000đ đến dưới 1.000.000đ".</summary>
    private static string FormatIntervalVi(string? detail, string? column)
    {
        if (string.IsNullOrWhiteSpace(detail)) return "đó";
        string trimmed = detail.Trim();
        bool includeMin = trimmed.StartsWith('[');
        bool includeMax = trimmed.EndsWith(']');
        string[] parts = trimmed[1..^1].Split(',', 2);
        if (parts.Length != 2) return detail;
        string min = FormatBound(parts[0].Trim(), column);
        string max = FormatBound(parts[1].Trim(), column);
        if (min == max && includeMin && includeMax) return $"đúng {min}";
        string from = min == "∞" ? "mọi giá trị" : $"{(includeMin ? "từ" : "trên")} {min}";
        string to = max == "∞" ? "trở lên" : $"{(includeMax ? "đến" : "đến dưới")} {max}";
        return $"{from} {to}";
    }

    private static string FormatBound(string raw, string? column)
    {
        if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture,
                out decimal value))
            return raw;
        // Only money columns get the đ suffix; counts stay plain numbers.
        return column is "subtotal" or "total" or "amount"
            ? VndMoney.Format(value)
            : value.ToString("N0", CultureInfo.GetCultureInfo("vi-VN"));
    }
}
