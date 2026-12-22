using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Thin Studio-facing wrapper over the Muonroi decision-table executor.
///
/// The new core implements the full DMN hit-policy set itself — First,
/// Unique, Any, Priority, Collect, RuleOrder, OutputOrder and the Collect
/// aggregations CollectSum / CollectMin / CollectMax / CollectCount
/// (decimal-exact, one synthetic output row, every contributing row in
/// MatchedRowIds) — so this wrapper no longer aggregates anything in demo
/// code. The previous Collect*/OutputOrder workaround (re-execute as
/// Collect, sum by hand) is deleted; the pinned-bug test that guarded it
/// now asserts the core behaviour directly.
///
/// What remains here is only what the core should not own: friendly
/// Vietnamese labels and translating Unique/Any hit-policy violations
/// (core MGuard throws) into a typed exception with a Vietnamese message
/// for the Studio UI. Resource limits are the core defaults, configured
/// once in Program.cs via DecisionTableEngineOptions.ExecutionLimits.
/// </summary>
public sealed class HitPolicyExecutor(IDecisionTableExecutor executor)
{
    public sealed class HitPolicyViolationException(string message) : Exception(message);

    /// <param name="AggregatedByDemo">
    /// Kept for API compatibility; always false now that the core
    /// aggregates CollectSum/Min/Max/Count itself. See
    /// <paramref name="AggregatedByCore"/>.
    /// </param>
    public sealed record Result(
        bool Matched,
        HitPolicy Policy,
        IReadOnlyList<string> MatchedRowIds,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
        IReadOnlyDictionary<string, object?> Outputs,
        bool AggregatedByDemo,
        bool AggregatedByCore = false);

    public static bool IsCollectAggregation(HitPolicy policy) => policy is
        HitPolicy.CollectSum or HitPolicy.CollectMin
        or HitPolicy.CollectMax or HitPolicy.CollectCount;

    public async Task<Result> ExecuteAsync(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputs,
        HitPolicy? policyOverride = null,
        CancellationToken ct = default)
    {
        HitPolicy policy = policyOverride ?? table.HitPolicy;
        DecisionTableModel effective = policy == table.HitPolicy
            ? table
            : CloneWithPolicy(table, policy);
        DecisionTableExecutionResult exec;
        try
        {
            exec = await executor.ExecuteAsync(effective, inputs, ct);
        }
        catch (Exception ex) when (policy is HitPolicy.Unique or HitPolicy.Any &&
                                   ex.Message.Contains("hit policy",
                                       StringComparison.OrdinalIgnoreCase))
        {
            throw new HitPolicyViolationException(policy == HitPolicy.Unique
                ? $"Bảng quyết định '{table.Name}' yêu cầu đúng một dòng khớp " +
                  $"(chính sách Duy nhất một dòng) nhưng dữ liệu khớp nhiều dòng. " +
                  $"Chi tiết từ engine: {ex.Message}"
                : $"Bảng quyết định '{table.Name}' yêu cầu mọi dòng khớp cho cùng " +
                  $"một kết quả (chính sách Mọi dòng cùng kết quả) nhưng các dòng " +
                  $"khớp cho kết quả khác nhau. Chi tiết từ engine: {ex.Message}");
        }
        var rows = exec.Outputs.Select(o => o.Outputs).ToList();
        return new Result(exec.Matched, policy, exec.MatchedRowIds, rows,
            rows.FirstOrDefault() ?? new Dictionary<string, object?>(),
            AggregatedByDemo: false,
            AggregatedByCore: IsCollectAggregation(policy) && exec.Matched);
    }

    internal static DecisionTableModel CloneWithPolicy(DecisionTableModel table, HitPolicy policy) => new()
    {
        Id = table.Id,
        Name = table.Name,
        Description = table.Description,
        HitPolicy = policy,
        InputColumns = table.InputColumns,
        OutputColumns = table.OutputColumns,
        Rows = table.Rows,
        Version = table.Version,
        TenantId = table.TenantId,
        CreatedAt = table.CreatedAt,
        ModifiedAt = table.ModifiedAt
    };

    /// <summary>Friendly Vietnamese label for a hit policy (Studio UI).</summary>
    public static string LabelVi(HitPolicy policy) => policy switch
    {
        HitPolicy.First => "Dòng khớp đầu tiên",
        HitPolicy.Unique => "Duy nhất một dòng",
        HitPolicy.Any => "Mọi dòng khớp cùng một kết quả",
        HitPolicy.Collect => "Gom mọi dòng khớp",
        HitPolicy.RuleOrder => "Gom mọi dòng khớp theo thứ tự dòng",
        HitPolicy.Priority => "Ưu tiên cao nhất",
        HitPolicy.OutputOrder => "Gom theo thứ tự kết quả",
        HitPolicy.CollectSum => "Cộng dồn các dòng khớp",
        HitPolicy.CollectMin => "Nhỏ nhất trong các dòng khớp",
        HitPolicy.CollectMax => "Lớn nhất trong các dòng khớp",
        HitPolicy.CollectCount => "Đếm số dòng khớp",
        _ => policy.ToString()
    };
}
