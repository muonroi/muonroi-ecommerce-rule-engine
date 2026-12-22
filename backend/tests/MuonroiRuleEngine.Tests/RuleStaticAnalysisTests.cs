using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Branch A — pre-publish static rule analysis: the analysis endpoints
/// explain conflicts/overlaps/unreachable rules/gaps/duplicates in plain
/// Vietnamese; publishing is blocked ONLY by a severe conflict (same
/// conditions, different results), never by warnings, and drafts are
/// never blocked.
/// </summary>
public sealed class RuleStaticAnalysisTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<(string Token, string TenantId)> GuestAsync()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        JsonElement guest = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (guest.GetProperty("token").GetString()!,
                guest.GetProperty("user").GetProperty("tenantId").GetString()!);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(
        string token, HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        HttpResponseMessage res = await _client.SendAsync(req);
        JsonElement json = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (res.StatusCode, json);
    }

    private static object Table(object hitPolicy, params (string Input, string Output)[] rows) => new
    {
        id = "bang-test",
        name = "Bảng test",
        hitPolicy,
        inputColumns = new[]
        {
            new { id = "in1", name = "subtotal", label = "Giá trị đơn", dataType = "number" }
        },
        outputColumns = new[]
        {
            new { id = "out1", name = "discount", label = "Giảm", dataType = "number" }
        },
        rows = rows.Select((r, i) => new
        {
            id = $"r{i + 1}",
            order = i + 1,
            isEnabled = true,
            inputCells = new[] { new { columnId = "in1", expression = r.Input } },
            outputCells = new[] { new { columnId = "out1", expression = r.Output } }
        }).ToArray()
    };

    private static JsonElement[] Findings(JsonElement report) =>
        report.GetProperty("findings").EnumerateArray().ToArray();

    [Fact]
    public async Task DecisionTableAnalysis_ExplainsEveryFindingTypeInVietnamese()
    {
        (string token, string tenantId) = await GuestAsync();

        // Conflict: same condition, different outputs -> blocking.
        (HttpStatusCode status, JsonElement conflict) = await SendAsync(token, HttpMethod.Post,
            "/api/studio/rule-analysis/decision-table",
            new { tenantId, table = Table("First", (">= 500000", "10"), (">= 500000", "15")) });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(conflict.GetProperty("hasBlockingConflicts").GetBoolean());
        Assert.False(conflict.GetProperty("canPublish").GetBoolean());
        JsonElement f = Findings(conflict).Single(x =>
            x.GetProperty("code").GetString() == "CONFLICTING_OUTPUTS");
        Assert.True(f.GetProperty("blocking").GetBoolean());
        Assert.Contains("Cùng điều kiện", f.GetProperty("titleVi").GetString());
        Assert.Contains("Cách sửa", "Cách sửa: " + f.GetProperty("suggestionVi").GetString());
        Assert.DoesNotContain("CONFLICTING", f.GetProperty("messageVi").GetString());

        // Gap + unreachable + duplicate + unsatisfiable in one table.
        (_, JsonElement mixed) = await SendAsync(token, HttpMethod.Post,
            "/api/studio/rule-analysis/decision-table",
            new
            {
                tenantId,
                table = Table("First",
                    ("[0..500000)", "5"),
                    ("[1000000..2000000]", "10"),
                    ("[1000000..2000000]", "10"),
                    ("[3000000..100]", "99"))
            });
        string[] codes = Findings(mixed).Select(x => x.GetProperty("code").GetString()!).ToArray();
        Assert.Contains("NUMERIC_GAP", codes);
        Assert.Contains("DUPLICATE_ROW", codes);
        Assert.Contains("UNSATISFIABLE_CONDITION", codes);
        JsonElement gap = Findings(mixed).Single(x =>
            x.GetProperty("code").GetString() == "NUMERIC_GAP");
        Assert.Contains("500.000đ", gap.GetProperty("messageVi").GetString());
        Assert.Contains("1.000.000đ", gap.GetProperty("messageVi").GetString());
        Assert.False(mixed.GetProperty("hasBlockingConflicts").GetBoolean());
        Assert.True(mixed.GetProperty("canPublish").GetBoolean());

        // Shadowed row: never runs.
        (_, JsonElement shadowed) = await SendAsync(token, HttpMethod.Post,
            "/api/studio/rule-analysis/decision-table",
            new { tenantId, table = Table("First", (">= 100000", "5"), (">= 500000", "10")) });
        JsonElement unreachable = Findings(shadowed).Single(x =>
            x.GetProperty("code").GetString() == "UNREACHABLE_RULE");
        Assert.Contains("không bao giờ", unreachable.GetProperty("titleVi").GetString());
    }

    [Fact]
    public async Task Publish_BlockedOnlyBySevereConflict_DraftAndWarningsPass()
    {
        (string token, string tenantId) = await GuestAsync();
        string tableId = "bang-xung-dot-" + Guid.NewGuid().ToString("N")[..8];

        (HttpStatusCode putStatus, _) = await SendAsync(token, HttpMethod.Put,
            $"/api/decision-tables/{tableId}?tenantId={tenantId}",
            Table(0, (">= 500000", "10"), (">= 500000", "15")));
        Assert.Equal(HttpStatusCode.OK, putStatus);

        object Graph() => new
        {
            workflow = "ecommerce-pricing",
            nodes = new[]
            {
                new
                {
                    id = "dt", type = "decisionTable", label = "Bảng giảm giá",
                    order = 1, x = 0, y = 0,
                    config = new { tableId }
                }
            },
            edges = Array.Empty<object>(),
            metadata = new Dictionary<string, string>()
        };

        string name = "Quy trình xung đột " + Guid.NewGuid().ToString("N")[..8];
        // Draft: never blocked, findings ride along in the response.
        (HttpStatusCode draftStatus, JsonElement draft) = await SendAsync(token, HttpMethod.Post,
            "/api/studio/workflows",
            new { tenantId, name, status = "draft", graph = Graph() });
        Assert.Equal(HttpStatusCode.Created, draftStatus);
        Assert.True(draft.GetProperty("staticAnalysis")
            .GetProperty("hasBlockingConflicts").GetBoolean());

        // Publish: severe conflict blocks with a Vietnamese explanation.
        (HttpStatusCode publishStatus, JsonElement blocked) = await SendAsync(token, HttpMethod.Post,
            "/api/studio/workflows",
            new { tenantId, name, status = "published", graph = Graph() });
        Assert.Equal(HttpStatusCode.BadRequest, publishStatus);
        Assert.Equal("static-analysis-conflict", blocked.GetProperty("code").GetString());
        Assert.Contains("xung đột nghiêm trọng", blocked.GetProperty("error").GetString());
    }

    [Fact]
    public async Task WorkflowAnalysis_SeedTableWarnsButCanPublish()
    {
        (string token, string tenantId) = await GuestAsync();
        (HttpStatusCode status, JsonElement report) = await SendAsync(token, HttpMethod.Post,
            "/api/studio/rule-analysis/workflow",
            new
            {
                tenantId,
                graph = new
                {
                    workflow = "ecommerce-pricing",
                    nodes = new[]
                    {
                        new
                        {
                            id = "dt", type = "decisionTable", label = "Bảng quyết định",
                            order = 1, x = 0, y = 0,
                            config = new { tableId = "discount-pricing" }
                        }
                    },
                    edges = Array.Empty<object>(),
                    metadata = new Dictionary<string, string>()
                }
            });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(report.GetProperty("canPublish").GetBoolean());
        Assert.All(Findings(report), f =>
            Assert.False(f.GetProperty("blocking").GetBoolean()));
    }

    [Fact]
    public async Task PromotionWizard_DuplicateAutoPromotionWarnsButPublishes()
    {
        (string token, string tenantId) = await GuestAsync();
        string suffix = Guid.NewGuid().ToString("N")[..8];

        (HttpStatusCode firstStatus, _) = await SendAsync(token, HttpMethod.Post,
            "/api/studio/promotion-wizard/save",
            new
            {
                tenantId, name = "KM gốc " + suffix, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "published"
            });
        Assert.Equal(HttpStatusCode.Created, firstStatus);

        // Same threshold + same discount under a new name: duplicate warning.
        (HttpStatusCode analysisStatus, JsonElement report) = await SendAsync(
            token, HttpMethod.Post, "/api/studio/rule-analysis/promotion-wizard",
            new
            {
                tenantId, name = "KM trùng " + suffix, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "published"
            });
        Assert.Equal(HttpStatusCode.OK, analysisStatus);
        Assert.True(report.GetProperty("canPublish").GetBoolean());
        JsonElement duplicate = Findings(report).Single(x =>
            x.GetProperty("code").GetString() == "DUPLICATE_ROW");
        Assert.Equal("warning", duplicate.GetProperty("severity").GetString());
        Assert.Contains("trùng", duplicate.GetProperty("titleVi").GetString());

        // Warning does not block the publish itself.
        (HttpStatusCode publishStatus, JsonElement saved) = await SendAsync(
            token, HttpMethod.Post, "/api/studio/promotion-wizard/save",
            new
            {
                tenantId, name = "KM trùng " + suffix, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "published"
            });
        Assert.Equal(HttpStatusCode.Created, publishStatus);
        Assert.Contains(Findings(saved.GetProperty("staticAnalysis")),
            x => x.GetProperty("code").GetString() == "DUPLICATE_ROW");
    }
}
