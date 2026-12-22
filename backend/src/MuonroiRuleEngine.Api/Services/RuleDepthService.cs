using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Muonroi.Core.Abstractions.Context;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Proliferation.Brain;
using Muonroi.RuleEngine.Proliferation.Models;
using Muonroi.RuleEngine.Runtime.Rules;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Rule-engine depth surface (docs/RULE-ENGINE-DEPTH-PLAN.md §1/§3/§5):
/// compiles Studio graphs to Runtime flow-graph rulesets, publishes them
/// through the real <see cref="RulesEngineService"/> (signed file store,
/// hot-reload via change notifier + runtime cache), runs approval/canary
/// governance over RuleSetControlRecords, shadow-executes compiled rulesets
/// against the demo engine, and generates+runs deterministic Proliferation
/// scenarios. Full Studio-graph migration is intentionally dual-run: node
/// types with side effects the Runtime parser does not know are reported as
/// skipped instead of silently dropped.
/// </summary>
public sealed partial class RuleDepthService(
    AppDbContext db,
    RulesEngineService rules,
    ISystemExecutionContextAccessor executionContext,
    DynamicWorkflowEngine demoEngine,
    BillingService billing)
{
    public sealed record CompileResult(
        string Json, string[] CompiledNodeIds, object[] SkippedNodes);

    public sealed record PublishResult(
        string WorkflowName, int Version, string Status, bool IsActive,
        string[] CompiledNodeIds, object[] SkippedNodes, string[] Warnings);

    /// <summary>Ruleset names must match the file-store segment pattern.</summary>
    public static string SanitizeName(string name)
    {
        string slug = Regex.Replace((name ?? "").Trim().ToLowerInvariant(),
            @"[^a-z0-9._-]+", "-").Trim('-', '.');
        if (slug.Length == 0) slug = "ruleset";
        if (!char.IsLetterOrDigit(slug[0])) slug = "r-" + slug;
        return slug.Length > 100 ? slug[..100] : slug;
    }

    private IDisposable TenantScope(string tenantId, string actor)
    {
        ISystemExecutionContext previous = executionContext.Get();
        executionContext.Set(new SystemExecutionContext(
            tenantId: tenantId, userId: actor, username: actor,
            correlationId: Guid.NewGuid().ToString("N"),
            accessToken: null, apiKey: null, isAuthenticated: true,
            permissions: [], sourceType: "rule-depth"));
        return new Restore(() => executionContext.Set(previous));
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    // ── Graph compilation ────────────────────────────────────────────────

    private static string? Cfg(WorkflowNode node, string key) =>
        DynamicWorkflowEngine.GetString(node, key);

    private static string FeelLiteral(string? raw)
    {
        string value = (raw ?? "").Trim();
        if (value.Length == 0) return "\"\"";
        if (decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out _))
            return value;
        if (bool.TryParse(value, out bool b)) return b ? "true" : "false";
        return JsonSerializer.Serialize(value);
    }

    private static string? ConditionToFeel(WorkflowNode node)
    {
        string field = (Cfg(node, "field") ?? "").Trim();
        string op = (Cfg(node, "operator") ?? "eq").Trim();
        string rawValue = Cfg(node, "value") ?? "";
        if (field.Length == 0) return null;
        // {{fact}} references become bare FEEL variables.
        string value = Regex.Replace(rawValue.Trim(), @"^\{\{\s*([A-Za-z_][\w.]*)\s*\}\}$", "$1");
        string rhs = value == rawValue.Trim() ? FeelLiteral(value) : value;
        return op switch
        {
            "eq" => $"{field} = {rhs}",
            "ne" => $"{field} != {rhs}",
            "gt" => $"{field} > {rhs}",
            "gte" => $"{field} >= {rhs}",
            "lt" => $"{field} < {rhs}",
            "lte" => $"{field} <= {rhs}",
            "contains" => $"contains({field}, {rhs})",
            "isEmpty" => $"{field} = null",
            "notEmpty" => $"{field} != null",
            _ => null
        };
    }

    private static object[] OutputFields(string? lines) =>
        (lines ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries |
                                 StringSplitOptions.TrimEntries)
            .Select(line =>
            {
                int eq = line.IndexOf('=');
                return eq <= 0 ? null : new
                {
                    path = line[..eq].Trim(),
                    valueExpression = line[(eq + 1)..].Trim(),
                    dataType = "string"
                };
            })
            .Where(x => x is not null)
            .Cast<object>()
            .ToArray();

    /// <summary>Compile the Runtime-eligible subset of a Studio graph into
    /// flow-graph JSON ({nodes, edges}) understood by RuleGraphParser.</summary>
    public CompileResult CompileGraph(WorkflowGraph graph)
    {
        var nodes = new List<object>();
        var compiled = new List<string>();
        var skipped = new List<object>();
        foreach (WorkflowNode node in graph.Nodes.OrderBy(n => n.Order))
        {
            object? compiledNode = node.Type switch
            {
                "condition" or "segment" when ConditionToFeel(node) is { } feel =>
                    Node(node, "feel", new
                    {
                        expression = new { language = "feel", body = feel },
                        outputFields = Array.Empty<object>()
                    }),
                "feel" => Node(node, "feel", new
                {
                    expression = new { language = "feel", body = Cfg(node, "expression") ?? "true" },
                    outputFields = OutputFields(Cfg(node, "outputFields"))
                }),
                "code" => Node(node, "condition", new
                {
                    expression = new { language = "javascript", body = Cfg(node, "expression") ?? "true" },
                    outputFields = OutputFields(Cfg(node, "outputFields"))
                }),
                "liquid" => Node(node, "liquid", new
                {
                    expression = new { language = "liquid", body = Cfg(node, "template") ?? "" },
                    liquidConfig = new
                    {
                        outputFormat = "text",
                        outputFactKey = Cfg(node, "outputField") ?? "liquidOutput"
                    },
                    outputFields = Array.Empty<object>()
                }),
                "setField" => Node(node, "feel", new
                {
                    expression = new { language = "feel", body = "true" },
                    outputFields = OutputFields(
                        $"{Cfg(node, "field")}={Cfg(node, "formula")}")
                }),
                "discount" => Node(node, "feel", new
                {
                    expression = new { language = "feel", body = "true" },
                    outputFields = OutputFields(
                        $"discountPercent={Cfg(node, "percent") ?? "0"}")
                }),
                "decisionTable" => Node(node, "decision-table", new
                {
                    decisionTableId = Cfg(node, "tableId") ?? "",
                    failOnNoMatch = false,
                    outputFields = Array.Empty<object>()
                }),
                "subWorkflow" => Node(node, "sub-flow", new
                {
                    subFlowConfig = new
                    {
                        targetFlowCode = SanitizeName(Cfg(node, "workflowId") ?? ""),
                        inputMappings = Array.Empty<object>(),
                        outputMappings = Array.Empty<object>()
                    },
                    outputFields = Array.Empty<object>()
                }),
                _ => null
            };
            if (compiledNode is null)
            {
                if (node.Type is not ("trigger" or "webhook-trigger"
                        or "schedule-trigger" or "end"))
                    skipped.Add(new
                    {
                        nodeId = node.Id,
                        type = node.Type,
                        reasonVi = "Bước này có tác dụng phụ hoặc chưa có adapter tương ứng " +
                                   "trong Runtime (http/loop/pdf/thông báo/giá/CEP) — chạy ở engine Studio."
                    });
                continue;
            }
            nodes.Add(compiledNode);
            compiled.Add(node.Id);
        }

        var compiledSet = new HashSet<string>(compiled, StringComparer.OrdinalIgnoreCase);
        var edges = graph.Edges
            .Where(e => compiledSet.Contains(e.From) && compiledSet.Contains(e.To))
            .Select(e => new
            {
                id = $"{e.From}->{e.To}",
                source = e.From,
                target = e.To,
                edgeType = e.Kind switch
                {
                    "true" => "on-true",
                    "false" => "on-false",
                    _ => "always"
                }
            })
            .ToArray();

        // Envelope shape: RuleSetDefinitionValidator requires 'flowGraph'
        // (the graph parser also accepts a bare {nodes,edges} payload).
        string json = JsonSerializer.Serialize(
            new { flowGraph = new { nodes, edges } }, SeedData.JsonOptions);
        return new CompileResult(json, [.. compiled], [.. skipped]);

        static object Node(WorkflowNode node, string type, object data) => new
        {
            id = node.Id,
            type,
            label = node.Label,
            data
        };
    }

    // ── Publish / governance ─────────────────────────────────────────────

    public async Task<PublishResult> PublishGraphAsync(
        string tenantId, string workflowName, WorkflowGraph graph, string actor,
        bool requireApproval, CancellationToken ct)
    {
        CompileResult compiled = CompileGraph(graph);
        return await PublishJsonAsync(tenantId, workflowName, compiled.Json, actor,
            requireApproval, compiled, ct);
    }

    public async Task<PublishResult> PublishJsonAsync(
        string tenantId, string workflowName, string json, string actor,
        bool requireApproval, CompileResult? compiled, CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        using IDisposable _ = TenantScope(tenantId, actor);
        RuleSetValidationResult validation =
            await rules.ValidateRuleSetAsync(name, json, ct);
        if (!validation.IsValid)
            throw new InvalidOperationException(
                "Ruleset không hợp lệ: " +
                string.Join("; ", validation.Errors.Select(e => e.Message)));
        int? previousActive = await rules.GetActiveVersionAsync(name, ct);
        // File store SaveAsync auto-activates; with approval required we
        // immediately restore the previous active version (hot-reload
        // notifier fires for both transitions).
        await rules.SaveRuleSetAsync(name, json, ct);
        int version = (await rules.GetVersionsAsync(name, ct)).DefaultIfEmpty(0).Max();
        string status = requireApproval ? "pending" : "active";
        if (requireApproval && previousActive is { } prev && prev != version)
            await rules.SetActiveVersionAsync(name, prev, ct);

        RuleSetControlRecord? record = await db.RuleSetControls.FirstOrDefaultAsync(
            r => r.TenantId == tenantId && r.WorkflowName == name && r.Version == version, ct);
        if (record is null)
        {
            record = new RuleSetControlRecord
            {
                TenantId = tenantId, WorkflowName = name, Version = version
            };
            db.RuleSetControls.Add(record);
        }
        record.Status = status;
        record.SubmittedBy = actor;
        record.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await MeterAsync(tenantId, "ruleset-publish", name, ct);
        int? active = await rules.GetActiveVersionAsync(name, ct);
        return new PublishResult(name, version, status, active == version,
            compiled?.CompiledNodeIds ?? [],
            compiled?.SkippedNodes ?? [],
            validation.Warnings.Select(w => w.Message).ToArray());
    }

    public async Task<object> VersionsAsync(
        string tenantId, string workflowName, CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        using IDisposable _ = TenantScope(tenantId, "system");
        var details = await rules.GetVersionDetailsAsync(name, 50, 0, ct);
        var controls = await db.RuleSetControls.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.WorkflowName == name)
            .ToListAsync(ct);
        return new
        {
            workflowName = name,
            activeVersion = await rules.GetActiveVersionAsync(name, ct),
            versions = details.Select(d =>
            {
                RuleSetControlRecord? c = controls.FirstOrDefault(x => x.Version == d.Version);
                return new
                {
                    version = d.Version,
                    storeStatus = d.Status,
                    isActive = d.IsActive,
                    createdAt = d.CreatedAt,
                    controlStatus = c?.Status ?? (d.IsActive ? "active" : "superseded"),
                    submittedBy = c?.SubmittedBy,
                    decidedBy = c?.DecidedBy,
                    canaryTenantId = c?.CanaryTenantId,
                    canaryPercent = c?.CanaryPercent
                };
            }).ToArray()
        };
    }

    public async Task<IReadOnlyList<string>> ListRulesetsAsync(
        string tenantId, CancellationToken ct)
    {
        using IDisposable _ = TenantScope(tenantId, "system");
        return await rules.GetWorkflowsAsync(ct);
    }

    private async Task<RuleSetControlRecord> RequireRecordAsync(
        string tenantId, string name, int version, CancellationToken ct) =>
        await db.RuleSetControls.FirstOrDefaultAsync(
            r => r.TenantId == tenantId && r.WorkflowName == name && r.Version == version, ct)
        ?? throw new InvalidOperationException(
            $"Không tìm thấy ruleset '{name}' phiên bản {version} của shop này.");

    /// <summary>Approve (and activate) or reject a pending version.
    /// Maker-checker: the submitter cannot approve their own version unless
    /// they are the only admin path (ApiKey actor "api-key").</summary>
    public async Task<object> DecideAsync(
        string tenantId, string workflowName, int version, bool approve,
        string actor, string? reason, CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        RuleSetControlRecord record = await RequireRecordAsync(tenantId, name, version, ct);
        if (approve && record.Status == "pending" &&
            string.Equals(record.SubmittedBy, actor, StringComparison.OrdinalIgnoreCase) &&
            actor != "api-key")
            throw new InvalidOperationException(
                "Người gửi duyệt không tự duyệt được (maker-checker). " +
                "Hãy nhờ một quản trị viên khác duyệt.");
        using IDisposable _ = TenantScope(tenantId, actor);
        if (approve)
        {
            await rules.SetActiveVersionAsync(name, version, ct);
            record.Status = "active";
        }
        else
        {
            record.Status = "rejected";
            record.CanaryTenantId = null;
            record.CanaryPercent = null;
        }
        record.DecidedBy = actor;
        record.DecisionReason = reason ?? "";
        record.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new { workflowName = name, version, status = record.Status };
    }

    /// <summary>Activate/rollback to an approved or previously active version.</summary>
    public async Task<object> ActivateAsync(
        string tenantId, string workflowName, int version, string actor,
        CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        RuleSetControlRecord? record = await db.RuleSetControls.FirstOrDefaultAsync(
            r => r.TenantId == tenantId && r.WorkflowName == name && r.Version == version, ct);
        if (record is { Status: "pending" or "rejected" })
            throw new InvalidOperationException(
                $"Phiên bản {version} đang ở trạng thái '{record.Status}' — " +
                "cần được duyệt trước khi kích hoạt.");
        using IDisposable _ = TenantScope(tenantId, actor);
        await rules.SetActiveVersionAsync(name, version, ct);
        if (record is not null)
        {
            record.Status = "active";
            record.DecidedBy = actor;
            record.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return new { workflowName = name, version, status = "active", isActive = true };
    }

    public async Task<object> StartCanaryAsync(
        string tenantId, string workflowName, int version, string? canaryTenantId,
        int? canaryPercent, string actor, CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        RuleSetControlRecord record = await RequireRecordAsync(tenantId, name, version, ct);
        if (record.Status is "pending" or "rejected")
            throw new InvalidOperationException(
                "Chỉ phiên bản đã duyệt mới chạy canary được.");
        record.CanaryTenantId = string.IsNullOrWhiteSpace(canaryTenantId)
            ? null : canaryTenantId.Trim();
        record.CanaryPercent = canaryPercent is null
            ? null : Math.Clamp(canaryPercent.Value, 0, 100);
        if (record.Status == "draft") record.Status = "approved";
        record.DecidedBy = actor;
        record.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new
        {
            workflowName = name, version,
            canaryTenantId = record.CanaryTenantId,
            canaryPercent = record.CanaryPercent,
            messageVi = "Đã bật canary: tenant đích sẽ chạy phiên bản này, " +
                        "các tenant khác vẫn chạy bản đang kích hoạt."
        };
    }

    public async Task<object> StopCanaryAsync(
        string tenantId, string workflowName, int version, bool promote,
        string actor, CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        RuleSetControlRecord record = await RequireRecordAsync(tenantId, name, version, ct);
        record.CanaryTenantId = null;
        record.CanaryPercent = null;
        record.UpdatedAt = DateTime.UtcNow;
        if (promote)
        {
            using IDisposable _ = TenantScope(tenantId, actor);
            await rules.SetActiveVersionAsync(name, version, ct);
            record.Status = "active";
        }
        record.DecidedBy = actor;
        await db.SaveChangesAsync(ct);
        return new
        {
            workflowName = name, version, promoted = promote,
            status = record.Status
        };
    }

    // ── Execute / shadow ─────────────────────────────────────────────────

    public async Task<object> ExecuteAsync(
        string tenantId, string workflowName,
        Dictionary<string, object?> facts, string actor, CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        using IDisposable _ = TenantScope(tenantId, actor);
        var context = new Dictionary<string, object?>(facts, StringComparer.OrdinalIgnoreCase);
        OrchestratorResult result = await rules.ExecuteWithResultAsync(
            name, context, facts, ct);
        await MeterAsync(tenantId, "ruleset-execute", name, ct);
        return new
        {
            workflowName = name,
            activeVersion = await rules.GetActiveVersionAsync(name, ct),
            isSuccess = result.IsSuccess,
            errors = result.Errors,
            facts = CleanFacts(result.Facts),
            ruleResults = result.RuleResults.ToDictionary(
                kv => kv.Key,
                kv => new { kv.Value.IsSuccess, kv.Value.Errors })
        };
    }

    /// <summary>Dual-run: demo engine (authoritative, dry-run) vs compiled
    /// Runtime ruleset (shadow) on the same facts; diff the outputs.</summary>
    public async Task<object> ShadowRunAsync(
        string tenantId, string workflowName, WorkflowGraph graph,
        Dictionary<string, object?> facts, string actor, CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        CompileResult compiled = CompileGraph(graph);
        PublishResult published = await PublishJsonAsync(
            tenantId, name, compiled.Json, actor,
            requireApproval: false, compiled, ct);

        var demoRecord = new Dictionary<string, object?>(facts, StringComparer.OrdinalIgnoreCase);
        GenericRunResult demo = await demoEngine.RunGraphAsync(graph, demoRecord,
            new DynamicWorkflowEngine.Context
            {
                TenantId = tenantId, Entity = "orders",
                Operation = "ShadowRun", DryRun = true
            }, ct);

        using IDisposable _ = TenantScope(tenantId, actor);
        var shadowContext = new Dictionary<string, object?>(facts, StringComparer.OrdinalIgnoreCase);
        OrchestratorResult shadow = await rules.ExecuteWithResultAsync(
            name, shadowContext, facts, ct);
        Dictionary<string, object?> shadowFacts = CleanFacts(shadow.Facts);

        // Demo-engine bookkeeping facts for skipped/side-effect nodes are not
        // part of the compiled ruleset output; excluding them keeps "match"
        // about business facts (skipped nodes are reported separately).
        var metaKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cepCount", "cepFlagged", "cepThreshold", "cepWindowMinutes",
            "decisionTableMatched", "decisionTableRow", "decisionTableRows",
            "decisionTablePolicy", "notificationChannel", "notificationSent",
            "notificationOutbox", "originalTotal"
        };
        var diffs = new List<object>();
        foreach (string key in demoRecord.Keys.Union(shadowFacts.Keys)
                     .OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (key.StartsWith("__", StringComparison.Ordinal)) continue;
            if (metaKeys.Contains(key)) continue;
            demoRecord.TryGetValue(key, out object? demoValue);
            shadowFacts.TryGetValue(key, out object? shadowValue);
            string demoText = NormalizeText(demoValue);
            string shadowText = NormalizeText(shadowValue);
            if (!string.Equals(demoText, shadowText, StringComparison.OrdinalIgnoreCase))
                diffs.Add(new { key, demo = demoText, shadow = shadowText });
        }
        await MeterAsync(tenantId, "ruleset-shadow", name, ct);
        return new
        {
            workflowName = name,
            publishedVersion = published.Version,
            compiledNodeIds = compiled.CompiledNodeIds,
            skippedNodes = compiled.SkippedNodes,
            demo = new
            {
                rejected = demo.Rejected, failed = demo.Failed,
                record = demoRecord
            },
            shadow = new
            {
                isSuccess = shadow.IsSuccess,
                errors = shadow.Errors,
                facts = shadowFacts
            },
            diffs,
            match = diffs.Count == 0
        };
    }

    internal static Dictionary<string, object?> CleanFacts(FactBag facts)
    {
        var clean = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in facts.Keys)
        {
            if (key.StartsWith("__", StringComparison.Ordinal)) continue;
            // Orchestrator injects a "result" envelope fact; not user data.
            if (key == "result" && facts.Get<object>(key) is
                System.Collections.IDictionary) continue;
            clean[key] = DynamicWorkflowEngine.NormalizeFactValue(facts.Get<object>(key));
        }
        return clean;
    }

    private static string NormalizeText(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        decimal d => d.ToString("0.####", CultureInfo.InvariantCulture),
        double d => d.ToString("0.####", CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };

    // ── Proliferation (deterministic, no AI key) ─────────────────────────

    public async Task<object> ProliferateAsync(
        string tenantId, string workflowName, string actor, CancellationToken ct)
    {
        string name = SanitizeName(workflowName);
        using IDisposable _ = TenantScope(tenantId, actor);
        string? json = await rules.GetRuleSetAsync(name, null, ct)
            ?? throw new InvalidOperationException(
                $"Ruleset '{name}' chưa được xuất bản. Hãy xuất bản trước.");
        RuleSetKind kind = RuleSetKindDetector.Detect(json);
        RuleSetSchema schema = RuleSetSchemaExtractor.Extract(json, kind);
        if (schema.InputFields.Count == 0)
        {
            // Upstream extractor only finds "input.<field>" patterns; flow
            // graphs reference bare fact names in FEEL/JS bodies. Derive the
            // input schema from expression identifiers instead.
            var fields = DeriveInputFields(json);
            if (fields.Count > 0)
                schema = new RuleSetSchema(kind, fields, schema.OutputFields);
        }
        var context = new ProliferationContext
        {
            Scope = ProliferationScope.Rule,
            RemainingBudget = 24,
            TenantId = tenantId
        };
        var scenarios = new List<NeuronScenario>();
        scenarios.AddRange(new SyntheticScenarioGenerator().Generate(name, schema, context));
        scenarios.AddRange(new DefaultChaosScenarioGenerator()
            .GenerateChaosScenarios(name, json, schema, budget: 8));

        var results = new List<object>();
        int passed = 0;
        foreach (NeuronScenario scenario in scenarios.Take(24))
        {
            bool ok;
            string detail;
            try
            {
                // "facts" context type is registered in Program.cs
                // (MRuleContextJsonRegistry.AddRuleContext<Dictionary<...>>).
                FactBag facts = await rules.DryRunAsync(
                    name, json, scenario.InputFacts,
                    contextType: "facts",
                    cancellationToken: ct);
                ok = true;
                detail = string.Join(", ", CleanFacts(facts)
                    .Take(6).Select(kv => $"{kv.Key}={NormalizeText(kv.Value)}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A condition evaluating to false is a successful execution
                // of a boundary scenario, not an engine failure.
                ok = ex.Message.Contains("evaluated to false",
                         StringComparison.OrdinalIgnoreCase) ||
                     ex.Message.Contains("falsy", StringComparison.OrdinalIgnoreCase);
                detail = ex.Message;
            }
            if (ok) passed++;
            results.Add(new
            {
                name = scenario.ScenarioName,
                type = scenario.Type.ToString(),
                expected = scenario.ExpectedBehavior,
                input = scenario.InputFacts,
                executed = ok,
                detail
            });
        }
        await MeterAsync(tenantId, "proliferation", name, ct);
        return new
        {
            workflowName = name,
            kind = kind.ToString(),
            inputFields = schema.InputFields.Select(f => new
            {
                f.Name, f.DataType, f.IsRequired
            }).ToArray(),
            total = results.Count,
            executedOk = passed,
            scenarios = results,
            noteVi = "Kịch bản biên/chaos sinh tự động (không cần khoá AI) và chạy thử " +
                     "qua Runtime thật; kịch bản lỗi thường là dữ liệu biên cố ý."
        };
    }

    private static List<FieldSchema> DeriveInputFields(string rulesetJson)
    {
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "true", "false", "null", "and", "or", "not", "if", "then", "else",
            "contains", "in", "instance", "of"
        };
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rulesetJson);
            CollectBodies(doc.RootElement, names, outputs, keywords);
        }
        catch (JsonException) { return []; }
        names.ExceptWith(outputs);
        return names.Take(12)
            .Select(n => new FieldSchema(n, "number", true, "Derived from expression"))
            .ToList();

        static void CollectBodies(JsonElement element, SortedSet<string> names,
            HashSet<string> outputs, HashSet<string> keywords)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                // Liquid node bodies are prose templates, not expressions:
                // identifiers in them (incl. non-ASCII words) are not inputs.
                bool isLiquid = element.TryGetProperty("type", out JsonElement typeEl)
                    && typeEl.ValueKind == JsonValueKind.String
                    && typeEl.GetString() == "liquid";
                if (isLiquid) return;
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (prop.NameEquals("outputFields") &&
                        prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty field in prop.Value.EnumerateObject())
                        {
                            outputs.Add(field.Name);
                            if (field.Value.ValueKind == JsonValueKind.String)
                                AddIdentifiers(field.Value.GetString() ?? "",
                                    names, keywords);
                        }
                    }
                    else if (prop.NameEquals("outputFields") &&
                        prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement field in prop.Value.EnumerateArray())
                        {
                            if (field.ValueKind != JsonValueKind.Object) continue;
                            if (field.TryGetProperty("path", out JsonElement pathEl) &&
                                pathEl.ValueKind == JsonValueKind.String)
                                outputs.Add(pathEl.GetString() ?? "");
                            if (field.TryGetProperty("valueExpression",
                                    out JsonElement exprEl) &&
                                exprEl.ValueKind == JsonValueKind.String)
                                AddIdentifiers(exprEl.GetString() ?? "",
                                    names, keywords);
                        }
                    }
                    else if (prop.NameEquals("body") &&
                        prop.Value.ValueKind == JsonValueKind.String)
                    {
                        AddIdentifiers(prop.Value.GetString() ?? "", names, keywords);
                    }
                    else CollectBodies(prop.Value, names, outputs, keywords);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                    CollectBodies(item, names, outputs, keywords);
            }
        }

        static void AddIdentifiers(string body, SortedSet<string> names,
            HashSet<string> keywords)
        {
            body = Regex.Replace(body, "\"[^\"]*\"|'[^']*'", " ");
            foreach (Match m in Regex.Matches(body, @"[A-Za-z_][A-Za-z0-9_]*"))
                if (!keywords.Contains(m.Value)) names.Add(m.Value);
        }
    }

    // ── Metering (billing/quota seam) ────────────────────────────────────

    /// <summary>Meter rule-depth usage into the same source of truth billing
    /// reads: a WorkflowRun row (TriggerType = ruleset-publish / -execute /
    /// -shadow / proliferation), so runs-this-month, quota sync and usage
    /// aggregation include Runtime executions. Execution itself is never
    /// blocked here — plan checks stay at the product surface.</summary>
    private async Task MeterAsync(
        string tenantId, string kind, string workflowName, CancellationToken ct)
    {
        try
        {
            db.WorkflowRuns.Add(new WorkflowRun
            {
                TenantId = tenantId,
                WorkflowName = workflowName,
                TriggerType = kind,
                Status = "success",
                StartedAt = DateTime.UtcNow,
                FinishedAt = DateTime.UtcNow,
                CreatedBy = "system"
            });
            await db.SaveChangesAsync(ct);
            _ = await billing.CheckAsync(tenantId, "run", ct);
        }
        catch
        {
            // Metering must never break rule execution.
        }
    }
}
