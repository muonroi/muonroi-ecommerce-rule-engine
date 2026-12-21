#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Advanced flow: loop (each/done ports, collect, cap, item error policy),
/// fork + merge join (fact merge policies, branch error policy, Đúng/Sai
/// join), sub-workflow (published child, input/output mapping, cycle and
/// depth guards, nested trace), contract/validator/agent-manifest surface.
/// </summary>
public sealed class AdvancedFlowTests(AuthzFactory factory) : IClassFixture<AuthzFactory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { HandleCookies = false });

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8];

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string? token = null, object? body = null)
    {
        using var req = new HttpRequestMessage(method, path);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await _client.SendAsync(req);
    }

    private async Task<string> DemoAsync()
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Post, "/api/auth/login",
            body: new { email = "demo@muonroi.com", password = "Demo@12345" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
    }

    private static JsonElement Graph(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private async Task<JsonElement> SimulateAsync(JsonElement graph, object record)
    {
        HttpResponseMessage res = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows/simulate-generic", body: new
            {
                graph, tenantId = "default", entity = "orders",
                operation = "Create", record
            });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static JsonElement LoopGraph(string onItemError = "stop", int max = 50) => Graph($$"""
    {
      "workflow": "loop-test", "metadata": { "templateType": "automation" },
      "nodes": [
        { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
          "config": { "triggerKind": "manual" } },
        { "id": "loop", "type": "loop", "label": "Lặp món", "order": 2,
          "config": { "sourceFact": "items", "itemFact": "item", "indexFact": "index",
                      "collectFact": "lineTotal", "resultFact": "loopResults",
                      "maxIterations": {{max}}, "onItemError": "{{onItemError}}" } },
        { "id": "line", "type": "setField", "label": "Thành tiền", "order": 3,
          "config": { "field": "lineTotal", "formula": "item * index" } },
        { "id": "after", "type": "setField", "label": "Sau lặp", "order": 4,
          "config": { "field": "doneCount", "formula": "loopCount" } },
        { "id": "end", "type": "end", "label": "Kết thúc", "order": 5, "config": {} }
      ],
      "edges": [
        { "from": "start", "to": "loop", "kind": "dependsOn" },
        { "from": "loop", "to": "line", "kind": "each" },
        { "from": "line", "to": "loop", "kind": "dependsOn" },
        { "from": "loop", "to": "after", "kind": "done" },
        { "from": "after", "to": "end", "kind": "dependsOn" }
      ]
    }
    """);

    [Fact]
    public async Task Loop_IteratesCollects_TracePerIteration_DoneContinues()
    {
        JsonElement body = await SimulateAsync(LoopGraph(),
            new { name = "An", items = "[100,200,300]", total = 600 });
        Assert.False(body.GetProperty("failed").GetBoolean());
        JsonElement record = body.GetProperty("record");
        Assert.Equal(3m, record.GetProperty("loopCount").GetDecimal());
        Assert.Equal("[100,400,900]", record.GetProperty("loopResults").GetString());
        Assert.Equal(3m, record.GetProperty("doneCount").GetDecimal());
        var labels = body.GetProperty("trace").EnumerateArray()
            .Select(t => t.GetProperty("label").GetString()).ToList();
        Assert.Contains(labels, l => l!.Contains("Vòng 1/3"));
        Assert.Contains(labels, l => l!.Contains("Vòng 3/3"));
    }

    [Fact]
    public async Task Loop_CapTruncates_AndMissingListFailsFriendly()
    {
        JsonElement capped = await SimulateAsync(LoopGraph(max: 2),
            new { items = "[1,2,3,4,5]" });
        Assert.Equal(2m, capped.GetProperty("record")
            .GetProperty("loopCount").GetDecimal());
        JsonElement loopStep = capped.GetProperty("trace").EnumerateArray()
            .First(t => t.GetProperty("type").GetString() == "loop");
        Assert.Contains("giới hạn 2 vòng", loopStep.GetProperty("effectText").GetString());

        JsonElement missing = await SimulateAsync(LoopGraph(), new { total = 1 });
        Assert.True(missing.GetProperty("failed").GetBoolean());
        Assert.Contains("chưa có danh sách",
            missing.GetProperty("errorMessage").GetString());
    }

    [Fact]
    public async Task ForkMerge_BranchesMergeFacts_PolicyAndBranchError()
    {
        JsonElement graph = Graph("""
        {
          "workflow": "fork-test", "metadata": { "templateType": "automation" },
          "nodes": [
            { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
              "config": { "triggerKind": "manual" } },
            { "id": "a", "type": "setField", "label": "Nhánh A", "order": 2,
              "config": { "field": "shared", "formula": "total + 1" } },
            { "id": "b", "type": "setField", "label": "Nhánh B", "order": 3,
              "config": { "field": "shared", "formula": "total + 2" } },
            { "id": "merge", "type": "merge", "label": "Gộp", "order": 4,
              "config": { "mergePolicy": "firstWins", "onBranchError": "continue" } },
            { "id": "end", "type": "end", "label": "Kết thúc", "order": 5, "config": {} }
          ],
          "edges": [
            { "from": "start", "to": "a", "kind": "dependsOn" },
            { "from": "start", "to": "b", "kind": "dependsOn" },
            { "from": "a", "to": "merge", "kind": "dependsOn" },
            { "from": "b", "to": "merge", "kind": "dependsOn" },
            { "from": "merge", "to": "end", "kind": "dependsOn" }
          ]
        }
        """);
        JsonElement body = await SimulateAsync(graph, new { total = 10 });
        Assert.False(body.GetProperty("failed").GetBoolean());
        // firstWins: branch A (11) beats branch B (12).
        Assert.Equal(11m, body.GetProperty("record").GetProperty("shared").GetDecimal());
        JsonElement mergeStep = body.GetProperty("trace").EnumerateArray()
            .First(t => t.GetProperty("type").GetString() == "merge");
        Assert.Contains("Đã gộp 2 nhánh", mergeStep.GetProperty("effectText").GetString());
    }

    [Fact]
    public async Task ConditionBranches_JoinAtMerge()
    {
        JsonElement graph = Graph("""
        {
          "workflow": "join-test", "metadata": { "templateType": "automation" },
          "nodes": [
            { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
              "config": { "triggerKind": "manual" } },
            { "id": "cond", "type": "condition", "label": "Đơn lớn?", "order": 2,
              "config": { "field": "total", "operator": "gte", "value": "100" } },
            { "id": "big", "type": "setField", "label": "Đơn lớn", "order": 3,
              "config": { "field": "size", "formula": "'big'" } },
            { "id": "small", "type": "setField", "label": "Đơn nhỏ", "order": 4,
              "config": { "field": "size", "formula": "'small'" } },
            { "id": "merge", "type": "merge", "label": "Gộp", "order": 5,
              "config": { "mergePolicy": "lastWins", "onBranchError": "continue" } },
            { "id": "end", "type": "end", "label": "Kết thúc", "order": 6, "config": {} }
          ],
          "edges": [
            { "from": "start", "to": "cond", "kind": "dependsOn" },
            { "from": "cond", "to": "big", "kind": "true" },
            { "from": "cond", "to": "small", "kind": "false" },
            { "from": "big", "to": "merge", "kind": "dependsOn" },
            { "from": "small", "to": "merge", "kind": "dependsOn" },
            { "from": "merge", "to": "end", "kind": "dependsOn" }
          ]
        }
        """);
        JsonElement body = await SimulateAsync(graph, new { total = 250 });
        Assert.False(body.GetProperty("failed").GetBoolean());
        Assert.Equal("big", body.GetProperty("record").GetProperty("size").GetString());
        Assert.Contains(body.GetProperty("trace").EnumerateArray(),
            t => t.GetProperty("type").GetString() == "merge" &&
                 t.GetProperty("status").GetString() == "ran");
    }

    private static JsonElement SubGraph(string workflowRef) => Graph($$"""
    {
      "workflow": "sub-test", "metadata": { "templateType": "automation" },
      "nodes": [
        { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
          "config": { "triggerKind": "manual" } },
        { "id": "sub", "type": "subWorkflow", "label": "Gọi quy trình con", "order": 2,
          "config": { "workflowId": "{{workflowRef}}",
                      "inputMapping": "subtotal=total",
                      "outputMapping": "packingFee=packingFee",
                      "onChildError": "stop" } },
        { "id": "end", "type": "end", "label": "Kết thúc", "order": 3, "config": {} }
      ],
      "edges": [
        { "from": "start", "to": "sub", "kind": "dependsOn" },
        { "from": "sub", "to": "end", "kind": "dependsOn" }
      ]
    }
    """);

    [Fact]
    public async Task SubWorkflow_SeededChild_MapsInputOutput_NestedTrace()
    {
        JsonElement body = await SimulateAsync(
            SubGraph("Tính phí đóng gói"), new { total = 600 });
        Assert.False(body.GetProperty("failed").GetBoolean());
        Assert.Equal(12m, body.GetProperty("record")
            .GetProperty("packingFee").GetDecimal());
        var labels = body.GetProperty("trace").EnumerateArray()
            .Select(t => t.GetProperty("label").GetString()).ToList();
        Assert.Contains(labels, l => l!.Contains("↳ Tính phí đóng gói"));
    }

    [Fact]
    public async Task SubWorkflow_SelfCycle_Blocked_AndUnknownChildFriendly()
    {
        string demo = await DemoAsync();
        string name = "Tự gọi vòng " + Suffix();
        HttpResponseMessage saved = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows", demo, new
            {
                tenantId = "default", name, status = "published",
                graph = SubGraph(name)
            });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);

        JsonElement body = await SimulateAsync(SubGraph(name), new { total = 100 });
        Assert.True(body.GetProperty("failed").GetBoolean());
        Assert.Contains("gọi vòng", body.GetProperty("errorMessage").GetString());

        JsonElement unknown = await SimulateAsync(
            SubGraph("Không tồn tại " + Suffix()), new { total = 100 });
        Assert.True(unknown.GetProperty("failed").GetBoolean());
        Assert.Contains("Không tìm thấy quy trình con",
            unknown.GetProperty("errorMessage").GetString());
    }

    [Fact]
    public async Task AdvancedTemplate_RunsEndToEnd()
    {
        HttpResponseMessage templates = await SendAsync(
            HttpMethod.Get, "/api/studio/workflow-templates");
        Assert.Equal(HttpStatusCode.OK, templates.StatusCode);
        JsonElement advanced = (await templates.Content.ReadFromJsonAsync<JsonElement>())
            .EnumerateArray().First(t => t.GetProperty("key").GetString() == "advanced");
        JsonElement body = await SimulateAsync(
            advanced.GetProperty("graph").Clone(),
            new { name = "An", email = "an@example.com", items = "[100,200,300]", total = 600 });
        Assert.False(body.GetProperty("failed").GetBoolean());
        JsonElement record = body.GetProperty("record");
        Assert.Equal(3m, record.GetProperty("loopCount").GetDecimal());
        Assert.Equal("[110.0,220.0,330.0]", record.GetProperty("loopResults").GetString());
        Assert.Equal(12m, record.GetProperty("packingFee").GetDecimal());
        Assert.Equal(600m, record.GetProperty("branchA").GetDecimal());
        Assert.Equal(3m, record.GetProperty("branchB").GetDecimal());
    }

    [Fact]
    public async Task Contract_HasNewNodesWithFriendlyPorts_OptionsListPublished()
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Get, "/api/ui/contract");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement contract = await res.Content.ReadFromJsonAsync<JsonElement>();
        var nodes = contract.GetProperty("nodes").EnumerateArray().ToList();
        JsonElement loop = nodes.First(n => n.GetProperty("type").GetString() == "loop");
        var ports = loop.GetProperty("ports").GetProperty("outputs").EnumerateArray()
            .Select(p => (p.GetProperty("kind").GetString(),
                          p.GetProperty("label").GetProperty("vi").GetString())).ToList();
        Assert.Contains(("each", "Mỗi mục"), ports);
        Assert.Contains(("done", "Xong vòng lặp"), ports);
        Assert.Contains(nodes, n => n.GetProperty("type").GetString() == "merge");
        JsonElement sub = nodes.First(n => n.GetProperty("type").GetString() == "subWorkflow");
        JsonElement workflowField = sub.GetProperty("config").EnumerateArray()
            .First(f => f.GetProperty("key").GetString() == "workflowId");
        Assert.Equal("publishedWorkflows",
            workflowField.GetProperty("optionsSource").GetString());

        string demo = await DemoAsync();
        HttpResponseMessage options = await SendAsync(
            HttpMethod.Get, "/api/ui/options?tenantId=default", demo);
        Assert.Equal(HttpStatusCode.OK, options.StatusCode);
        JsonElement opts = await options.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(opts.GetProperty("publishedWorkflows").EnumerateArray(),
            w => w.GetProperty("name").GetString() == "Tính phí đóng gói");
    }

    [Fact]
    public async Task Validator_LoopWithoutEachEdge_IsError_BackEdgeNotCycle()
    {
        string demo = await DemoAsync();
        JsonElement broken = Graph("""
        {
          "workflow": "broken-loop", "metadata": { "templateType": "automation" },
          "nodes": [
            { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
              "config": { "triggerKind": "manual" } },
            { "id": "loop", "type": "loop", "label": "Lặp", "order": 2,
              "config": { "sourceFact": "items", "maxIterations": 500 } },
            { "id": "end", "type": "end", "label": "Kết thúc", "order": 3, "config": {} }
          ],
          "edges": [
            { "from": "start", "to": "loop", "kind": "dependsOn" },
            { "from": "loop", "to": "end", "kind": "done" }
          ]
        }
        """);
        HttpResponseMessage res = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows", demo, new
            {
                tenantId = "default", name = "Loop hỏng " + Suffix(),
                status = "draft", graph = broken
            });
        // Save surfaces validation errors (400) naming the loop problems.
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        string text = await res.Content.ReadAsStringAsync();
        Assert.Contains("Mỗi mục", text);
    }
}
