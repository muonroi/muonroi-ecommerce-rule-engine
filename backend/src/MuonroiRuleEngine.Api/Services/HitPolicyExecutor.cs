using System.Globalization;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Hit-policy execution over the real Muonroi decision-table executor, with a
/// workaround for a verified upstream bug (docs/RULE-ENGINE-DEPTH-PLAN.md §2):
/// <c>DecisionTableExecutor.SelectByHitPolicy</c> implements only
/// First/Unique/Collect/Priority; OutputOrder and CollectSum/Min/Max/Count
/// silently fall through to the first matched row.
///
/// Workaround: for the unimplemented policies we re-execute a cloned table
/// with HitPolicy=Collect (matching + FEEL evaluation stay 100% package code)
/// and aggregate the numeric outputs here. Unique's MGuard throw is translated
/// into a typed <see cref="HitPolicyViolationException"/> with a friendly
/// Vietnamese message. Priority keeps package semantics (lowest Row.Order).
///
/// Tests pin the upstream behaviour; when the package fixes the executor the
/// pinning test fails and this wrapper can shrink to a pass-through.
/// </summary>
public sealed class HitPolicyExecutor(IDecisionTableExecutor executor)
{
    public sealed class HitPolicyViolationException(string message) : Exception(message);

    public sealed record Result(
        bool Matched,
        HitPolicy Policy,
        IReadOnlyList<string> MatchedRowIds,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
        IReadOnlyDictionary<string, object?> Outputs,
        bool AggregatedByDemo);

    public static bool NeedsWorkaround(HitPolicy policy) => policy is
        HitPolicy.OutputOrder or HitPolicy.CollectSum or HitPolicy.CollectMin
        or HitPolicy.CollectMax or HitPolicy.CollectCount;

    public async Task<Result> ExecuteAsync(
        DecisionTable table,
        IReadOnlyDictionary<string, object?> inputs,
        HitPolicy? policyOverride = null,
        CancellationToken ct = default)
    {
        HitPolicy policy = policyOverride ?? table.HitPolicy;
        if (!NeedsWorkaround(policy))
        {
            DecisionTable effective = policy == table.HitPolicy
                ? table
                : CloneWithPolicy(table, policy);
            DecisionTableExecutionResult exec;
            try
            {
                exec = await executor.ExecuteAsync(effective, inputs, ct);
            }
            catch (Exception ex) when (policy == HitPolicy.Unique &&
                                       ex.Message.Contains("Unique", StringComparison.OrdinalIgnoreCase))
            {
                throw new HitPolicyViolationException(
                    $"Bảng quyết định '{table.Name}' yêu cầu đúng một dòng khớp " +
                    $"(chính sách Duy nhất) nhưng dữ liệu khớp nhiều dòng. " +
                    $"Chi tiết từ engine: {ex.Message}");
            }
            var rows = exec.Outputs.Select(o => o.Outputs).ToList();
            return new Result(exec.Matched, policy, exec.MatchedRowIds, rows,
                rows.FirstOrDefault() ?? new Dictionary<string, object?>(),
                AggregatedByDemo: false);
        }

        // Collect* / OutputOrder: real matching via Collect, aggregate here.
        DecisionTableExecutionResult collected =
            await executor.ExecuteAsync(CloneWithPolicy(table, HitPolicy.Collect), inputs, ct);
        var collectedRows = collected.Outputs.Select(o => o.Outputs).ToList();
        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (DecisionTableColumn column in table.OutputColumns)
        {
            var values = collectedRows
                .Select(r => r.TryGetValue(column.Name, out object? v) ? v : null)
                .ToList();
            outputs[column.Name] = policy switch
            {
                HitPolicy.CollectCount => (object)values.Count(v => v is not null),
                HitPolicy.CollectSum => Aggregate(values, nums => nums.Sum()),
                HitPolicy.CollectMin => Aggregate(values, nums => nums.Count == 0 ? null : nums.Min()),
                HitPolicy.CollectMax => Aggregate(values, nums => nums.Count == 0 ? null : nums.Max()),
                // OutputOrder: keep every matched value in row order.
                _ => values
            };
        }
        return new Result(collected.Matched, policy, collected.MatchedRowIds,
            collectedRows, outputs, AggregatedByDemo: true);
    }

    private static object? Aggregate(
        List<object?> values, Func<List<decimal>, decimal?> combine)
    {
        var numbers = new List<decimal>();
        foreach (object? value in values)
        {
            switch (value)
            {
                case null: break;
                case decimal d: numbers.Add(d); break;
                case double d: numbers.Add((decimal)d); break;
                case float f: numbers.Add((decimal)f); break;
                case int i: numbers.Add(i); break;
                case long l: numbers.Add(l); break;
                case string s when decimal.TryParse(s, NumberStyles.Any,
                    CultureInfo.InvariantCulture, out decimal parsed):
                    numbers.Add(parsed);
                    break;
                default:
                    // Non-numeric output under an aggregating policy: keep the
                    // first value rather than inventing a number.
                    return values.FirstOrDefault(v => v is not null);
            }
        }
        return combine(numbers);
    }

    internal static DecisionTable CloneWithPolicy(DecisionTable table, HitPolicy policy) => new()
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
        HitPolicy.Collect => "Gom mọi dòng khớp",
        HitPolicy.Priority => "Ưu tiên cao nhất",
        HitPolicy.OutputOrder => "Gom theo thứ tự dòng",
        HitPolicy.CollectSum => "Cộng dồn các dòng khớp",
        HitPolicy.CollectMin => "Nhỏ nhất trong các dòng khớp",
        HitPolicy.CollectMax => "Lớn nhất trong các dòng khớp",
        HitPolicy.CollectCount => "Đếm số dòng khớp",
        _ => policy.ToString()
    };
}

/// <summary>
/// Decorating <see cref="IDecisionTableExecutor"/> registered in DI so every
/// package consumer — Runtime decision-table adapter, DecisionTable.Web
/// controllers, pricing rule — gets correct Collect*/OutputOrder aggregation,
/// not just Studio code paths that call <see cref="HitPolicyExecutor"/>
/// directly. Non-workaround policies pass through to the raw package executor
/// untouched (Unique keeps its upstream throw semantics).
/// </summary>
public sealed class HitPolicyDecisionTableExecutor : IDecisionTableExecutor
{
    private readonly DecisionTableExecutor _raw = new();
    private readonly HitPolicyExecutor _hitPolicy;

    public HitPolicyDecisionTableExecutor() => _hitPolicy = new HitPolicyExecutor(_raw);

    public async Task<DecisionTableExecutionResult> ExecuteAsync(
        DecisionTable table,
        IReadOnlyDictionary<string, object?> inputFacts,
        CancellationToken cancellationToken = default)
    {
        if (!HitPolicyExecutor.NeedsWorkaround(table.HitPolicy))
            return await _raw.ExecuteAsync(table, inputFacts, cancellationToken);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        HitPolicyExecutor.Result result =
            await _hitPolicy.ExecuteAsync(table, inputFacts, ct: cancellationToken);
        return new DecisionTableExecutionResult
        {
            Matched = result.Matched,
            HitPolicy = result.Policy,
            MatchedRowIds = result.MatchedRowIds,
            EvaluationTime = sw.Elapsed,
            Outputs = result.Matched
                ? [new DecisionTableOutputRow
                   {
                       RowId = string.Join(",", result.MatchedRowIds),
                       Outputs = result.Outputs
                   }]
                : []
        };
    }

    /// <summary>
    /// Traced path for the DecisionTrace explanation tree. Without this
    /// override the interface default synthesizes a minimal tree (matched
    /// rows only, no conditions, English reasons). Non-workaround policies
    /// delegate to the raw executor's full tree; workaround policies keep
    /// the demo aggregation for the outputs and take the tree from the same
    /// Collect clone the workaround matches with (every matched row
    /// contributes to a Collect*/OutputOrder result, so row outcomes stay
    /// truthful). When the workaround is retired (core implements the full
    /// hit policies), this collapses to a plain pass-through.
    /// </summary>
    public async Task<DecisionTableExecutionResult> ExecuteWithTraceAsync(
        DecisionTable table,
        IReadOnlyDictionary<string, object?> inputFacts,
        CancellationToken cancellationToken = default)
    {
        if (!HitPolicyExecutor.NeedsWorkaround(table.HitPolicy))
            return await _raw.ExecuteWithTraceAsync(table, inputFacts, cancellationToken);

        DecisionTableExecutionResult aggregated =
            await ExecuteAsync(table, inputFacts, cancellationToken);
        DecisionTableExecutionResult traced = await _raw.ExecuteWithTraceAsync(
            HitPolicyExecutor.CloneWithPolicy(table, HitPolicy.Collect),
            inputFacts, cancellationToken);
        return new DecisionTableExecutionResult
        {
            Matched = aggregated.Matched,
            HitPolicy = aggregated.HitPolicy,
            MatchedRowIds = aggregated.MatchedRowIds,
            EvaluationTime = aggregated.EvaluationTime,
            Outputs = aggregated.Outputs,
            Trace = traced.Trace
        };
    }
}
