using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Logging.Abstractions;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Runtime.Adapters;
using Muonroi.Templating.Abstractions;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Executes the new Studio node types through the real Muonroi Runtime
/// adapters (docs/RULE-ENGINE-DEPTH-PLAN.md §1):
///  - "code"   → JavaScriptRuleAdapter (Jint sandbox, no CLR access),
///  - "feel"   → FeelRuleAdapter (FEEL boolean expression),
///  - "liquid" → LiquidRuleAdapter (Scriban template engine).
/// The Studio record (dictionary) is the rule context; a FactBag seeded from
/// the record carries adapter outputs back into the record. Branch semantics:
/// adapter Passed = Đúng branch, condition-false Failure = Sai branch, any
/// other Failure = node error (the adapters encode false as Failure, so the
/// message distinguishes it — verified against building-block source).
/// </summary>
public sealed class RuntimeNodeExecutor(
    IMLog<JavaScriptRuleAdapter<Dictionary<string, object?>>> jsLog,
    IMLog<FeelRuleAdapter<Dictionary<string, object?>>> feelLog,
    IMLog<LiquidRuleAdapter<Dictionary<string, object?>>> liquidLog,
    ITemplateEngine? templateEngine = null)
{
    private static readonly ReflectionContextProjector<Dictionary<string, object?>>
        Projector = new();
    private static readonly MJsonSerializeService Json = new();

    public sealed record Outcome(
        bool Ok, string? Branch, string Effect, string? Error);

    private static FactBag SeedFacts(Dictionary<string, object?> record)
    {
        var facts = new FactBag();
        foreach ((string key, object? value) in record)
            facts.Set(key, DynamicWorkflowEngine.NormalizeFactValue(value));
        return facts;
    }

    private static void MergeFacts(FactBag facts, Dictionary<string, object?> record)
    {
        foreach (string key in facts.Keys)
        {
            if (key.StartsWith("__node.", StringComparison.Ordinal)) continue;
            record[key] = DynamicWorkflowEngine.NormalizeFactValue(facts.Get<object>(key));
        }
    }

    private static List<FeelOutputField> ParseOutputFields(string? lines)
    {
        var fields = new List<FeelOutputField>();
        foreach (string line in (lines ?? "").Split('\n',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            fields.Add(new FeelOutputField
            {
                Path = line[..eq].Trim(),
                ValueExpression = line[(eq + 1)..].Trim(),
                DataType = "string"
            });
        }
        return fields;
    }

    /// <summary>JavaScript sandbox node. Config: expression, outputFields
    /// (lines "field=jsExpression").</summary>
    public async Task<Outcome> RunCodeAsync(
        string nodeId, string? expression, string? outputFields,
        Dictionary<string, object?> record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            string msg = "Bước mã JavaScript chưa có biểu thức. Hãy bấm vào bước và nhập biểu thức, ví dụ total > 100.";
            return new Outcome(false, null, msg, msg);
        }
        var adapter = new JavaScriptRuleAdapter<Dictionary<string, object?>>(
            nodeId, expression, ParseOutputFields(outputFields), Projector, jsLog);
        FactBag facts = SeedFacts(record);
        RuleResult result = await adapter.EvaluateAsync(record, facts, ct);
        MergeFacts(facts, record);
        if (result.IsSuccess)
            return new Outcome(true, "true",
                $"Mã JavaScript (sandbox Jint) cho kết quả Đúng: {expression}", null);
        string error = string.Join("; ", result.Errors);
        if (error.Contains("falsy", StringComparison.OrdinalIgnoreCase))
            return new Outcome(true, "false",
                $"Mã JavaScript (sandbox Jint) cho kết quả Sai: {expression}", null);
        string friendly = $"Mã JavaScript chạy lỗi: {error}";
        return new Outcome(false, null, friendly, friendly);
    }

    /// <summary>FEEL condition node. Config: expression, outputFields
    /// (lines "field=feelValueExpression").</summary>
    public async Task<Outcome> RunFeelAsync(
        string nodeId, string? expression, string? outputFields,
        Dictionary<string, object?> record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            string msg = "Bước điều kiện FEEL chưa có biểu thức. Ví dụ: total >= 100 and tier = \"vip\".";
            return new Outcome(false, null, msg, msg);
        }
        var adapter = new FeelRuleAdapter<Dictionary<string, object?>>(
            nodeId, expression, ParseOutputFields(outputFields), Projector, feelLog);
        FactBag facts = SeedFacts(record);
        RuleResult result = await adapter.EvaluateAsync(record, facts, ct);
        MergeFacts(facts, record);
        if (result.IsSuccess)
            return new Outcome(true, "true",
                $"Điều kiện FEEL cho kết quả Đúng: {expression}", null);
        string error = string.Join("; ", result.Errors);
        if (error.Contains("evaluated to false", StringComparison.OrdinalIgnoreCase))
            return new Outcome(true, "false",
                $"Điều kiện FEEL cho kết quả Sai: {expression}", null);
        string friendly = $"Điều kiện FEEL chạy lỗi: {error}";
        return new Outcome(false, null, friendly, friendly);
    }

    /// <summary>Liquid/Scriban template node. Config: template, outputField.</summary>
    public async Task<Outcome> RunLiquidAsync(
        string nodeId, string? template, string? outputField,
        Dictionary<string, object?> record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            string msg = "Bước mẫu Liquid chưa có nội dung mẫu. Ví dụ: Xin chào {{ name }}, đơn {{ total }}.";
            return new Outcome(false, null, msg, msg);
        }
        string outputKey = string.IsNullOrWhiteSpace(outputField)
            ? "liquidOutput" : outputField.Trim();
        var adapter = new LiquidRuleAdapter<Dictionary<string, object?>>(
            nodeId, template, "text", outputKey, Projector, Json, liquidLog,
            templateEngine);
        FactBag facts = SeedFacts(record);
        RuleResult result = await adapter.EvaluateAsync(record, facts, ct);
        MergeFacts(facts, record);
        if (result.IsSuccess)
        {
            string rendered = record.TryGetValue(outputKey, out object? v)
                ? v?.ToString() ?? "" : "";
            return new Outcome(true, null,
                $"Đã dựng mẫu Liquid vào trường {outputKey}: {rendered}", null);
        }
        string friendly = $"Mẫu Liquid chạy lỗi: {string.Join("; ", result.Errors)}";
        return new Outcome(false, null, friendly, friendly);
    }
}
