#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P5 nhánh C (blind vòng 6, người khó tính 7,5/10):
///  1. Audit ghi đủ lưu nháp + xuất bản + bị chặn quota ở MỌI đường
///     lưu/tạo (Studio, wizard khuyến mãi, Agent API, nhân bản), hiện ở
///     trang Nhật ký với nhãn tiếng Việt và tìm được theo tên quy trình.
///     Trước P5 chỉ xuất bản Studio mới có dòng; chặn quota Studio không
///     kèm tên quy trình nên tìm theo tên không ra; Agent API bỏ qua cả
///     quota lẫn audit.
///  2. Nhãn trạng thái nhất quán: danh sách trả publishedVersion (bản đã
///     xuất bản còn đang chạy khi bản mới nhất là nháp) và số liệu Tổng
///     quan (workflowsPublished/workflowsDraft) đếm theo bản mới nhất —
///     khớp danh sách, không còn "4 đã xuất bản" trong khi toàn Nháp.
/// </summary>
public sealed class P5AuditStatusTests(P5AuditStatusTests.Factory factory)
    : IClassFixture<P5AuditStatusTests.Factory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new WebApplicationFactoryClientOptions { HandleCookies = false });

    public sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly string _dbPath =
            Path.Combine(Path.GetTempPath(), $"muonroi-p5c-{Guid.NewGuid():N}.db");
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
            builder.UseSetting("Schedule:Enabled", "false");
            builder.UseSetting("AgentApiKey", "test-agent-key-p5");
            builder.UseEnvironment("Development");
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { File.Delete(_dbPath); } catch { /* best effort */ }
        }
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(
        HttpMethod method, string url, object? body = null, string? token = null,
        string? agentKey = null, string? agentName = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (agentKey is not null) req.Headers.Add("X-Api-Key", agentKey);
        if (agentName is not null) req.Headers.Add("X-Agent-Name", agentName);
        HttpResponseMessage res = await _client.SendAsync(req);
        string raw = await res.Content.ReadAsStringAsync();
        JsonElement parsed = string.IsNullOrWhiteSpace(raw)
            ? default : JsonDocument.Parse(raw).RootElement.Clone();
        return (res.StatusCode, parsed);
    }

    private async Task<(string Token, string TenantId)> GuestAsync()
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        return (body.GetProperty("token").GetString()!,
            body.GetProperty("user").GetProperty("tenantId").GetString()!);
    }

    private async Task<JsonElement> CrudGraphAsync()
    {
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        return templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "crud")
            .GetProperty("graph").Clone();
    }

    private async Task<List<JsonElement>> AuditSearchAsync(string token, string q)
    {
        var (status, body) = await SendAsync(HttpMethod.Get,
            "/api/studio/logs?take=200&q=" + Uri.EscapeDataString(q), token: token);
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("entries").EnumerateArray()
            .Where(e => e.GetProperty("source").GetString() == "audit").ToList();
    }

    private static bool HasAction(List<JsonElement> entries, string action,
        string? messageContains = null, string? labelVi = null) =>
        entries.Any(e => e.GetProperty("action").GetString() == action &&
            (messageContains is null ||
             (e.GetProperty("message").GetString() ?? "")
                .Contains(messageContains, StringComparison.OrdinalIgnoreCase)) &&
            (labelVi is null ||
             e.GetProperty("actionLabelVi").GetString() == labelVi));

    [Fact]
    public async Task DraftPublishDraft_Audited_SearchableByName_LabelsConsistent()
    {
        var (token, tenantId) = await GuestAsync();
        JsonElement graph = await CrudGraphAsync();
        string name = "Quy trình P5 " + Guid.NewGuid().ToString("N")[..8];

        // Lưu nháp -> xuất bản -> lưu nháp tiếp (bản xuất bản vẫn chạy).
        foreach (string status in new[] { "draft", "published", "draft" })
        {
            var (st, _) = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
                new { tenantId, name, status, graph }, token);
            Assert.Equal(HttpStatusCode.Created, st);
        }

        // Nhật ký: tìm theo tên quy trình ra đủ lưu nháp + xuất bản,
        // nhãn tiếng Việt đúng.
        List<JsonElement> byName = await AuditSearchAsync(token, name);
        Assert.True(HasAction(byName, "workflow.save_draft", name, "Lưu nháp quy trình"),
            "thiếu dòng lưu nháp tìm theo tên");
        Assert.True(HasAction(byName, "workflow.publish", name, "Xuất bản quy trình"),
            "thiếu dòng xuất bản tìm theo tên");
        // Tìm theo nhãn tiếng Việt hiển thị cũng ra.
        List<JsonElement> byLabel = await AuditSearchAsync(token, "lưu nháp quy trình");
        Assert.True(HasAction(byLabel, "workflow.save_draft", name),
            "tìm theo nhãn 'lưu nháp quy trình' không ra");

        // Danh sách: bản mới nhất Nháp v3 nhưng publishedVersion=2 (đang chạy).
        var (listStatus, list) = await SendAsync(HttpMethod.Get,
            $"/api/studio/workflows?tenantId={tenantId}", token: token);
        Assert.Equal(HttpStatusCode.OK, listStatus);
        JsonElement row = list.EnumerateArray()
            .First(w => w.GetProperty("name").GetString() == name);
        Assert.Equal("draft", row.GetProperty("status").GetString());
        Assert.Equal(3, row.GetProperty("version").GetInt32());
        Assert.Equal(2, row.GetProperty("publishedVersion").GetInt32());

        // Tổng quan khớp danh sách: đếm theo bản mới nhất từng quy trình.
        var (dashStatus, dash) = await SendAsync(HttpMethod.Get,
            "/api/admin/dashboard", token: token);
        Assert.Equal(HttpStatusCode.OK, dashStatus);
        JsonElement counts = dash.GetProperty("counts");
        int listPublished = list.EnumerateArray()
            .Count(w => w.GetProperty("status").GetString() == "published");
        int listDraft = list.GetArrayLength() - listPublished;
        Assert.Equal(list.GetArrayLength(), counts.GetProperty("workflows").GetInt32());
        Assert.Equal(listPublished, counts.GetProperty("workflowsPublished").GetInt32());
        Assert.Equal(listDraft, counts.GetProperty("workflowsDraft").GetInt32());
        Assert.True(counts.GetProperty("workflowsDraftWithPublishedVersion").GetInt32() >= 1,
            "nháp có bản xuất bản đang chạy phải được đếm riêng");

        // Mẫu PDF lưu nháp cũng có audit, tìm theo tên mẫu.
        var (_, pdfDefault) = await SendAsync(HttpMethod.Get,
            "/api/studio/pdf-templates/default", token: token);
        string pdfName = "Mẫu PDF P5 " + Guid.NewGuid().ToString("N")[..8];
        var (pdfStatus, _) = await SendAsync(HttpMethod.Post, "/api/studio/pdf-templates",
            new
            {
                tenantId, name = pdfName, status = "draft",
                template = pdfDefault.GetProperty("template")
            }, token);
        Assert.Equal(HttpStatusCode.Created, pdfStatus);
        List<JsonElement> pdfAudit = await AuditSearchAsync(token, pdfName);
        Assert.True(HasAction(pdfAudit, "pdf-template.save_draft", pdfName,
            "Lưu nháp mẫu PDF"), "thiếu audit lưu nháp mẫu PDF");
    }

    [Fact]
    public async Task QuotaBlocked_EverySavePath_AuditedWithWorkflowName()
    {
        var (token, tenantId) = await GuestAsync(); // Free: 5 quy trình tự tạo, 2 seed không tính quota (P6-C)
        JsonElement graph = await CrudGraphAsync();
        string suffix = Guid.NewGuid().ToString("N")[..8];

        // Lấp đầy 5 suất tự tạo: 3 đường khác nhau (Studio nháp, wizard
        // khuyến mãi nháp, Agent API nháp — cả ba phải có audit) + 2 nháp nữa.
        string studioName = $"Studio P5 {suffix}";
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post,
            "/api/studio/workflows",
            new { tenantId, name = studioName, status = "draft", graph }, token)).Status);

        string wizardName = $"Wizard P5 {suffix}";
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post,
            "/api/studio/promotion-wizard/save",
            new
            {
                tenantId, name = wizardName, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "draft"
            }, token)).Status);

        string agentName = $"Agent P5 {suffix}";
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post,
            "/api/agent/workflows",
            new { tenantId, name = agentName, publish = false, graph },
            agentKey: "test-agent-key-p5", agentName: "TroLyP5")).Status);

        for (int i = 1; i <= 2; i++)
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post,
                "/api/studio/workflows",
                new
                {
                    tenantId, name = $"Studio P5 fill {i} {suffix}",
                    status = "draft", graph
                }, token)).Status);

        List<JsonElement> wizardAudit = await AuditSearchAsync(token, wizardName);
        Assert.True(HasAction(wizardAudit, "promotion.wizard.save", wizardName,
            "Lưu nháp khuyến mãi"), "thiếu audit lưu nháp wizard");
        List<JsonElement> agentAudit = await AuditSearchAsync(token, agentName);
        Assert.True(HasAction(agentAudit, "workflow.save_draft", "TroLyP5",
            "Lưu nháp quy trình"), "thiếu audit lưu nháp từ Agent API");

        // Đầy quota (5/5): mọi đường tạo mới đều bị chặn + audit kèm tên.
        string blockedStudio = $"ChanStudio P5 {suffix}";
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post,
            "/api/studio/workflows",
            new { tenantId, name = blockedStudio, status = "draft", graph }, token)).Status);

        string blockedWizard = $"ChanWizard P5 {suffix}";
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post,
            "/api/studio/promotion-wizard/save",
            new
            {
                tenantId, name = blockedWizard, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "published"
            }, token)).Status);

        string blockedAgent = $"ChanAgent P5 {suffix}";
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post,
            "/api/agent/workflows",
            new { tenantId, name = blockedAgent, publish = true, graph },
            agentKey: "test-agent-key-p5", agentName: "TroLyP5")).Status);

        // Nhân bản cũng bị chặn quota (đã có audit từ trước, giữ nguyên).
        var (_, list) = await SendAsync(HttpMethod.Get,
            $"/api/studio/workflows?tenantId={tenantId}", token: token);
        int studioId = list.EnumerateArray()
            .First(w => w.GetProperty("name").GetString() == studioName)
            .GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post,
            $"/api/studio/workflows/{studioId}/duplicate", new { }, token)).Status);

        foreach (string blockedName in new[] { blockedStudio, blockedWizard, blockedAgent })
        {
            List<JsonElement> rows = await AuditSearchAsync(token, blockedName);
            Assert.True(HasAction(rows, "quota.blocked", blockedName,
                "Bị chặn hạn mức (quota)"),
                $"thiếu audit chặn quota kèm tên '{blockedName}'");
            Assert.Contains(rows, e =>
                e.GetProperty("action").GetString() == "quota.blocked" &&
                e.GetProperty("level").GetString() == "Warning");
        }
        List<JsonElement> dupRows = await AuditSearchAsync(token, studioName);
        Assert.True(HasAction(dupRows, "quota.blocked", studioName),
            "thiếu audit chặn quota nhân bản kèm tên gốc");

        // Lưu phiên bản mới của quy trình đã có vẫn được (không tốn suất)
        // và vẫn ghi audit lưu nháp.
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post,
            "/api/studio/workflows",
            new { tenantId, name = studioName, status = "draft", graph }, token)).Status);
    }
}
