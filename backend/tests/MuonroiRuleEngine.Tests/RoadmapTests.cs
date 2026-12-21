#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Roadmap backend: admin write ops (tenant/user CRUD, suspend, explicit
/// permissions, audit, fresh permission checks), real decisionTable +
/// generatePdf in generic workflows, labeled contract options, webhook
/// secret handling. ApiKey is set (AuthzFactory) so the mutation gate is on.
/// </summary>
public sealed class RoadmapTests(AuthzFactory factory) : IClassFixture<AuthzFactory>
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

    private async Task<string> LoginAsync(string email, string password)
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Post, "/api/auth/login",
            body: new { email, password });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
    }

    private Task<string> HostAsync() => LoginAsync("host@muonroi.com", "Host@12345");
    private Task<string> DemoAsync() => LoginAsync("demo@muonroi.com", "Demo@12345");

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage res) =>
        await res.Content.ReadFromJsonAsync<JsonElement>();

    // ── Admin write ops ─────────────────────────────────────────────────────

    [Fact]
    public async Task HostCreatesTenant_AdminLogsIn_TenantAdminCannotDoHostOps()
    {
        string host = await HostAsync();
        string tenantId = "shop-" + Suffix();
        string adminEmail = $"admin-{Suffix()}@example.com";
        HttpResponseMessage created = await SendAsync(HttpMethod.Post, "/api/admin/tenants", host,
            new
            {
                tenantId, shopName = "Shop Roadmap", edition = "Licensed",
                adminEmail, adminDisplayName = "Quản trị shop"
            });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonElement body = await JsonAsync(created);
        Assert.Equal(tenantId, body.GetProperty("tenant").GetProperty("tenantId").GetString());
        Assert.True(body.GetProperty("tenant").GetProperty("isActive").GetBoolean());
        string tempPassword = body.GetProperty("temporaryPassword").GetString()!;
        Assert.True(tempPassword.Length >= 12);

        // Duplicate tenant / email -> 409.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(
            HttpMethod.Post, "/api/admin/tenants", host,
            new { tenantId, shopName = "Trùng", adminEmail = $"x-{Suffix()}@example.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(
            HttpMethod.Post, "/api/admin/tenants", host,
            new { tenantId = "shop-" + Suffix(), shopName = "Trùng email", adminEmail })).StatusCode);

        // New tenant admin logs in with the temporary password.
        string adminToken = await LoginAsync(adminEmail, tempPassword);
        JsonElement me = await JsonAsync(await SendAsync(HttpMethod.Get, "/api/auth/me", adminToken));
        Assert.Equal(tenantId, me.GetProperty("user").GetProperty("tenantId").GetString());
        Assert.Equal("Admin", me.GetProperty("user").GetProperty("role").GetString());

        // Tenant admin cannot do host ops.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/admin/tenants", adminToken,
            new { tenantId = "shop-" + Suffix(), shopName = "X", adminEmail = $"y-{Suffix()}@example.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Patch, $"/api/admin/tenants/{tenantId}", adminToken,
            new { edition = "Enterprise" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, $"/api/admin/tenants/{tenantId}/suspend", adminToken)).StatusCode);

        // Host updates edition + name; dashboard of tenant admin reflects it.
        HttpResponseMessage patched = await SendAsync(
            HttpMethod.Patch, $"/api/admin/tenants/{tenantId}", host,
            new { edition = "Enterprise", shopName = "Shop Roadmap Pro" });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        JsonElement dash = await JsonAsync(
            await SendAsync(HttpMethod.Get, "/api/admin/dashboard", adminToken));
        Assert.Equal("Enterprise", dash.GetProperty("edition").GetString());
        Assert.Equal("Shop Roadmap Pro", dash.GetProperty("shopName").GetString());
    }

    [Fact]
    public async Task PlainUser_CannotAdminister()
    {
        string email = $"plain-{Suffix()}@example.com";
        HttpResponseMessage reg = await SendAsync(HttpMethod.Post, "/api/auth/register",
            body: new { email, password = "MatKhau123" });
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        string token = (await JsonAsync(reg)).GetProperty("token").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Get, "/api/admin/users", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/admin/users", token,
            new { email = $"z-{Suffix()}@example.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Get, "/api/admin/audit", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Get, "/api/admin/tenants", token)).StatusCode);
    }

    [Fact]
    public async Task SuspendUser_BlocksLoginAndExistingToken_ActivateRestores()
    {
        string demo = await DemoAsync();
        string email = $"victim-{Suffix()}@example.com";
        HttpResponseMessage created = await SendAsync(HttpMethod.Post, "/api/admin/users", demo,
            new { email, displayName = "Người dùng", role = "User", password = "MatKhau123" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        int userId = (await JsonAsync(created)).GetProperty("user").GetProperty("id").GetInt32();
        string token = await LoginAsync(email, "MatKhau123");
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", token)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Post, $"/api/admin/users/{userId}/suspend", demo)).StatusCode);

        // Existing token is rejected immediately; login is blocked with 403.
        HttpResponseMessage me = await SendAsync(HttpMethod.Get, "/api/auth/me", token);
        Assert.Equal(HttpStatusCode.Forbidden, me.StatusCode);
        Assert.Contains("tạm khoá", (await JsonAsync(me)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/auth/login",
            body: new { email, password = "MatKhau123" })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Post, $"/api/admin/users/{userId}/activate", demo)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", token)).StatusCode);
    }

    [Fact]
    public async Task RoleAndPermissionChanges_ApplyImmediatelyToExistingToken()
    {
        string demo = await DemoAsync();
        string email = $"perm-{Suffix()}@example.com";
        HttpResponseMessage created = await SendAsync(HttpMethod.Post, "/api/admin/users", demo,
            new { email, role = "User", password = "MatKhau123" });
        int userId = (await JsonAsync(created)).GetProperty("user").GetProperty("id").GetInt32();
        string token = await LoginAsync(email, "MatKhau123");

        // Explicit permissions: dashboard only. Same token must reflect it.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Patch, $"/api/admin/users/{userId}", demo,
            new { permissions = new[] { "dashboard.view" } })).StatusCode);
        JsonElement me = await JsonAsync(await SendAsync(HttpMethod.Get, "/api/auth/me", token));
        var permissions = me.GetProperty("user").GetProperty("permissions")
            .EnumerateArray().Select(p => p.GetString()).ToList();
        Assert.Equal(["dashboard.view"], permissions);

        // Mutation gate also sees it immediately (workflows.manage removed).
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/studio/runs/manual", token, new { })).StatusCode);

        // Back to role default + promote to Admin: users.manage appears.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Patch, $"/api/admin/users/{userId}", demo,
            new Dictionary<string, object?> { ["role"] = "Admin", ["permissions"] = null })).StatusCode);
        me = await JsonAsync(await SendAsync(HttpMethod.Get, "/api/auth/me", token));
        Assert.Equal("Admin", me.GetProperty("user").GetProperty("role").GetString());
        Assert.Contains("users.manage", me.GetProperty("user").GetProperty("permissions")
            .EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/admin/users", token)).StatusCode);

        // Tenant admin cannot grant tenants.manage.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Patch, $"/api/admin/users/{userId}", demo,
            new { permissions = new[] { "tenants.manage" } })).StatusCode);
    }

    [Fact]
    public async Task ResetPassword_TempPasswordLogsIn_AndAuditTrailHasEntries()
    {
        string host = await HostAsync();
        string tenantId = "audit-" + Suffix();
        string adminEmail = $"audit-admin-{Suffix()}@example.com";
        HttpResponseMessage created = await SendAsync(HttpMethod.Post, "/api/admin/tenants", host,
            new { tenantId, shopName = "Shop Audit", adminEmail, adminPassword = "MatKhau123" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        int adminId = (await JsonAsync(created)).GetProperty("admin")
            .GetProperty("id").GetInt32();

        HttpResponseMessage reset = await SendAsync(
            HttpMethod.Post, $"/api/admin/users/{adminId}/reset-password", host, new { });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        string tempPassword = (await JsonAsync(reset)).GetProperty("temporaryPassword").GetString()!;
        await LoginAsync(adminEmail, tempPassword);
        // Old password no longer works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Post, "/api/auth/login",
            body: new { email = adminEmail, password = "MatKhau123" })).StatusCode);

        JsonElement audit = await JsonAsync(await SendAsync(
            HttpMethod.Get, $"/api/admin/audit?tenantId={tenantId}&take=20", host));
        var actions = audit.EnumerateArray()
            .Select(a => a.GetProperty("action").GetString()).ToList();
        Assert.Contains("tenant.create", actions);
        Assert.Contains("user.reset-password", actions);
        Assert.DoesNotContain(tempPassword, audit.GetRawText());
    }

    [Fact]
    public async Task SuspendTenant_BlocksItsUsers_HostUnaffected_RegisterBlocked()
    {
        string host = await HostAsync();
        string tenantId = "susp-" + Suffix();
        string adminEmail = $"susp-admin-{Suffix()}@example.com";
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(
            HttpMethod.Post, "/api/admin/tenants", host,
            new { tenantId, shopName = "Shop Suspend", adminEmail, adminPassword = "MatKhau123" })).StatusCode);
        string adminToken = await LoginAsync(adminEmail, "MatKhau123");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Post, $"/api/admin/tenants/{tenantId}/suspend", host)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/auth/login",
            body: new { email = adminEmail, password = "MatKhau123" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", adminToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/auth/register",
            body: new { email = $"new-{Suffix()}@example.com", password = "MatKhau123", tenantId })).StatusCode);
        // Host still logs in and can reactivate.
        await HostAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Post, $"/api/admin/tenants/{tenantId}/activate", host)).StatusCode);
        await LoginAsync(adminEmail, "MatKhau123");
    }

    // ── decisionTable + generatePdf in generic workflows ────────────────────

    private static JsonElement Graph(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement DecisionTableGraph() => Graph("""
    {
      "workflow": "roadmap-decision",
      "metadata": { "templateType": "automation" },
      "nodes": [
        { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
          "config": { "triggerKind": "manual" } },
        { "id": "table", "type": "decisionTable", "label": "Bảng giảm giá", "order": 2,
          "config": { "tableId": "discount-pricing",
                      "inputMapping": "tier=tier\nsubtotal=total" } },
        { "id": "price", "type": "setField", "label": "Giá cuối", "order": 3,
          "config": { "field": "finalPrice",
                      "formula": "total * (1 - extraDiscountRate)" } },
        { "id": "end", "type": "end", "label": "Kết thúc", "order": 4, "config": {} }
      ],
      "edges": [
        { "from": "start", "to": "table", "kind": "dependsOn" },
        { "from": "table", "to": "price", "kind": "dependsOn" },
        { "from": "price", "to": "end", "kind": "dependsOn" }
      ]
    }
    """);

    [Fact]
    public async Task DecisionTable_GenericSimulate_RealFeelOutputsFeedNextNode()
    {
        HttpResponseMessage res = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows/simulate-generic", body: new
            {
                graph = DecisionTableGraph(), tenantId = "default",
                entity = "orders", operation = "Create",
                record = new { name = "An Nguyen", tier = "vip", total = 600000 } // VND: vip-big >= 500.000đ
            });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await JsonAsync(res);
        Assert.False(body.GetProperty("failed").GetBoolean());
        JsonElement record = body.GetProperty("record");
        Assert.Equal(0.05m, record.GetProperty("extraDiscountRate").GetDecimal());
        Assert.True(record.GetProperty("decisionTableMatched").GetBoolean());
        Assert.Equal("vip-big", record.GetProperty("decisionTableRow").GetString());
        Assert.Equal(570000m, record.GetProperty("finalPrice").GetDecimal());
        JsonElement tableStep = body.GetProperty("trace").EnumerateArray()
            .First(t => t.GetProperty("type").GetString() == "decisionTable");
        Assert.Equal(0.05m, tableStep.GetProperty("output")
            .GetProperty("extraDiscountRate").GetDecimal());
        Assert.Contains("vip-big", tableStep.GetProperty("effectText").GetString());
    }

    private static JsonElement PdfGraph() => Graph("""
    {
      "workflow": "roadmap-pdf",
      "metadata": { "templateType": "automation" },
      "nodes": [
        { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
          "config": { "triggerKind": "manual" } },
        { "id": "pdf", "type": "generatePdf", "label": "Tạo hoá đơn", "order": 2,
          "config": { "documentType": "invoice", "templateId": "" } },
        { "id": "end", "type": "end", "label": "Kết thúc", "order": 3, "config": {} }
      ],
      "edges": [
        { "from": "start", "to": "pdf", "kind": "dependsOn" },
        { "from": "pdf", "to": "end", "kind": "dependsOn" }
      ]
    }
    """);

    [Fact]
    public async Task GeneratePdf_ManualRun_DownloadablePdf_OutboxLink_DryRunStoresNothing()
    {
        // Dry-run renders but stores nothing: no download URL in the record.
        HttpResponseMessage dry = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows/simulate-generic", body: new
            {
                graph = PdfGraph(), tenantId = "default",
                entity = "orders", operation = "Create",
                record = new { name = "An Nguyen", tier = "vip", total = 600, quantity = 1 }
            });
        Assert.Equal(HttpStatusCode.OK, dry.StatusCode);
        JsonElement dryBody = await JsonAsync(dry);
        Assert.False(dryBody.GetProperty("record").TryGetProperty("pdfDownloadUrl", out _));
        JsonElement pdfStep = dryBody.GetProperty("trace").EnumerateArray()
            .First(t => t.GetProperty("type").GetString() == "generatePdf");
        Assert.Contains("Sẽ tạo PDF", pdfStep.GetProperty("effectText").GetString());
        Assert.Contains("KB", pdfStep.GetProperty("effectText").GetString());

        // Real manual run stores the file and exposes the download URL.
        string demo = await DemoAsync();
        HttpResponseMessage run = await SendAsync(
            HttpMethod.Post, "/api/studio/runs/manual", demo, new
            {
                tenantId = "default", name = "Roadmap PDF " + Suffix(),
                graph = PdfGraph(),
                record = new { name = "An Nguyen", tier = "vip", total = 600, quantity = 1 }
            });
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        JsonElement runBody = await JsonAsync(run);
        Assert.Equal("success", runBody.GetProperty("status").GetString());
        string downloadUrl = runBody.GetProperty("record")
            .GetProperty("pdfDownloadUrl").GetString()!;
        Assert.StartsWith("/api/studio/pdf-files/", downloadUrl);
        Assert.True(runBody.GetProperty("record").GetProperty("pdfBytes").GetInt32() > 1000);

        // Download requires auth and returns a real PDF.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Get, downloadUrl)).StatusCode);
        HttpResponseMessage file = await SendAsync(HttpMethod.Get, downloadUrl, demo);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        byte[] bytes = await file.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes[..4]));

        // Outbox carries the download link; run history keeps it unmasked.
        JsonElement outbox = await JsonAsync(await SendAsync(
            HttpMethod.Get, "/api/studio/outbox?tenantId=default&take=20", demo));
        Assert.Contains(outbox.EnumerateArray(), o =>
            o.GetProperty("kind").GetString() == "pdf" &&
            (o.GetProperty("body").GetString() ?? "").Contains(downloadUrl));
        Guid runId = runBody.GetProperty("runId").GetGuid();
        JsonElement detail = await JsonAsync(
            await SendAsync(HttpMethod.Get, $"/api/studio/runs/{runId}", demo));
        Assert.Equal(downloadUrl, detail.GetProperty("output")
            .GetProperty("pdfDownloadUrl").GetString());
    }

    // ── Contract / options / webhook secret ─────────────────────────────────

    [Fact]
    public async Task Contract_EveryOptionLabeled_NoRawCodeDescriptions_SecretFlag()
    {
        JsonElement contract = await JsonAsync(
            await SendAsync(HttpMethod.Get, "/api/ui/contract"));
        var nodes = contract.GetProperty("nodes").EnumerateArray().ToList();
        Assert.NotEmpty(nodes);
        foreach (JsonElement node in nodes)
        {
            foreach (string lang in new[] { "vi", "en" })
            {
                string desc = node.GetProperty("description").GetProperty(lang).GetString()!;
                Assert.DoesNotContain("eq|ne", desc);
                Assert.False(Regex.IsMatch(desc, @"[a-z]{2,}\|[a-z]{2,}"),
                    $"Raw code list in {node.GetProperty("type")} description ({lang}): {desc}");
            }
            foreach (JsonElement field in node.GetProperty("config").EnumerateArray())
            {
                foreach (string lang in new[] { "vi", "en" })
                {
                    string desc = field.GetProperty("description")
                        .GetProperty(lang).GetString()!;
                    Assert.DoesNotContain("eq|ne", desc);
                    Assert.False(Regex.IsMatch(desc, @"[a-z]{2,}\|[a-z]{2,}"),
                        $"Raw code list in {node.GetProperty("type")}.{field.GetProperty("key")} ({lang}): {desc}");
                }
                foreach (JsonElement option in field.GetProperty("options").EnumerateArray())
                {
                    Assert.False(string.IsNullOrWhiteSpace(
                        option.GetProperty("label").GetProperty("vi").GetString()),
                        $"Missing vi label: {node.GetProperty("type")}.{field.GetProperty("key")}");
                    Assert.False(string.IsNullOrWhiteSpace(
                        option.GetProperty("label").GetProperty("en").GetString()),
                        $"Missing en label: {node.GetProperty("type")}.{field.GetProperty("key")}");
                }
            }
        }

        JsonElement Field(string nodeType, string key) => nodes
            .First(n => n.GetProperty("type").GetString() == nodeType)
            .GetProperty("config").EnumerateArray()
            .First(f => f.GetProperty("key").GetString() == key);

        // Operator labels are friendly, values stay technical.
        JsonElement gte = Field("condition", "operator").GetProperty("options")
            .EnumerateArray().First(o => o.GetProperty("value").GetString() == "gte");
        Assert.Equal("Lớn hơn hoặc bằng", gte.GetProperty("label").GetProperty("vi").GetString());
        Assert.Equal("Greater than or equal", gte.GetProperty("label").GetProperty("en").GetString());

        // Dynamic sources + expression metadata + secret flag.
        Assert.Equal("decisionTables",
            Field("decisionTable", "tableId").GetProperty("optionsSource").GetString());
        Assert.True(Field("decisionTable", "tableId").GetProperty("required").GetBoolean());
        Assert.Equal("pdfTemplates",
            Field("generatePdf", "templateId").GetProperty("optionsSource").GetString());
        JsonElement formula = Field("setField", "formula").GetProperty("expression");
        Assert.Equal("fact", formula.GetProperty("format").GetString());
        Assert.Contains(" + ", formula.GetProperty("operators")
            .EnumerateArray().Select(o => o.GetString()));
        Assert.Equal("{{fact}}", Field("http-request", "url")
            .GetProperty("expression").GetProperty("format").GetString());
        Assert.Equal("{fact}", Field("notification", "message")
            .GetProperty("expression").GetProperty("format").GetString());
        Assert.Equal("{fact}", Field("approval", "message")
            .GetProperty("expression").GetProperty("format").GetString());
        Assert.Equal("{{fact}}", Field("condition", "value")
            .GetProperty("expression").GetProperty("format").GetString());

        // Completeness: every secret/password-like field is masked, and no
        // field carries present-but-null metadata (the contract validator
        // rejects null optionsSource/expression, which once made Studio
        // silently fall back to its built-in contract without masking).
        foreach (JsonElement node in nodes)
        foreach (JsonElement field in node.GetProperty("config").EnumerateArray())
        {
            string key = field.GetProperty("key").GetString()!;
            if (Regex.IsMatch(key, "secret|password|passwd|token|apikey|api_key",
                    RegexOptions.IgnoreCase))
                Assert.True(field.TryGetProperty("secret", out JsonElement flag) &&
                            flag.GetBoolean(),
                    $"Field {node.GetProperty("type")}.{key} must be secret:true");
            foreach (string meta in new[] { "optionsSource", "expression" })
                Assert.False(field.TryGetProperty(meta, out JsonElement v) &&
                             v.ValueKind == JsonValueKind.Null,
                    $"Field {node.GetProperty("type")}.{key}.{meta} must be omitted, not null");
        }

        JsonElement secret = Field("webhook-trigger", "secret");
        Assert.True(secret.GetProperty("secret").GetBoolean());
        Assert.Contains("X-Webhook-Secret",
            secret.GetProperty("description").GetProperty("vi").GetString());
        Assert.Contains("X-Webhook-Secret",
            secret.GetProperty("description").GetProperty("en").GetString());
    }

    [Fact]
    public async Task UiOptions_DecisionTablesPdfTemplatesEditionsPermissions()
    {
        JsonElement options = await JsonAsync(
            await SendAsync(HttpMethod.Get, "/api/ui/options?tenantId=default"));
        JsonElement discount = options.GetProperty("decisionTables").EnumerateArray()
            .First(t => t.GetProperty("value").GetString() == "discount-pricing");
        Assert.Contains(discount.GetProperty("inputs").EnumerateArray(),
            i => i.GetProperty("name").GetString() == "subtotal");
        Assert.Contains(discount.GetProperty("outputs").EnumerateArray(),
            o => o.GetProperty("name").GetString() == "extraDiscountRate");
        Assert.NotEmpty(options.GetProperty("pdfTemplates").EnumerateArray());
        Assert.Contains("Enterprise", options.GetProperty("editions")
            .EnumerateArray().Select(e => e.GetString()));
        Assert.Contains(options.GetProperty("permissions").EnumerateArray(), p =>
            p.GetProperty("key").GetString() == "users.manage" &&
            !string.IsNullOrWhiteSpace(p.GetProperty("labelVi").GetString()));
    }

    [Fact]
    public async Task Webhook_WrongSecretBlocked_CorrectSecretRunsWithoutLeaking()
    {
        string demo = await DemoAsync();
        string secret = "whsec_" + Guid.NewGuid().ToString("N");
        JsonElement graph = Graph($$"""
        {
          "workflow": "roadmap-webhook",
          "metadata": { "templateType": "automation" },
          "nodes": [
            { "id": "hook", "type": "webhook-trigger", "label": "Nhận webhook", "order": 1,
              "config": { "secret": "{{secret}}" } },
            { "id": "notify", "type": "notification", "label": "Thông báo", "order": 2,
              "config": { "channel": "email", "message": "Đơn mới từ {name}: {total}" } },
            { "id": "end", "type": "end", "label": "Kết thúc", "order": 3, "config": {} }
          ],
          "edges": [
            { "from": "hook", "to": "notify", "kind": "dependsOn" },
            { "from": "notify", "to": "end", "kind": "dependsOn" }
          ]
        }
        """);
        HttpResponseMessage saved = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows", demo, new
            {
                tenantId = "default", name = "Webhook secret " + Suffix(),
                status = "published", graph
            });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        string webhookPath = (await JsonAsync(saved))
            .GetProperty("webhookPath").GetString()!;

        async Task<HttpResponseMessage> PostHook(string? providedSecret)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, webhookPath);
            if (providedSecret is not null)
                req.Headers.Add("X-Webhook-Secret", providedSecret);
            req.Content = JsonContent.Create(new { name = "An", total = 600 });
            return await _client.SendAsync(req);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await PostHook(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostHook("sai-khoa")).StatusCode);

        HttpResponseMessage ok = await PostHook(secret);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        string raw = await ok.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, raw);
        JsonElement body = JsonDocument.Parse(raw).RootElement;
        Assert.Equal("success", body.GetProperty("status").GetString());
        Assert.NotEmpty(body.GetProperty("trace").EnumerateArray());
        Guid runId = body.GetProperty("runId").GetGuid();
        JsonElement detail = await JsonAsync(
            await SendAsync(HttpMethod.Get, $"/api/studio/runs/{runId}", demo));
        Assert.DoesNotContain(secret, detail.GetRawText());
    }
}
