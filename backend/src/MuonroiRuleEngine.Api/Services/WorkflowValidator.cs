using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Shared graph validation for Studio save/simulate, the Agent API and the
/// AI builder repair loop. Errors block save/publish/run; warnings guide the
/// user (no trigger, disconnected node, condition missing a branch).
/// Messages are plain Vietnamese and point at the exact node + field.
/// </summary>
public static class WorkflowValidator
{
    public sealed record Issue(string Code, string Message, string? NodeId, string? Field = null);

    public sealed record Report(List<Issue> Errors, List<Issue> Warnings)
    {
        public bool Valid => Errors.Count == 0;
    }

    public static Report Validate(WorkflowGraph graph, bool allowPrivateTargets = false)
    {
        var errors = new List<Issue>();
        var warnings = new List<Issue>();
        var nodes = graph.Nodes ?? [];
        if (nodes.Count == 0)
        {
            errors.Add(new("empty-graph", "Quy trình chưa có bước nào. Hãy kéo thả ít nhất một bước vào canvas.", null));
            return new Report(errors, warnings);
        }

        foreach (WorkflowNode n in nodes)
        {
            NodeCatalog.NodeDef? def = NodeCatalog.Find(n.Type);
            if (def is null)
            {
                errors.Add(new("unknown-type",
                    $"Bước '{n.Label}' có loại không hỗ trợ: {n.Type}.", n.Id, "type"));
                continue;
            }
            foreach (NodeCatalog.ConfigField field in def.Config.Where(f => f.Required))
            {
                string? value = DynamicWorkflowEngine.GetString(n, field.Key);
                if (string.IsNullOrWhiteSpace(value))
                    errors.Add(new("missing-config",
                        $"Bước '{n.Label}' chưa điền '{field.Key}' ({field.Description}). " +
                        "Hãy bấm vào bước và bổ sung.", n.Id, field.Key));
            }
        }
        foreach (var dup in nodes.GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1))
            errors.Add(new("duplicate-id", $"Có hai bước trùng mã '{dup.Key}'.", dup.Key, "id"));

        foreach (WorkflowNode n in nodes.Where(n => n.Type == "http-request"))
        {
            string? url = DynamicWorkflowEngine.GetString(n, "url");
            if (!string.IsNullOrWhiteSpace(url) && !url.Contains("{{") &&
                (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https")))
                errors.Add(new("http-url-invalid",
                    $"Bước '{n.Label}' có URL không hợp lệ — cần bắt đầu bằng http:// hoặc https://.",
                    n.Id, "url"));
            else if (!allowPrivateTargets && !string.IsNullOrWhiteSpace(url) &&
                     Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) &&
                     (parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                      parsed.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
                      (System.Net.IPAddress.TryParse(parsed.Host.Trim('[', ']'), out var ip) &&
                       !HttpNodeExecutor.IsPublicAddress(ip))))
                errors.Add(new("http-url-blocked",
                    $"Bước '{n.Label}' trỏ tới địa chỉ nội bộ '{parsed.Host}' nên bị chặn (bảo vệ SSRF). " +
                    "Hãy dùng URL công khai.", n.Id, "url"));
        }
        foreach (WorkflowNode n in nodes.Where(n => n.Type == "webhook-trigger"))
        {
            string? source = DynamicWorkflowEngine.GetString(n, "triggerSource");
            if (!string.IsNullOrWhiteSpace(source) &&
                source.Trim().ToLowerInvariant() is not ("data" or "webhook" or "both"))
                errors.Add(new("trigger-source-invalid",
                    $"Bước '{n.Label}' có nguồn kích hoạt chưa đúng. Hãy chọn: khi có đơn mới " +
                    "trong Dữ liệu, khi hệ thống khác gửi webhook, hoặc cả hai.",
                    n.Id, "triggerSource"));
            string? dataEntity = DynamicWorkflowEngine.GetString(n, "dataEntity");
            if (!string.IsNullOrWhiteSpace(dataEntity) &&
                dataEntity.Trim().ToLowerInvariant() is not ("orders" or "products" or "customers"))
                errors.Add(new("trigger-data-entity-invalid",
                    $"Bước '{n.Label}' có loại dữ liệu kích hoạt chưa đúng. " +
                    "Hãy chọn Đơn hàng, Sản phẩm hoặc Khách hàng.",
                    n.Id, "dataEntity"));
        }
        foreach (WorkflowNode n in nodes.Where(n => n.Type == "schedule-trigger"))
        {
            string? cron = DynamicWorkflowEngine.GetString(n, "cron");
            if (!string.IsNullOrWhiteSpace(cron) &&
                !CronSchedule.TryParse(cron, out _, out string? cronError))
                errors.Add(new("schedule-invalid",
                    $"Bước '{n.Label}' có lịch chạy chưa đúng: {cronError}", n.Id, "cron"));
        }

        // Cycle check (Kahn)
        var ids = nodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var indegree = nodes.GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, _ => 0, StringComparer.OrdinalIgnoreCase);
        var outgoing = indegree.Keys.ToDictionary(id => id, _ => new List<WorkflowEdge>(),
            StringComparer.OrdinalIgnoreCase);
        var loopIds = nodes.Where(n => n.Type == "loop").Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowEdge e in (graph.Edges ?? []).Where(e => ids.Contains(e.From) && ids.Contains(e.To)))
        {
            outgoing[e.From].Add(e);
            // An edge back into a loop node ends the loop body — not a cycle.
            if (!loopIds.Contains(e.To)) indegree[e.To]++;
        }
        var queue = new Queue<string>(indegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        int seen = 0;
        var indegCopy = new Dictionary<string, int>(indegree, StringComparer.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            seen++;
            foreach (WorkflowEdge e in outgoing[queue.Dequeue()])
                if (--indegCopy[e.To] == 0) queue.Enqueue(e.To);
        }
        if (seen < indegree.Count)
            errors.Add(new("cycle", "Quy trình có vòng lặp — hãy xoá một đường nối để phá vòng.", null));

        // Warnings: trigger presence, disconnected nodes, branch completeness.
        WorkflowNode? start = nodes.FirstOrDefault(n => NodeCatalog.TriggerTypes.Contains(n.Type));
        if (start is null)
            warnings.Add(new("no-trigger",
                "Quy trình chưa có bước bắt đầu (webhook / lịch / dữ liệu thay đổi / chạy tay). " +
                "Hãy kéo một bước trong nhóm “Bắt đầu” vào đầu quy trình.", null));
        else if (nodes.Count > 1)
        {
            var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start.Id };
            var bfs = new Queue<string>([start.Id]);
            while (bfs.Count > 0)
                foreach (WorkflowEdge e in outgoing[bfs.Dequeue()])
                    if (reachable.Add(e.To)) bfs.Enqueue(e.To);
            foreach (WorkflowNode n in nodes.Where(n => !reachable.Contains(n.Id)))
                warnings.Add(new("disconnected",
                    $"Bước '{n.Label}' chưa được nối vào quy trình nên chưa có tác dụng. " +
                    "Kéo nút ● của bước trước tới bước này để nối.", n.Id));
        }
        foreach (WorkflowNode n in nodes.Where(n => n.Type == "loop"))
        {
            var kinds = outgoing[n.Id].Select(e => e.Kind).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!kinds.Contains("each"))
                errors.Add(new("loop-body-missing",
                    $"Bước lặp '{n.Label}' chưa nối cổng “Mỗi mục” tới bước xử lý từng mục. " +
                    "Hãy kéo đường nối từ cổng Mỗi mục của bước lặp.", n.Id, "sourceFact"));
            if (!kinds.Contains("done"))
                warnings.Add(new("loop-done-missing",
                    $"Bước lặp '{n.Label}' chưa nối cổng “Xong vòng lặp” — quy trình sẽ kết thúc sau vòng lặp. " +
                    "Nối cổng Xong vòng lặp tới bước tiếp theo nếu còn bước sau.", n.Id));
            decimal? max = DynamicWorkflowEngine.GetDecimal(n, "maxIterations");
            if (max is < 1 or > DynamicWorkflowEngine.MaxLoopIterations)
                errors.Add(new("loop-max-invalid",
                    $"Bước lặp '{n.Label}' có số vòng tối đa chưa đúng — cần từ 1 đến " +
                    $"{DynamicWorkflowEngine.MaxLoopIterations}.", n.Id, "maxIterations"));
        }
        foreach (WorkflowNode n in nodes.Where(n => n.Type == "merge"))
        {
            int incoming = (graph.Edges ?? []).Count(e =>
                string.Equals(e.To, n.Id, StringComparison.OrdinalIgnoreCase));
            if (incoming < 2)
                warnings.Add(new("merge-single-input",
                    $"Bước gộp nhánh '{n.Label}' mới có {incoming} đường nối vào — " +
                    "nối ít nhất hai nhánh (song song hoặc Đúng/Sai) vào đây để gộp.", n.Id));
        }
        foreach (WorkflowNode n in nodes.Where(n => n.Type is "condition" or "segment"))
        {
            var kinds = outgoing[n.Id].Select(e => e.Kind).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!kinds.Contains("true") || !kinds.Contains("false"))
                warnings.Add(new("branch-incomplete",
                    $"Bước điều kiện '{n.Label}' chưa nối đủ hai nhánh Đúng và Sai. " +
                    "Nối thêm một đường và chọn loại nhánh ở cột cấu hình.", n.Id));
        }
        return new Report(errors, warnings);
    }
}
