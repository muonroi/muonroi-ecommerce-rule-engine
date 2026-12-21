using Muonroi.RuleEngine.Abstractions;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Rules;

/// <summary>Scoped per-request collector filled by <see cref="AuditTraceHook"/>.</summary>
public sealed class TraceCollector
{
    private readonly List<RuleTraceEntry> _entries = [];
    private readonly HashSet<string> _recorded = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<RuleTraceEntry> Entries => _entries;

    public void Record(IRule<OrderContext> rule, RuleResult result, TimeSpan? duration)
    {
        if (!_recorded.Add(rule.Code)) return; // AfterRule + Error both fire on failure: keep first
        _entries.Add(new RuleTraceEntry(rule.Code, rule.Order, result.IsSuccess,
            result.Errors, duration?.TotalMilliseconds ?? 0));
    }
}

/// <summary>
/// Audit hook: the orchestrator invokes IHookHandler at BeforeRule/AfterRule/Error.
/// We record the per-rule trace (outcome, errors, duration) for the API response + audit DB.
/// Registered automatically by AddRulesFromAssemblies (IHookHandler scan).
/// </summary>
public sealed class AuditTraceHook(TraceCollector collector) : IHookHandler<OrderContext>
{
    public Task HandleAsync(HookPoint point, IRule<OrderContext> rule, RuleResult result,
        FactBag facts, OrderContext context, TimeSpan? duration = null, CancellationToken cancellationToken = default)
    {
        if (point is HookPoint.AfterRule or HookPoint.Error)
            collector.Record(rule, result, duration);
        return Task.CompletedTask;
    }
}
