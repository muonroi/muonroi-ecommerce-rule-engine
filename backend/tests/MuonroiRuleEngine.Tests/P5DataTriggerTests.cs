#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer/DateTime use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P5 (blind round 6): the published automation sample "notify ops for
/// orders ≥ 500.000đ" must run when a new order appears in Data — created
/// manually or imported from Excel/CSV — not only via webhook. Re-import /
/// update of an existing order must not re-run it, history must record the
/// trigger source, and exhausted run quota blocks with an audit row.
/// </summary>
public sealed class P5DataTriggerUnitTests
{
    [Fact]
    public void AutomationTemplate_DefaultsToBothSources_OrdersEntity()
    {
        WorkflowGraph graph = StudioDefaults.AutomationTemplate();
        WorkflowNode trigger = graph.Nodes.First(n => n.Type == "webhook-trigger");
        Assert.Equal("both", DynamicWorkflowEngine.GetString(trigger, "triggerSource"));
        Assert.Equal("orders", DynamicWorkflowEngine.GetString(trigger, "dataEntity"));
        Assert.True(WorkflowValidator.Validate(graph).Valid);
    }

    [Fact]
    public void NodeCatalog_TriggerSourceOptionsAreVietnamese()
    {
        NodeCatalog.ConfigField field = NodeCatalog.Find("webhook-trigger")!
            .Config.First(f => f.Key == "triggerSource");
        Assert.Equal("Nguồn kích hoạt", field.LabelVi);
        Assert.Contains(field.Options!, o =>
            o.Value == "data" && o.LabelVi == "Khi có đơn mới trong Dữ liệu");
        Assert.Contains(field.Options!, o =>
            o.Value == "webhook" && o.LabelVi == "Khi hệ thống khác gửi webhook");
        Assert.Contains(field.Options!, o =>
            o.Value == "both" && o.LabelVi.Contains("Cả hai"));
    }

    [Fact]
    public void Validator_RejectsUnknownTriggerSource()
    {
        WorkflowGraph graph = StudioDefaults.AutomationTemplate();
        WorkflowNode trigger = graph.Nodes.First(n => n.Type == "webhook-trigger");
        trigger.Config["triggerSource"] =
            JsonSerializer.SerializeToElement("carrier-pigeon");
        WorkflowValidator.Report report = WorkflowValidator.Validate(graph);
        Assert.False(report.Valid);
        Assert.Contains(report.Errors, e => e.Code == "trigger-source-invalid");
    }
}

public sealed class P5Factory : WebApplicationFactory<Program>
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"muonroi-p5-{Guid.NewGuid():N}.db");
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
        builder.UseSetting("Schedule:Enabled", "false");
        builder.UseSetting("Credentials:EncryptionKey", "test-vault-key-0123456789abcdef");
        builder.UseEnvironment("Development");
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }
}

public sealed class P5DataTriggerTests(P5Factory factory) : IClassFixture<P5Factory>
{
    private readonly HttpClient _client = factory.CreateClient();
    private static string Unique(string prefix) =>
        prefix + " " + Guid.NewGuid().ToString("N")[..8];

    private async Task<JsonNode> TemplateGraphAsync(string? triggerSource = null)
    {
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        JsonElement graph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "automation")
            .GetProperty("graph").Clone();
        JsonNode node = JsonNode.Parse(graph.GetRawText())!;
        if (triggerSource is not null)
            node["nodes"]![0]!["config"]!["triggerSource"] = triggerSource;
        return node;
    }

    private async Task<JsonElement> PublishAsync(string name, JsonNode graph)
    {
        HttpResponseMessage saved = await _client.PostAsJsonAsync("/api/studio/workflows",
            new { tenantId = "default", name, status = "published", graph });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        return await saved.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<HttpRequestMessage> AuthedAsync(HttpMethod method, string url)
    {
        HttpResponseMessage login = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        JsonElement body = await login.Content.ReadFromJsonAsync<JsonElement>();
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return req;
    }

    private async Task<JsonElement> ImportOrdersAsync(string csv)
    {
        using HttpRequestMessage req = await AuthedAsync(
            HttpMethod.Post, "/api/data/orders/import");
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "don.csv");
        req.Content = form;
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<List<WorkflowRun>> RunsForAsync(string workflowName)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.WorkflowRuns.AsNoTracking().Include(r => r.Steps)
            .Where(r => r.WorkflowName == workflowName)
            .OrderBy(r => r.StartedAt).ToListAsync();
    }

    [Fact]
    public async Task ImportOrder650k_RunsPublishedAutomation_BelowThresholdSkipsNotify_ReimportDoesNotRerun()
    {
        string name = Unique("Báo đội vận hành P5");
        await PublishAsync(name, await TemplateGraphAsync());
        string codeBig = "P5-" + Guid.NewGuid().ToString("N")[..8];
        string codeSmall = "P5-" + Guid.NewGuid().ToString("N")[..8];

        JsonElement imported = await ImportOrdersAsync(
            "Mã đơn,Khách hàng,Tổng tiền,Số lượng,Trạng thái\n" +
            $"{codeBig},Khách P5 lớn,650000,1,paid\n" +
            $"{codeSmall},Khách P5 nhỏ,400000,1,paid\n");
        Assert.Equal(2, imported.GetProperty("created").GetInt32());
        Assert.True(imported.GetProperty("workflowsTriggered").GetInt32() >= 2);
        Assert.Contains("Lịch sử chạy", imported.GetProperty("message").GetString());

        List<WorkflowRun> runs = await RunsForAsync(name);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal("data-import", r.TriggerType));
        WorkflowRun big = runs.First(r => r.InputJson.Contains(codeBig));
        Assert.Contains("\"triggerSource\":\"data-import\"", big.InputJson);
        Assert.Contains(big.Steps, s => s.NodeType == "notification" && s.Status == "ran");
        WorkflowRun small = runs.First(r => r.InputJson.Contains(codeSmall));
        Assert.Contains(small.Steps, s => s.NodeType == "notification" && s.Status == "skipped");

        // Re-import same mã đơn (even with a bigger total) = update only.
        JsonElement reimported = await ImportOrdersAsync(
            "Mã đơn,Khách hàng,Tổng tiền,Số lượng,Trạng thái\n" +
            $"{codeBig},Khách P5 lớn,900000,1,paid\n");
        Assert.Equal(0, reimported.GetProperty("created").GetInt32());
        Assert.Equal(1, reimported.GetProperty("updated").GetInt32());
        Assert.Equal(0, reimported.GetProperty("workflowsTriggered").GetInt32());
        Assert.Equal(2, (await RunsForAsync(name)).Count);

        // Updating the order in Data must not re-run either.
        using IServiceScope scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        DynamicRecord order = await db.DynamicRecords.FirstAsync(r =>
            r.TenantId == "default" && r.Entity == "orders" &&
            r.DataJson.Contains(codeBig));
        HttpResponseMessage put = await _client.PutAsJsonAsync(
            $"/api/dynamic/orders/{order.Id}?tenantId=default",
            new { code = codeBig, customerName = "Khách P5 lớn", total = 950000, quantity = 1, status = "paid" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(2, (await RunsForAsync(name)).Count);
    }

    [Fact]
    public async Task ManualCreateOrder_RunsDataTrigger_WebhookOnlyWorkflowStaysSilent()
    {
        string bothName = Unique("Đơn mới tạo tay P5");
        await PublishAsync(bothName, await TemplateGraphAsync());
        string webhookOnlyName = Unique("Chỉ webhook P5");
        await PublishAsync(webhookOnlyName, await TemplateGraphAsync("webhook"));

        string code = "P5M-" + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage created = await _client.PostAsJsonAsync(
            "/api/dynamic/orders?tenantId=default",
            new { code, customerName = "Khách tạo tay", total = 650000, quantity = 1, status = "new" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonElement body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("workflowsTriggered").GetInt32() >= 1);

        List<WorkflowRun> runs = await RunsForAsync(bothName);
        Assert.Single(runs);
        Assert.Equal("data-create", runs[0].TriggerType);
        Assert.Contains(runs[0].Steps, s => s.NodeType == "notification" && s.Status == "ran");
        Assert.Empty(await RunsForAsync(webhookOnlyName));
    }

    [Fact]
    public async Task DataOnlyWorkflow_RefusesWebhook_BothStillAcceptsWebhook()
    {
        string dataOnlyName = Unique("Chỉ dữ liệu P5");
        JsonElement saved = await PublishAsync(dataOnlyName, await TemplateGraphAsync("data"));
        string webhookPath = saved.GetProperty("webhookPath").GetString()!;
        HttpResponseMessage refused = await _client.PostAsJsonAsync(webhookPath,
            new { name = "Khách webhook", total = 650000 });
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Contains("chỉ chạy khi có đơn", await refused.Content.ReadAsStringAsync());
        Assert.Empty(await RunsForAsync(dataOnlyName));

        string bothName = Unique("Cả hai nguồn P5");
        JsonElement savedBoth = await PublishAsync(bothName, await TemplateGraphAsync());
        HttpResponseMessage hook = await _client.PostAsJsonAsync(
            savedBoth.GetProperty("webhookPath").GetString()!,
            new { name = "Khách webhook", total = 650000 });
        Assert.Equal(HttpStatusCode.OK, hook.StatusCode);
        List<WorkflowRun> runs = await RunsForAsync(bothName);
        Assert.Single(runs);
        Assert.Equal("webhook", runs[0].TriggerType);
    }
}

/// <summary>Quota exhaustion gets its own database: filling the monthly
/// run quota would poison every other test sharing the tenant.</summary>
public sealed class P5QuotaTests(P5Factory factory) : IClassFixture<P5Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task ExhaustedRunQuota_BlocksDataTrigger_WithAudit_DataStillImports()
    {
        // Publish the sample first (publishing is not a run).
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>(
            "/api/studio/workflow-templates");
        JsonElement graph = templates.EnumerateArray()
            .First(t => t.GetProperty("key").GetString() == "automation")
            .GetProperty("graph").Clone();
        string name = "Quota P5 " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage saved = await _client.PostAsJsonAsync("/api/studio/workflows",
            new { tenantId = "default", name, status = "published", graph });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);

        // Free plan = 100 runs/month; fill it with this month's history.
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Shop shop = await db.Shops.FirstAsync(s => s.TenantId == "default");
            shop.Edition = "Free";
            for (int i = 0; i < BillingService.PlanFor("Free").MaxRunsPerMonth; i++)
                db.WorkflowRuns.Add(new WorkflowRun
                {
                    TenantId = "default", WorkflowName = "Lượt chạy cũ",
                    TriggerType = "manual", Status = "success",
                    StartedAt = DateTime.UtcNow, FinishedAt = DateTime.UtcNow
                });
            await db.SaveChangesAsync();
        }

        HttpResponseMessage login = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        JsonElement loginBody = await login.Content.ReadFromJsonAsync<JsonElement>();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/data/orders/import");
        req.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", loginBody.GetProperty("token").GetString());
        string code = "P5Q-" + Guid.NewGuid().ToString("N")[..8];
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(
            "Mã đơn,Khách hàng,Tổng tiền,Số lượng,Trạng thái\n" +
            $"{code},Khách quota,650000,1,paid\n")), "file", "don.csv");
        req.Content = form;
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement imported = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, imported.GetProperty("created").GetInt32());
        Assert.Equal(0, imported.GetProperty("workflowsTriggered").GetInt32());
        Assert.True(imported.GetProperty("workflowsBlockedByQuota").GetInt32() >= 1);
        Assert.Contains("hết hạn mức", imported.GetProperty("message").GetString());

        using IServiceScope verify = factory.Services.CreateScope();
        var db2 = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db2.WorkflowRuns.AnyAsync(r => r.WorkflowName == name));
        Assert.True(await db2.AuditLogs.AnyAsync(a =>
            a.TenantId == "default" && a.Action == "quota.blocked" &&
            a.Details.Contains(name)));
        Assert.True(await db2.DynamicRecords.AnyAsync(r =>
            r.Entity == "orders" && r.DataJson.Contains(code)));
    }
}
