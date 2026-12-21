using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Advanced flow traversal for the generic engine: loop (each/done ports),
/// fork + merge join, and sub-workflow calls. Execution is segment-based:
/// a segment walks one path until it ends, hits a stop node (loop back-edge
/// or a merge join), or fails. Forks (one step with several outgoing paths)
/// run each branch on a cloned record, then merge facts at the join node.
///
/// Sub-workflow semantics mirror muonroi-building-block's
/// SubFlowRuleAdapter (input/output fact mapping + call-stack cycle guard);
/// that adapter executes child flows from the Runtime rule store, while
/// Studio workflows live in this app's DB, so the same contract is applied
/// here against published WorkflowDefinitions (see docs/ADVANCED-FLOW.md).
/// </summary>
public sealed partial class DynamicWorkflowEngine
{
    /// <summary>Hard safety caps, independent of user config.</summary>
    public const int MaxLoopIterations = 100;
    public const int MaxSubWorkflowDepth = 3;
    private const int MaxSegmentSteps = 200;

    internal sealed class FlowState(
        DynamicWorkflowEngine engine, WorkflowGraph graph,
        GenericRunResult result, Context ctx, CancellationToken ct)
    {
        public List<WorkflowNode> Nodes { get; } = graph.Nodes ?? [];
        public Dictionary<string, WorkflowNode> ById { get; } =
            (graph.Nodes ?? []).GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<WorkflowEdge>> Outgoing { get; } = BuildOutgoing(graph);
        public HashSet<string> Visited { get; } = new(StringComparer.OrdinalIgnoreCase);
        public GenericRunResult Result => result;
        public Context Ctx => ctx;
        public CancellationToken Ct => ct;
        public DynamicWorkflowEngine Engine => engine;

        private static Dictionary<string, List<WorkflowEdge>> BuildOutgoing(WorkflowGraph graph)
        {
            var byId = (graph.Nodes ?? []).GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var outgoing = byId.Keys.ToDictionary(id => id, _ => new List<WorkflowEdge>(),
                StringComparer.OrdinalIgnoreCase);
            foreach (WorkflowEdge e in graph.Edges ?? [])
                if (outgoing.ContainsKey(e.From) && byId.ContainsKey(e.To)) outgoing[e.From].Add(e);
            return outgoing;
        }

        public List<WorkflowEdge> EdgesFrom(string nodeId, params string[] kinds) =>
            Outgoing.TryGetValue(nodeId, out var edges)
                ? edges.Where(e => kinds.Length == 0 ||
                    kinds.Contains(e.Kind, StringComparer.OrdinalIgnoreCase)).ToList()
                : [];

        public void Trace(WorkflowNode node, string effect, bool ok, string status,
            double durationMs, string? error, Dictionary<string, object?> record,
            string? labelPrefix = null)
        {
            var step = new WorkflowStepTrace(node.Id, node.Type,
                (labelPrefix ?? ctx.TracePrefix) + node.Label, effect, ok, status,
                Math.Round(durationMs, 2), error, Snapshot(record));
            result.Trace.Add(step);
            ctx.OnStep?.Invoke(step);
        }
    }

    /// <summary>How a segment ended: reached a stop node (join/loop-back),
    /// reached an end node, ran out of edges, or failed/rejected.</summary>
    internal sealed record SegmentOutcome(string? ReachedNodeId, bool Failed);

    /// <summary>
    /// Walk one path starting at <paramref name="startId"/>. Stops before
    /// executing any node in <paramref name="stopAt"/> (the caller owns that
    /// node: merge join or loop). <paramref name="path"/> guards graph cycles
    /// on this path; loop bodies get a fresh path per iteration.
    /// </summary>
    private async Task<SegmentOutcome> RunSegmentAsync(
        FlowState state, string startId, Dictionary<string, object?> record,
        HashSet<string>? stopAt, HashSet<string> path)
    {
        string? currentId = startId;
        int guard = 0;
        while (currentId is not null && guard++ < MaxSegmentSteps)
        {
            if (stopAt is not null && stopAt.Contains(currentId))
                return new SegmentOutcome(currentId, Failed: false);
            if (!state.ById.TryGetValue(currentId, out WorkflowNode? current))
                return new SegmentOutcome(null, Failed: false);
            if (!path.Add(current.Id))
            {
                state.Trace(current, "Phát hiện vòng lặp — dừng quy trình.", false, "error", 0,
                    "Quy trình có vòng lặp.", record);
                state.Result.Failed = true;
                state.Result.ErrorMessage = "Quy trình có vòng lặp.";
                return new SegmentOutcome(null, Failed: true);
            }
            state.Visited.Add(current.Id);
            var stopwatch = Stopwatch.StartNew();

            // ── Loop node: body per item, then continue at "done" ──────────
            if (current.Type == "loop")
            {
                (bool loopOk, string? loopError) = await RunLoopAsync(state, current, record, path);
                stopwatch.Stop();
                if (!loopOk)
                {
                    state.Result.Failed = true;
                    state.Result.ErrorMessage = loopError;
                    return new SegmentOutcome(null, Failed: true);
                }
                var doneEdges = state.EdgesFrom(current.Id, "done");
                if (doneEdges.Count == 0)
                    doneEdges = state.EdgesFrom(current.Id, "dependsOn", "next", "");
                if (doneEdges.Count > 1 && BranchesConvergeAtMerge(state, doneEdges))
                {
                    (string? joinId, bool forkFailed) =
                        await RunForkAsync(state, current, doneEdges, record, path);
                    if (forkFailed) return new SegmentOutcome(null, Failed: true);
                    if (joinId is null) return new SegmentOutcome(null, Failed: false);
                    path.Add(joinId);
                    state.Visited.Add(joinId);
                    currentId = NextSingle(state, state.ById[joinId], branch: null)?.To;
                }
                else currentId = doneEdges.FirstOrDefault()?.To;
                continue;
            }

            // ── Merge node reached on a single path (Đúng/Sai join) ────────
            if (current.Type == "merge")
            {
                stopwatch.Stop();
                state.Trace(current,
                    "Đã hội tụ tại điểm gộp nhánh — dữ liệu các nhánh đã chạy được gộp lại, quy trình đi tiếp.",
                    true, "ran", stopwatch.Elapsed.TotalMilliseconds, null, record);
                currentId = NextSingle(state, current, branch: null)?.To;
                continue;
            }

            // ── Sub-workflow node ──────────────────────────────────────────
            if (current.Type == "subWorkflow")
            {
                (string effect, bool ok, string? error, bool stopRun) =
                    await RunSubWorkflowAsync(state, current, record);
                stopwatch.Stop();
                state.Trace(current, effect, ok, ok ? "ran" : "error",
                    stopwatch.Elapsed.TotalMilliseconds, error, record);
                if (!ok)
                {
                    state.Result.HasErrors = true;
                    if (stopRun)
                    {
                        state.Result.Failed = true;
                        state.Result.ErrorMessage = error;
                        return new SegmentOutcome(null, Failed: true);
                    }
                }
                else state.Result.Actions.Add(effect);
                currentId = NextSingle(state, current, branch: null)?.To;
                continue;
            }

            // ── Ordinary node ──────────────────────────────────────────────
            NodeOutcome outcome = await ExecuteNodeAsync(
                current, record, state.Ctx, state.Result, state.Ct);
            stopwatch.Stop();
            state.Trace(current, outcome.Effect, outcome.Ok, outcome.Status,
                stopwatch.Elapsed.TotalMilliseconds, outcome.Error, record);
            if (current.Type == "end")
                return new SegmentOutcome(current.Id, Failed: false);
            if (outcome.StopRun || state.Result.Rejected)
                return new SegmentOutcome(null, Failed: true);

            // Fork: several plain outgoing paths = parallel branches that
            // must converge at a merge node (branch Đúng/Sai stays exclusive).
            if (outcome.Branch is null)
            {
                var plain = state.EdgesFrom(current.Id, "dependsOn", "next", "");
                // Edges back into a loop node end a loop body, not a fork.
                plain = plain.Where(e => !(stopAt?.Contains(e.To) ?? false)).ToList();
                if (plain.Count > 1 && BranchesConvergeAtMerge(state, plain))
                {
                    (string? joinId, bool forkFailed) =
                        await RunForkAsync(state, current, plain, record, path);
                    if (forkFailed) return new SegmentOutcome(null, Failed: true);
                    if (joinId is null) return new SegmentOutcome(null, Failed: false);
                    // Continue after the merge node (already traced by fork).
                    path.Add(joinId);
                    state.Visited.Add(joinId);
                    currentId = NextSingle(state, state.ById[joinId], branch: null)?.To;
                    continue;
                }
            }
            currentId = NextSingle(state, current, outcome.Branch)?.To;
        }
        return new SegmentOutcome(null, Failed: false);
    }

    /// <summary>Fork semantics apply only when at least two branches can
    /// reach a merge node. Legacy DAG graphs (pricing template: one node
    /// with several dependsOn edges, no merge) keep single-path traversal.</summary>
    private static bool BranchesConvergeAtMerge(FlowState state, List<WorkflowEdge> branches)
    {
        int converging = 0;
        foreach (WorkflowEdge branch in branches)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>([branch.To]);
            bool reachesMerge = false;
            while (queue.Count > 0 && !reachesMerge)
            {
                string id = queue.Dequeue();
                if (!seen.Add(id) || !state.ById.TryGetValue(id, out WorkflowNode? node)) continue;
                if (node.Type == "merge") { reachesMerge = true; break; }
                foreach (WorkflowEdge e in state.EdgesFrom(id)) queue.Enqueue(e.To);
            }
            if (reachesMerge && ++converging >= 2) return true;
        }
        return false;
    }

    private static WorkflowEdge? NextSingle(FlowState state, WorkflowNode node, string? branch)
    {
        var edges = state.EdgesFrom(node.Id);
        return branch is null
            ? edges.FirstOrDefault(e => e.Kind is "dependsOn" or "next" or "")
            : edges.FirstOrDefault(e =>
                    string.Equals(e.Kind, branch, StringComparison.OrdinalIgnoreCase))
              ?? edges.FirstOrDefault(e => e.Kind is "dependsOn" or "next" or "");
    }

    // ── Fork / merge ────────────────────────────────────────────────────────

    /// <summary>
    /// Run each fork branch on a cloned record until it reaches a merge node
    /// (or ends), then merge branch facts into the parent record using the
    /// merge node's policy. Branches run sequentially in edge order —
    /// deterministic, same trace shape as a parallel join.
    /// Returns the join node id (already traced) or null when branches ended
    /// without a merge.
    /// </summary>
    private async Task<(string? JoinId, bool Failed)> RunForkAsync(
        FlowState state, WorkflowNode forkNode, List<WorkflowEdge> branches,
        Dictionary<string, object?> record, HashSet<string> path)
    {
        var mergeIds = state.Nodes.Where(n => n.Type == "merge")
            .Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var branchRecords = new List<Dictionary<string, object?>>();
        var branchErrors = new List<string>();
        string? joinId = null;

        foreach (WorkflowEdge edge in branches)
        {
            var branchRecord = new Dictionary<string, object?>(record, StringComparer.OrdinalIgnoreCase);
            var branchPath = new HashSet<string>(path, StringComparer.OrdinalIgnoreCase);
            bool failedBefore = state.Result.Failed;
            SegmentOutcome outcome = await RunSegmentAsync(
                state, edge.To, branchRecord, mergeIds, branchPath);
            branchRecords.Add(branchRecord);
            if (outcome.ReachedNodeId is not null &&
                state.ById.TryGetValue(outcome.ReachedNodeId, out WorkflowNode? reached) &&
                reached.Type == "merge")
                joinId ??= reached.Id;
            if (outcome.Failed || (state.Result.Failed && !failedBefore))
            {
                branchErrors.Add(state.Result.ErrorMessage ?? "Một nhánh bị lỗi.");
                // Branch failure is decided by the merge policy below, so
                // clear the hard-fail flag until we know the policy.
                state.Result.Failed = failedBefore;
                state.Result.HasErrors = true;
            }
            if (state.Result.Rejected)
            {
                branchErrors.Add(state.Result.RejectMessage ?? "Một nhánh từ chối dữ liệu.");
                state.Result.Rejected = false;
                state.Result.HasErrors = true;
            }
        }

        WorkflowNode? mergeNode = joinId is not null ? state.ById[joinId] : null;
        string policy = (mergeNode is null ? null : GetString(mergeNode, "mergePolicy")) ?? "lastWins";
        string onError = (mergeNode is null ? null : GetString(mergeNode, "onBranchError")) ?? "continue";

        // Merge branch facts: only keys a branch changed vs the fork record.
        var changedKeys = new List<string>();
        foreach (var branchRecord in branchRecords)
            foreach ((string key, object? value) in branchRecord)
            {
                bool changed = !record.TryGetValue(key, out object? before) ||
                               !Equals(NormalizeFactValue(before), NormalizeFactValue(value));
                if (!changed) continue;
                if (policy == "firstWins" && changedKeys.Contains(key)) continue;
                record[key] = value;
                if (!changedKeys.Contains(key)) changedKeys.Add(key);
            }

        string branchNote = branchErrors.Count == 0
            ? $"{branches.Count} nhánh đã chạy xong"
            : $"{branches.Count} nhánh đã chạy, {branchErrors.Count} nhánh lỗi ({string.Join("; ", branchErrors)})";
        string mergeEffect = mergeNode is null
            ? $"Các nhánh song song từ bước '{forkNode.Label}' đã chạy xong ({branchNote}) " +
              "nhưng chưa có bước Gộp nhánh để hội tụ — dữ liệu đã được gộp, quy trình kết thúc tại đây. " +
              "Hãy thêm bước “Gộp nhánh” và nối các nhánh vào đó."
            : $"Đã gộp {branchNote}. " +
              (changedKeys.Count > 0
                  ? $"Dữ liệu gộp về: {string.Join(", ", changedKeys)}."
                  : "Không nhánh nào thay đổi dữ liệu.");
        if (mergeNode is not null)
            state.Trace(mergeNode, mergeEffect, branchErrors.Count == 0,
                branchErrors.Count == 0 ? "ran" : "error", 0,
                branchErrors.Count == 0 ? null : string.Join("; ", branchErrors), record);
        else
            state.Result.Actions.Add(mergeEffect);

        if (branchErrors.Count > 0 && onError == "fail")
        {
            state.Result.Failed = true;
            state.Result.ErrorMessage = branchErrors[0];
            return (joinId, Failed: true);
        }
        return (joinId, Failed: false);
    }

    // ── Loop ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Loop node: iterate the list fact, running the "each" body segment per
    /// item with item/index facts. Body facts merge back each iteration
    /// (accumulator pattern); collectFact values gather into resultFact as a
    /// JSON list. Body ends at an edge back to the loop node, an end node,
    /// or when the path runs out of edges.
    /// </summary>
    private async Task<(bool Ok, string? Error)> RunLoopAsync(
        FlowState state, WorkflowNode node, Dictionary<string, object?> record,
        HashSet<string> path)
    {
        string sourceFact = (GetString(node, "sourceFact") ?? "").Trim();
        string itemFact = (GetString(node, "itemFact") ?? "item").Trim();
        if (itemFact.Length == 0) itemFact = "item";
        string indexFact = (GetString(node, "indexFact") ?? "index").Trim();
        if (indexFact.Length == 0) indexFact = "index";
        string collectFact = (GetString(node, "collectFact") ?? "").Trim();
        string resultFact = (GetString(node, "resultFact") ?? "loopResults").Trim();
        if (resultFact.Length == 0) resultFact = "loopResults";
        int maxIterations = (int)Math.Clamp(GetDecimal(node, "maxIterations") ?? 50, 1, MaxLoopIterations);
        bool continueOnError = string.Equals(
            GetString(node, "onItemError"), "continue", StringComparison.OrdinalIgnoreCase);

        WorkflowEdge? eachEdge = state.EdgesFrom(node.Id, "each").FirstOrDefault();
        if (eachEdge is null)
        {
            string msg = $"Bước lặp '{node.Label}' chưa nối cổng “Mỗi mục” tới bước xử lý từng mục. " +
                         "Hãy kéo đường nối từ cổng Mỗi mục của bước lặp.";
            state.Trace(node, msg, false, "error", 0, msg, record);
            return (false, msg);
        }
        if (sourceFact.Length == 0 || !record.TryGetValue(sourceFact, out object? source))
        {
            string msg = $"Bước lặp '{node.Label}' chưa có danh sách để lặp: " +
                         $"trường '{sourceFact}' đang trống. Hãy kiểm tra dữ liệu đầu vào " +
                         "hoặc bước trước (ví dụ gọi API) đã tạo danh sách này chưa.";
            state.Trace(node, msg, false, "error", 0, msg, record);
            return (false, msg);
        }
        List<object?> items = ParseListFact(source);
        bool truncated = items.Count > maxIterations;
        if (truncated) items = items.Take(maxIterations).ToList();

        var collected = new List<object?>();
        int completed = 0;
        var stopAt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { node.Id };
        for (int i = 0; i < items.Count; i++)
        {
            var itemRecord = new Dictionary<string, object?>(record, StringComparer.OrdinalIgnoreCase);
            SetItemFacts(itemRecord, itemFact, items[i]);
            itemRecord[indexFact] = (decimal)(i + 1);
            var bodyPath = new HashSet<string>(path, StringComparer.OrdinalIgnoreCase);
            bool failedBefore = state.Result.Failed;
            string prefix = $"{state.Ctx.TracePrefix}Vòng {i + 1}/{items.Count} · ";
            // Body trace labels carry the iteration prefix via a child context
            // is overkill; prefix is applied by temporarily swapping labels
            // through TracePrefix on a cloned state view.
            SegmentOutcome outcome = await RunLoopBodyAsync(
                state, eachEdge.To, itemRecord, stopAt, bodyPath, prefix);
            bool itemFailed = outcome.Failed || (state.Result.Failed && !failedBefore) ||
                              state.Result.Rejected;
            string? itemError = state.Result.ErrorMessage ?? state.Result.RejectMessage;
            if (itemFailed)
            {
                state.Result.Failed = failedBefore;
                state.Result.Rejected = false;
                state.Result.HasErrors = true;
                if (!continueOnError)
                {
                    string msg = $"Vòng lặp dừng ở mục {i + 1}/{items.Count}: {itemError}";
                    state.Trace(node, msg, false, "error", 0, itemError, record);
                    record["loopCount"] = (decimal)completed;
                    record[resultFact] = JsonSerializer.Serialize(collected);
                    return (false, msg);
                }
            }
            else completed++;

            // Accumulator merge-back (item/index stay loop-local).
            foreach ((string key, object? value) in itemRecord)
                if (!key.Equals(itemFact, StringComparison.OrdinalIgnoreCase) &&
                    !key.Equals(indexFact, StringComparison.OrdinalIgnoreCase) &&
                    !key.StartsWith(itemFact + "_", StringComparison.OrdinalIgnoreCase))
                    record[key] = value;
            if (collectFact.Length > 0)
                collected.Add(NormalizeFactValue(
                    itemRecord.TryGetValue(collectFact, out object? cv) ? cv : null));
        }

        record["loopCount"] = (decimal)completed;
        record[resultFact] = JsonSerializer.Serialize(collected);
        string effect = items.Count == 0
            ? $"Danh sách '{sourceFact}' trống nên vòng lặp không chạy vòng nào."
            : $"Đã lặp {completed}/{items.Count} mục của '{sourceFact}'" +
              (truncated ? $" (danh sách dài hơn giới hạn {maxIterations} vòng nên chỉ chạy {maxIterations} mục đầu)" : "") +
              (collectFact.Length > 0
                  ? $"; gom '{collectFact}' vào '{resultFact}': {record[resultFact]}."
                  : ".");
        state.Trace(node, effect, true, "ran", 0, null, record);
        state.Result.Actions.Add(effect);
        return (true, null);
    }

    /// <summary>Run one loop-body segment with iteration-prefixed trace labels.</summary>
    private async Task<SegmentOutcome> RunLoopBodyAsync(
        FlowState state, string startId, Dictionary<string, object?> record,
        HashSet<string> stopAt, HashSet<string> path, string labelPrefix)
    {
        int traceBefore = state.Result.Trace.Count;
        SegmentOutcome outcome = await RunSegmentAsync(state, startId, record, stopAt, path);
        for (int i = traceBefore; i < state.Result.Trace.Count; i++)
        {
            WorkflowStepTrace t = state.Result.Trace[i];
            if (!t.Label.StartsWith(labelPrefix, StringComparison.Ordinal))
                state.Result.Trace[i] = t with { Label = labelPrefix + t.Label };
        }
        return outcome;
    }

    /// <summary>Parse a list fact: JSON array (string/JsonElement), a real
    /// list, or a comma-separated string. Scalars become a one-item list.</summary>
    public static List<object?> ParseListFact(object? source)
    {
        switch (source)
        {
            case null:
                return [];
            case JsonElement je when je.ValueKind == JsonValueKind.Array:
                return je.EnumerateArray().Select(e => NormalizeFactValue(e)).ToList();
            case System.Collections.IEnumerable list and not string:
                return list.Cast<object?>().Select(NormalizeFactValue).ToList();
            case string text:
            {
                string trimmed = text.Trim();
                if (trimmed.Length == 0) return [];
                if (trimmed.StartsWith('['))
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(trimmed);
                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                            return doc.RootElement.EnumerateArray()
                                .Select(e => (object?)e.Clone()).ToList();
                    }
                    catch (JsonException) { /* fall through to comma list */ }
                }
                return trimmed.Split(',', StringSplitOptions.TrimEntries |
                        StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => (object?)(decimal.TryParse(part,
                        System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out decimal d)
                        ? d : part))
                    .ToList();
            }
            default:
                return [NormalizeFactValue(source)];
        }
    }

    /// <summary>Set item fact; object items also flatten to item_&lt;field&gt;.</summary>
    private static void SetItemFacts(
        Dictionary<string, object?> record, string itemFact, object? item)
    {
        if (item is JsonElement je && je.ValueKind == JsonValueKind.Object)
        {
            record[itemFact] = je.GetRawText();
            foreach (JsonProperty prop in je.EnumerateObject())
                record[$"{itemFact}_{prop.Name}"] = NormalizeFactValue(prop.Value);
        }
        else record[itemFact] = NormalizeFactValue(item);
    }

    // ── Sub-workflow ────────────────────────────────────────────────────────

    /// <summary>
    /// Call another published workflow of the same tenant. Input mapping
    /// lines are childFact=parentFact (empty = copy all parent facts);
    /// output mapping lines are parentFact=childFact (empty = merge all
    /// child facts back). Cycle guard via call stack + depth cap, mirroring
    /// building-block SubFlowRuleAdapter/SubFlowCallStack.
    /// </summary>
    private async Task<(string Effect, bool Ok, string? Error, bool StopRun)> RunSubWorkflowAsync(
        FlowState state, WorkflowNode node, Dictionary<string, object?> record)
    {
        Context ctx = state.Ctx;
        bool continueOnError = string.Equals(
            GetString(node, "onChildError"), "continue", StringComparison.OrdinalIgnoreCase);
        string workflowRef = (GetString(node, "workflowId") ?? "").Trim();
        if (workflowRef.Length == 0)
        {
            string msg = $"Bước quy trình con '{node.Label}' chưa chọn quy trình sẽ gọi. " +
                         "Hãy xuất bản quy trình con trước rồi bấm vào bước này để chọn.";
            return (msg, false, msg, !continueOnError);
        }
        if (ctx.SubDepth >= MaxSubWorkflowDepth)
        {
            string msg = $"Quy trình con lồng nhau quá sâu (tối đa {MaxSubWorkflowDepth} cấp). " +
                         "Hãy kiểm tra các quy trình có gọi vòng lẫn nhau không.";
            return (msg, false, msg, !continueOnError);
        }

        var published = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == ctx.TenantId && w.Status == "published")
            .OrderByDescending(w => w.Version).ToListAsync(state.Ct);
        WorkflowDefinition? child = int.TryParse(workflowRef, out int childId)
            ? published.FirstOrDefault(w => w.Id == childId)
              ?? published.FirstOrDefault(w =>
                    string.Equals(w.Name, workflowRef, StringComparison.OrdinalIgnoreCase))
            : published.FirstOrDefault(w =>
                    string.Equals(w.Name, workflowRef, StringComparison.OrdinalIgnoreCase));
        if (child is null)
        {
            string msg = $"Không tìm thấy quy trình con đã xuất bản '{workflowRef}' trong shop này. " +
                         "Hãy xuất bản quy trình con rồi chọn lại trong bước này.";
            return (msg, false, msg, !continueOnError);
        }
        string childKey = $"{ctx.TenantId}:{child.Name}";
        if (ctx.CallStack.Contains(childKey, StringComparer.OrdinalIgnoreCase))
        {
            string msg = $"Quy trình con '{child.Name}' đang gọi vòng lại chính nó " +
                         $"({string.Join(" → ", ctx.CallStack.Append(child.Name))}) nên bị chặn. " +
                         "Hãy bỏ bước gọi vòng này.";
            return (msg, false, msg, !continueOnError);
        }
        WorkflowGraph? childGraph;
        try { childGraph = JsonSerializer.Deserialize<WorkflowGraph>(child.GraphJson, SeedData.JsonOptions); }
        catch (JsonException) { childGraph = null; }
        if (childGraph is null)
        {
            string msg = $"Quy trình con '{child.Name}' bị hỏng dữ liệu, không chạy được.";
            return (msg, false, msg, !continueOnError);
        }

        var inputMapping = ParseInputMapping(GetString(node, "inputMapping"));
        var childRecord = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (inputMapping.Count == 0)
            foreach ((string key, object? value) in record) childRecord[key] = value;
        else
            foreach ((string childFact, string parentFact) in inputMapping)
                childRecord[childFact] = record.TryGetValue(parentFact, out object? v) ? v : null;

        var childCtx = new Context
        {
            TenantId = ctx.TenantId,
            Entity = ctx.Entity,
            Operation = ctx.Operation,
            DryRun = ctx.DryRun,
            SubDepth = ctx.SubDepth + 1,
            CallStack = [.. ctx.CallStack, childKey],
            TracePrefix = $"{ctx.TracePrefix}↳ {child.Name} · ",
            OnStep = ctx.OnStep
        };
        GenericRunResult childResult = await RunGraphAsync(childGraph, childRecord, childCtx, state.Ct);
        // Nested trace: child steps appear inline, prefixed with child name.
        foreach (WorkflowStepTrace step in childResult.Trace)
            if (step.Status != "skipped")
                state.Result.Trace.Add(step with { NodeId = $"sub:{child.Id}:{step.NodeId}" });
        state.Result.Actions.AddRange(childResult.Actions);

        bool childFailed = childResult.Failed || childResult.Rejected;
        if (childFailed)
        {
            string msg = $"Quy trình con '{child.Name}' " +
                         (childResult.Rejected
                             ? $"từ chối dữ liệu: {childResult.RejectMessage}"
                             : $"chạy lỗi: {childResult.ErrorMessage}");
            return (msg, false, msg, !continueOnError);
        }

        var outputMapping = ParseInputMapping(GetString(node, "outputMapping"));
        var written = new List<string>();
        if (outputMapping.Count == 0)
        {
            foreach ((string key, object? value) in childResult.Record)
            {
                record[key] = value;
                written.Add(key);
            }
        }
        else
        {
            foreach ((string parentFact, string childFact) in outputMapping)
            {
                record[parentFact] = childResult.Record.TryGetValue(childFact, out object? v) ? v : null;
                written.Add(parentFact);
            }
        }
        record["subWorkflowName"] = child.Name;
        record["subWorkflowVersion"] = (decimal)child.Version;
        string effect = $"Đã chạy quy trình con '{child.Name}' (bản {child.Version})" +
                        (ctx.DryRun ? " ở chế độ chạy thử" : "") +
                        $"; kết quả lấy về: {string.Join(", ", written.Take(8))}" +
                        (written.Count > 8 ? ", …" : "") + ".";
        return (effect, true, null, false);
    }
}
