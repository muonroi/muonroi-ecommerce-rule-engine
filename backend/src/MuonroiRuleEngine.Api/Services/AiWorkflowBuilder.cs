using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// In-Studio "Mô tả bằng lời — AI dựng giúp": turns a plain-Vietnamese prompt
/// into a draft workflow graph via an OpenAI-compatible chat API.
/// Env/config: AI_API_KEY (required to enable), AI_BASE_URL
/// (default https://api.openai.com/v1; Meta Model API https://api.meta.ai/v1
/// also works), AI_MODEL (default gpt-4o-mini).
/// The model output is parsed and validated server-side; on validation
/// errors one repair round-trip feeds the errors back. The result is ALWAYS
/// an unsaved draft for human review — never auto-published.
/// </summary>
public sealed class AiWorkflowBuilder(IHttpClientFactory factory, IConfiguration configuration)
{
    public const string ClientName = "ai-workflow-builder";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
    private string? ApiKey => configuration["AI_API_KEY"];
    private string BaseUrl => (configuration["AI_BASE_URL"] ?? "https://api.openai.com/v1").TrimEnd('/');
    private string Model => configuration["AI_MODEL"] ?? "gpt-4o-mini";

    public sealed record BuildResult(
        bool Configured, bool Success, string? Name, string? Description,
        string? Explanation, WorkflowGraph? Graph,
        List<WorkflowValidator.Issue> Errors, List<WorkflowValidator.Issue> Warnings,
        string? Error);

    public async Task<BuildResult> BuildAsync(string prompt, CancellationToken ct)
    {
        if (!IsConfigured)
            return new(false, false, null, null, null, null, [], [],
                "Chưa bật AI trong app: admin cần đặt biến môi trường AI_API_KEY trên máy chủ.");
        if (string.IsNullOrWhiteSpace(prompt))
            return new(true, false, null, null, null, null, [], [],
                "Hãy mô tả workflow bạn muốn bằng một hai câu tiếng Việt.");

        string system = SystemPrompt();
        string? content = await ChatAsync(system,
            $"Mô tả của người dùng: {prompt.Trim()}", ct);
        if (content is null)
            return new(true, false, null, null, null, null, [], [],
                "Không gọi được dịch vụ AI. Kiểm tra AI_API_KEY / AI_BASE_URL / AI_MODEL rồi thử lại.");

        (ParsedDraft? draft, string? parseError) = ParseDraft(content);
        if (draft is null)
        {
            // One repair round-trip for malformed JSON.
            content = await ChatAsync(system,
                $"Mô tả của người dùng: {prompt.Trim()}\n\n" +
                $"Lần trả lời trước không phải JSON hợp lệ ({parseError}). " +
                "Hãy trả lời lại CHỈ bằng một object JSON đúng định dạng đã yêu cầu.", ct);
            (draft, parseError) = content is null ? (null, "AI không phản hồi") : ParseDraft(content);
            if (draft is null)
                return new(true, false, null, null, null, null, [], [],
                    $"AI trả về nội dung không đọc được ({parseError}). Hãy thử mô tả ngắn gọn hơn.");
        }

        WorkflowValidator.Report report = WorkflowValidator.Validate(draft.Graph);
        if (!report.Valid)
        {
            string errorList = string.Join("\n", report.Errors.Select(e =>
                $"- [{e.Code}] node={e.NodeId} field={e.Field}: {e.Message}"));
            string? repaired = await ChatAsync(system,
                $"Mô tả của người dùng: {prompt.Trim()}\n\n" +
                $"Graph bạn vừa tạo:\n{JsonSerializer.Serialize(draft.Graph, SeedDataJson)}\n\n" +
                $"Graph này có lỗi:\n{errorList}\n\n" +
                "Hãy sửa và trả lời lại CHỈ bằng một object JSON đúng định dạng.", ct);
            if (repaired is not null && ParseDraft(repaired).Draft is { } fixedDraft)
            {
                draft = fixedDraft;
                report = WorkflowValidator.Validate(draft.Graph);
            }
        }

        return new(true, report.Valid, draft.Name, draft.Description, draft.Explanation,
            draft.Graph, report.Errors, report.Warnings,
            report.Valid ? null : "AI dựng xong nhưng còn lỗi cần sửa tay trên canvas (xem danh sách lỗi).");
    }

    private static readonly JsonSerializerOptions SeedDataJson = Data.SeedData.JsonOptions;

    private sealed record ParsedDraft(
        string Name, string? Description, string? Explanation, WorkflowGraph Graph);

    private static (ParsedDraft? Draft, string? Error) ParseDraft(string content)
    {
        string json = content.Trim();
        if (json.StartsWith("```"))
        {
            int firstNewline = json.IndexOf('\n');
            int lastFence = json.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline >= 0 && lastFence > firstNewline)
                json = json[(firstNewline + 1)..lastFence].Trim();
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement graphElement = root.TryGetProperty("graph", out JsonElement g) ? g : root;
            WorkflowGraph? graph = JsonSerializer.Deserialize<WorkflowGraph>(
                graphElement.GetRawText(), SeedDataJson);
            if (graph is null || graph.Nodes.Count == 0)
                return (null, "graph trống");
            string name = root.TryGetProperty("name", out JsonElement n) &&
                          n.ValueKind == JsonValueKind.String
                ? n.GetString()! : "Workflow AI dựng";
            string? description = root.TryGetProperty("description", out JsonElement d) &&
                                  d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            string? explanation = root.TryGetProperty("explanation", out JsonElement e) &&
                                  e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            graph.Metadata ??= new();
            graph.Metadata.TryAdd("templateType", "automation");
            return (new ParsedDraft(name, description, explanation, graph), null);
        }
        catch (JsonException ex)
        {
            return (null, ex.Message);
        }
    }

    private async Task<string?> ChatAsync(string system, string user, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/chat/completions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            var payload = new
            {
                model = Model,
                temperature = 0.2,
                messages = new object[]
                {
                    new { role = "system", content = system },
                    new { role = "user", content = user }
                }
            };
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            HttpClient client = factory.CreateClient(ClientName);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            string body = await response.Content.ReadAsStringAsync(timeout.Token);
            using JsonDocument doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("choices")[0]
                .GetProperty("message").GetProperty("content").GetString();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
                                       or OperationCanceledException or KeyNotFoundException
                                       or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static string SystemPrompt()
    {
        var catalog = NodeCatalog.All
            .Where(d => d.GroupVi != "Tính giá")
            .Select(d => new
            {
                type = d.Type,
                labelVi = d.LabelVi,
                descriptionVi = d.DescriptionVi,
                branchKinds = d.BranchKinds,
                config = d.Config.Select(f => new
                {
                    key = f.Key, type = f.Type, required = f.Required,
                    description = f.Description, @default = f.Default, example = f.Example
                })
            });
        return $$$"""
            Bạn là trợ lý dựng workflow kéo-thả cho người dùng Việt Nam không biết lập trình.
            Nhiệm vụ: biến mô tả bằng lời thành một workflow graph JSON hợp lệ.

            CHỈ trả lời bằng một object JSON duy nhất, không markdown, không giải thích ngoài JSON:
            {"name":"Tên workflow tiếng Việt","description":"Mô tả ngắn","explanation":"Giải thích từng bước bằng tiếng Việt đời thường, đánh số 1. 2. 3.","graph":{...}}

            Graph: {"workflow":"ten-khong-dau","metadata":{"templateType":"automation"},"nodes":[...],"edges":[...]}
            Node: {"id":"ma-ngan","type":"...","label":"Tên bước tiếng Việt","order":10,"x":40,"y":180,"config":{...}}
            Edge: {"from":"id1","to":"id2","kind":"dependsOn"} — sau node condition/segment dùng kind "true"/"false" cho hai nhánh.
            Bố cục: x tăng dần 40, 320, 600, 880, 1140 theo thứ tự chạy; y=180; nhánh true y=80, false y=300. order tăng dần 10,20,30...
            Luôn bắt đầu bằng một node trigger phù hợp (webhook-trigger / schedule-trigger / trigger) và kết thúc bằng node end.
            Tên fact chỉ gồm chữ/số/gạch dưới. HTTP chèn dữ liệu bằng {{tenFact}}, bí mật bằng {{env:TEN_BIEN}} — không bịa khoá thật.
            schedule-trigger: config gồm scheduleKind, time, everyMinutes, weekday và cron 5 trường khớp nhau, timezone "Asia/Bangkok".
            Không dùng node type ngoài danh mục dưới đây. Điền đủ config bắt buộc (required).

            Danh mục node:
            {{{JsonSerializer.Serialize(catalog, SeedDataJson)}}}

            Ví dụ graph hợp lệ:
            {{{JsonSerializer.Serialize(StudioDefaults.AutomationTemplate(), SeedDataJson)}}}
            """;
    }
}
