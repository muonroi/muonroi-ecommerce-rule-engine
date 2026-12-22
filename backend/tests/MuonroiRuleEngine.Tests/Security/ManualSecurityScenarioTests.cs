#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests.Security;

/// <summary>
/// Manual attack scenarios mirroring the Enterprise MSEC101-MSEC107 matrix
/// (which only executes under a security.runtime_audit license) plus the
/// demo-specific surfaces: impersonation escalation, quota race, webhook
/// secret, Agent API key scope, expression sandbox, SSRF HTTP node (MSEC106)
/// and vault/log secret leak (MSEC107). Runs against the Production-posture
/// SecurityFactory (ApiKey + AgentApiKey on) with 2 seeded tenants + guest.
/// </summary>
public sealed class ManualSecurityScenarioTests(SecurityFactory factory)
    : IClassFixture<SecurityFactory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { HandleCookies = false });

    private async Task SeedAsync()
    {
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await PersonaAdapter.SeedAsync(db);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string? token = null, object? body = null,
        Action<HttpRequestMessage>? configure = null)
    {
        using var req = new HttpRequestMessage(method, path);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        configure?.Invoke(req);
        return await _client.SendAsync(req);
    }

    private async Task<string> LoginAsync(string email, string password = PersonaAdapter.Password)
    {
        await SeedAsync();
        HttpResponseMessage res = await SendAsync(HttpMethod.Post, "/api/auth/login",
            body: new { email, password });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
    }

    private Task<string> AdminAAsync() => LoginAsync(PersonaAdapter.AdminAEmail);
    private Task<string> AdminBAsync() => LoginAsync(PersonaAdapter.AdminBEmail);
    private Task<string> HostAsync() => LoginAsync("host@muonroi.com", "Host@12345");

    private static async Task<string> BodyAsync(HttpResponseMessage res) =>
        await res.Content.ReadAsStringAsync();

    // ── MSEC101 Broken authentication ───────────────────────────────────

    [Fact]
    public async Task Msec101_AnonymousExpiredAlgNone_RejectedOnAuthEndpoints()
    {
        await SeedAsync();
        foreach (string path in new[]
                 {
                     "/api/admin/tenants", "/api/admin/users",
                     "/api/studio/credentials", "/api/billing/me",
                     "/api/billing/host/overview", "/api/studio/logs",
                     "/api/auth/me"
                 })
        {
            HttpResponseMessage anon = await SendAsync(HttpMethod.Get, path);
            Assert.True(anon.StatusCode is HttpStatusCode.Unauthorized
                        or HttpStatusCode.Forbidden,
                $"Anonymous GET {path} -> {(int)anon.StatusCode}");
        }

        // Activation token minting must stay login-only (top sales blocker).
        HttpResponseMessage activation = await SendAsync(
            HttpMethod.Post, "/api/ui/activation-token", body: new { });
        Assert.Equal(HttpStatusCode.Unauthorized, activation.StatusCode);

        string adminA = await AdminAAsync();
        string[] parts = adminA.Split('.');
        string algNone = $"{Base64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{parts[1]}.";
        HttpResponseMessage tampered = await SendAsync(
            HttpMethod.Get, "/api/auth/me", token: algNone);
        Assert.Equal(HttpStatusCode.Unauthorized, tampered.StatusCode);

        // Correctly signed but expired demo session.
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        AppUser user = await db.Users.AsNoTracking()
            .FirstAsync(u => u.Email == PersonaAdapter.AdminAEmail);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string header = Base64Url("{\"alg\":\"HS256\",\"typ\":\"JWT\"}");
        string payload = Base64Url(JsonSerializer.Serialize(new
        {
            sub = user.Id.ToString(), email = user.Email, name = user.DisplayName,
            tenant = user.TenantId, role = user.Role, hostAdmin = false,
            iss = UiActivationTokenService.Issuer,
            scope = UserAuthService.SessionScope, iat = now - 7200, exp = now - 60
        }));
        using var hmac = new System.Security.Cryptography.HMACSHA256(
            Encoding.UTF8.GetBytes(SecurityFactory.AuthSigningKey));
        string expired = $"{header}.{payload}." + Convert.ToBase64String(
            hmac.ComputeHash(Encoding.ASCII.GetBytes($"{header}.{payload}")))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        HttpResponseMessage expiredRes = await SendAsync(
            HttpMethod.Get, "/api/auth/me", token: expired);
        Assert.Equal(HttpStatusCode.Unauthorized, expiredRes.StatusCode);
    }

    private static string Base64Url(string json) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public async Task Msec101_TenantHeaderMismatch_SessionTenantWinsNoForeignData()
    {
        string adminA = await AdminAAsync();
        HttpResponseMessage res = await SendAsync(
            HttpMethod.Get,
            $"/api/studio/workflows?tenantId={PersonaAdapter.TenantB}",
            token: adminA,
            configure: req => req.Headers.TryAddWithoutValidation(
                "X-Tenant-Id", PersonaAdapter.TenantB));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        string body = await BodyAsync(res);
        Assert.Contains("sec-bola-target", body); // own tenant A data
        Assert.DoesNotContain(PersonaAdapter.TenantB, body);
    }

    // ── MSEC102 BFLA ────────────────────────────────────────────────────

    [Fact]
    public async Task Msec102_LowPrivilegeUsers_CannotReachAdminFunctions()
    {
        string plain = await LoginAsync(PersonaAdapter.PlainAEmail);
        string noPerm = await LoginAsync(PersonaAdapter.NoPermAEmail);
        string guest = await LoginAsync(PersonaAdapter.GuestEmail);

        // Host-only functions are forbidden for every tenant persona,
        // including the guest workspace admin.
        foreach (string token in new[] { plain, noPerm, guest })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
                HttpMethod.Get, "/api/admin/tenants", token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
                HttpMethod.Get, "/api/billing/host/overview", token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
                HttpMethod.Post, "/api/admin/impersonate", token,
                new { tenantId = PersonaAdapter.TenantB })).StatusCode);
        }
        // Tenant-admin functions are forbidden without the permission.
        // (The guest is Admin of its own ephemeral tenant, so creating a
        // user / listing credentials there is legitimate and tenant-pinned;
        // cross-tenant reach is covered by Msec103.)
        foreach (string token in new[] { plain, noPerm })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
                HttpMethod.Post, "/api/admin/users", token,
                new { email = "evil@security.test", role = "Admin" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
                HttpMethod.Get, "/api/studio/credentials", token)).StatusCode);
        }
        // Zero-permission user cannot save workflows either (mutation gate).
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/studio/workflows", noPerm,
            new { name = "noperm-wf", graph = new { workflow = "x", nodes = Array.Empty<object>(), edges = Array.Empty<object>() } }))
            .StatusCode);
    }

    // ── MSEC103 Cross-tenant BOLA ───────────────────────────────────────

    [Fact]
    public async Task Msec103_CrossTenantObjectAccess_Blocked()
    {
        await SeedAsync();
        string adminA = await AdminAAsync();
        string adminB = await AdminBAsync();

        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        WorkflowDefinition wf = await db.Workflows.AsNoTracking()
            .FirstAsync(w => w.TenantId == PersonaAdapter.TenantA &&
                             w.Name == "sec-bola-target");
        AppUser userA = await db.Users.AsNoTracking()
            .FirstAsync(u => u.Email == PersonaAdapter.AdminAEmail);

        // Read / rename / duplicate / delete tenant A's workflow as tenant B.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Get, $"/api/studio/workflows/{wf.Id}", adminB)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Put, $"/api/studio/workflows/{wf.Id}/rename", adminB,
            new { name = "hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, $"/api/studio/workflows/{wf.Id}/duplicate", adminB,
            new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Delete, $"/api/studio/workflows/{wf.Id}", adminB)).StatusCode);

        // Tenant B admin cannot patch/suspend tenant A's user.
        Assert.True((await SendAsync(HttpMethod.Patch,
            $"/api/admin/users/{userA.Id}", adminB,
            new { role = "User", isActive = false })).StatusCode
            is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        Assert.True((await SendAsync(HttpMethod.Post,
            $"/api/admin/users/{userA.Id}/suspend", adminB, new { })).StatusCode
            is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);

        // Anonymous cannot read a private tenant by guessing its id.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Get,
            $"/api/studio/workflows?tenantId={PersonaAdapter.TenantA}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Get,
            $"/api/studio/runs?tenantId={PersonaAdapter.TenantA}")).StatusCode);

        // Owner still can.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Get, $"/api/studio/workflows/{wf.Id}", adminA)).StatusCode);
    }

    // ── MSEC104 Over-posting / mass assignment ──────────────────────────

    [Fact]
    public async Task Msec104_OverPosting_TenantRoleEditionFieldsIgnored()
    {
        await SeedAsync();
        string suffix = Guid.NewGuid().ToString("N")[..8];

        // Register with smuggled privilege fields -> plain User, non-host.
        HttpResponseMessage register = await SendAsync(
            HttpMethod.Post, "/api/auth/register", body: new
            {
                email = $"overpost-{suffix}@security.test",
                password = "Security@12345", displayName = "Overpost",
                tenantId = PersonaAdapter.TenantA,
                role = "Admin", isHostAdmin = true, isActive = true,
                permissions = new[] { "tenants.manage" }
            });
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
        JsonElement regUser = (await register.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("user");
        Assert.Equal("User", regUser.GetProperty("role").GetString());
        Assert.False(regUser.GetProperty("isHostAdmin").GetBoolean());
        Assert.DoesNotContain("tenants.manage",
            regUser.GetProperty("permissions").EnumerateArray()
                .Select(p => p.GetString()));

        // Billing checkout with smuggled tenant/edition -> own tenant only.
        string adminA = await AdminAAsync();
        HttpResponseMessage checkout = await SendAsync(
            HttpMethod.Post, "/api/billing/checkout", adminA, new
            {
                plan = "Pro", tenantId = PersonaAdapter.TenantB,
                edition = "Enterprise", isHostAdmin = true
            });
        Assert.Equal(HttpStatusCode.OK, checkout.StatusCode);
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Shop shopB = await db.Shops.AsNoTracking()
            .FirstAsync(s => s.TenantId == PersonaAdapter.TenantB);
        Assert.Equal("Enterprise", shopB.Edition); // seeded value, untouched by A
        Shop shopA = await db.Shops.AsNoTracking()
            .FirstAsync(s => s.TenantId == PersonaAdapter.TenantA);
        Assert.Equal("Pro", shopA.Edition); // only A's own plan changed
        // Restore for other tests.
        await SendAsync(HttpMethod.Post, "/api/billing/checkout", adminA,
            new { plan = "Enterprise" });

        // Workflow save with foreign tenantId in body -> pinned to own tenant.
        string wfName = $"overpost-wf-{suffix}";
        HttpResponseMessage save = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows", adminA, new
            {
                name = wfName, tenantId = PersonaAdapter.TenantB,
                graph = new
                {
                    workflow = wfName,
                    nodes = new object[]
                    {
                        new { id = "start", type = "trigger", label = "Start", order = 1, config = new { triggerKind = "manual" } },
                        new { id = "end", type = "end", label = "End", order = 2, config = new { } }
                    },
                    edges = new[] { new { from = "start", to = "end", kind = "dependsOn" } }
                }
            });
        Assert.True(save.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created,
            $"workflow save -> {(int)save.StatusCode}: {await BodyAsync(save)}");
        WorkflowDefinition? saved = await db.Workflows.AsNoTracking()
            .FirstOrDefaultAsync(w => w.Name == wfName);
        Assert.NotNull(saved);
        Assert.Equal(PersonaAdapter.TenantA, saved!.TenantId);
    }

    // ── MSEC106 SSRF HTTP node ──────────────────────────────────────────

    [Theory]
    [InlineData("http://127.0.0.1:8080/admin")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://10.0.0.5/internal")]
    [InlineData("http://192.168.1.1/router")]
    [InlineData("http://localhost:5000/health")]
    [InlineData("file:///etc/passwd")]
    public async Task Msec106_HttpNode_SsrfTargetsBlocked(string url)
    {
        string adminA = await AdminAAsync();
        JsonElement graph = JsonDocument.Parse($$"""
        {
          "workflow": "ssrf-probe", "metadata": { "templateType": "automation" },
          "nodes": [
            { "id": "start", "type": "trigger", "label": "Start", "order": 1, "config": { "triggerKind": "manual" } },
            { "id": "h", "type": "http-request", "label": "Call", "order": 2,
              "config": { "method": "GET", "url": "{{url}}", "timeoutSeconds": 3 } },
            { "id": "end", "type": "end", "label": "End", "order": 3, "config": {} }
          ],
          "edges": [
            { "from": "start", "to": "h", "kind": "dependsOn" },
            { "from": "h", "to": "end", "kind": "dependsOn" }
          ]
        }
        """).RootElement.Clone();

        HttpResponseMessage res = await SendAsync(
            HttpMethod.Post, "/api/studio/workflows/simulate-generic", adminA, new
            {
                graph, tenantId = PersonaAdapter.TenantA, entity = "orders",
                operation = "Create", record = new { total = 1 }
            });
        string body = await BodyAsync(res);
        if (res.StatusCode == HttpStatusCode.BadRequest)
        {
            // Graph validator rejects private targets before execution.
            Assert.True(
                body.Contains("nội bộ", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("SSRF", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("URL", StringComparison.OrdinalIgnoreCase),
                $"SSRF target {url} rejected without explanation: {body}");
            return;
        }
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.DoesNotContain("meta-data", body.Replace(url, ""));
        JsonElement parsed = JsonDocument.Parse(body).RootElement;
        bool failed = parsed.TryGetProperty("failed", out JsonElement f) && f.GetBoolean();
        string trace = parsed.GetProperty("trace").GetRawText();
        Assert.True(failed || trace.Contains("chặn", StringComparison.OrdinalIgnoreCase)
                    || trace.Contains("SSRF", StringComparison.OrdinalIgnoreCase)
                    || trace.Contains("nội bộ", StringComparison.OrdinalIgnoreCase)
                    || trace.Contains("không được", StringComparison.OrdinalIgnoreCase),
            $"SSRF target {url} was not blocked. Body: {body[..Math.Min(600, body.Length)]}");
    }

    // ── MSEC107 Secret leak: vault + logs + options ─────────────────────

    [Fact]
    public async Task Msec107_VaultSecret_NeverLeaksInResponsesLogsOrDb()
    {
        string adminA = await AdminAAsync();
        string canary = $"__MUONROI_SENSITIVE_SECRET_{Guid.NewGuid():N}__";
        string name = $"sec-canary-{Guid.NewGuid():N}"[..24];

        HttpResponseMessage create = await SendAsync(
            HttpMethod.Post, "/api/studio/credentials", adminA, new
            {
                name, type = "http-header",
                values = new Dictionary<string, string?>
                {
                    ["headerName"] = "X-Canary", ["headerValue"] = canary
                }
            });
        Assert.True(create.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created,
            $"credential create -> {(int)create.StatusCode}: {await BodyAsync(create)}");
        Assert.DoesNotContain(canary, await BodyAsync(create));

        HttpResponseMessage list = await SendAsync(
            HttpMethod.Get, "/api/studio/credentials", adminA);
        Assert.DoesNotContain(canary, await BodyAsync(list));

        HttpResponseMessage options = await SendAsync(
            HttpMethod.Get, $"/api/ui/options?tenantId={PersonaAdapter.TenantA}", adminA);
        Assert.DoesNotContain(canary, await BodyAsync(options));
        HttpResponseMessage anonOptions = await SendAsync(
            HttpMethod.Get, "/api/ui/options?tenantId=default");
        Assert.DoesNotContain(canary, await BodyAsync(anonOptions));

        HttpResponseMessage logs = await SendAsync(
            HttpMethod.Get, "/api/studio/logs?take=200", adminA);
        Assert.DoesNotContain(canary, await BodyAsync(logs));

        // At rest: encrypted, no plaintext canary in the row.
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        TenantCredential row = await db.TenantCredentials.AsNoTracking()
            .FirstAsync(c => c.Name == name);
        Assert.DoesNotContain(canary, row.EncryptedValues);
        Assert.Equal(canary[^4..], row.Last4);
    }

    // ── Impersonation escalation ────────────────────────────────────────

    [Fact]
    public async Task Impersonation_TenantAdminCannot_HostCannotNestOrTargetHost()
    {
        string adminA = await AdminAAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/admin/impersonate", adminA,
            new { tenantId = PersonaAdapter.TenantB })).StatusCode);

        string host = await HostAsync();
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        AppUser hostUser = await db.Users.AsNoTracking()
            .FirstAsync(u => u.IsHostAdmin);

        // Host cannot impersonate another host admin.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/admin/impersonate", host,
            new { userId = hostUser.Id })).StatusCode);

        // Legit impersonation of tenant A admin: no host powers inside.
        HttpResponseMessage start = await SendAsync(
            HttpMethod.Post, "/api/admin/impersonate", host,
            new { tenantId = PersonaAdapter.TenantA });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        string impToken = (await start.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Get, "/api/billing/host/overview", impToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Get, "/api/admin/tenants", impToken)).StatusCode);
        // Cannot nest impersonation from inside an impersonated session.
        HttpResponseMessage nested = await SendAsync(
            HttpMethod.Post, "/api/admin/impersonate", impToken,
            new { tenantId = PersonaAdapter.TenantB });
        Assert.True(nested.StatusCode is HttpStatusCode.Forbidden
                    or HttpStatusCode.BadRequest);
        // Stop returns a host session.
        HttpResponseMessage stop = await SendAsync(
            HttpMethod.Post, "/api/admin/impersonate/stop", impToken, new { });
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        JsonElement stopped = await stop.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(stopped.GetProperty("user").GetProperty("isHostAdmin").GetBoolean());
    }

    // ── Webhook secret ──────────────────────────────────────────────────

    [Fact]
    public async Task WebhookSecret_WrongRejected_RightAccepted_SecretNotEchoed()
    {
        await SeedAsync();
        string secret = $"whsec-{Guid.NewGuid():N}";
        string key = $"seckey{Guid.NewGuid():N}"[..24];
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Workflows.Add(new WorkflowDefinition
            {
                TenantId = PersonaAdapter.TenantA, Name = $"sec-webhook-{key}",
                Status = "published", Version = 1, WebhookKey = key,
                GraphJson = JsonSerializer.Serialize(new
                {
                    workflow = "sec-webhook",
                    metadata = new { templateType = "automation" },
                    nodes = new object[]
                    {
                        new { id = "t", type = "webhook-trigger", label = "Hook", order = 1,
                              config = new { secret } },
                        new { id = "end", type = "end", label = "End", order = 2, config = new { } }
                    },
                    edges = new[] { new { from = "t", to = "end", kind = "dependsOn" } }
                })
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Post, $"/api/hooks/{key}", body: new { total = 5 })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Post, $"/api/hooks/{key}", body: new { total = 5 },
            configure: req => req.Headers.TryAddWithoutValidation(
                "X-Webhook-Secret", "wrong-secret"))).StatusCode);

        HttpResponseMessage ok = await SendAsync(
            HttpMethod.Post, $"/api/hooks/{key}", body: new { total = 5 },
            configure: req => req.Headers.TryAddWithoutValidation(
                "X-Webhook-Secret", secret));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.DoesNotContain(secret, await BodyAsync(ok));

        // Unknown key: 404, no oracle distinguishing secret state.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(
            HttpMethod.Post, "/api/hooks/does-not-exist-key", body: new { })).StatusCode);
    }

    // ── Agent API key scope ─────────────────────────────────────────────

    [Fact]
    public async Task AgentKeyScope_OnlyExactKeyAccepted_SessionTokenIsNotAKey()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Get, "/api/agent/manifest")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Get, "/api/agent/manifest",
            configure: req => req.Headers.TryAddWithoutValidation(
                "X-Api-Key", "wrong-key"))).StatusCode);

        string adminA = await AdminAAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Get, "/api/agent/manifest",
            configure: req => req.Headers.TryAddWithoutValidation(
                "X-Api-Key", adminA))).StatusCode);
        // Session Bearer alone does not unlock the Agent API.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
            HttpMethod.Get, "/api/agent/manifest", adminA)).StatusCode);

        HttpResponseMessage ok = await SendAsync(
            HttpMethod.Get, "/api/agent/manifest",
            configure: req => req.Headers.TryAddWithoutValidation(
                "X-Api-Key", SecurityFactory.ApiKey));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    // ── Expression sandbox ──────────────────────────────────────────────

    [Theory]
    [InlineData("process.env")]
    [InlineData("require('fs').readFileSync('/etc/passwd','utf8')")]
    [InlineData("this.constructor.constructor('return process')()")]
    [InlineData("while(true){}")]
    public async Task ExpressionSandbox_CodeNodeCannotEscapeOrHang(string expression)
    {
        string adminA = await AdminAAsync();
        JsonElement graph = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            workflow = "sandbox-probe",
            metadata = new { templateType = "automation" },
            nodes = new object[]
            {
                new { id = "start", type = "trigger", label = "Start", order = 1, config = new { triggerKind = "manual" } },
                new { id = "c", type = "code", label = "Code", order = 2,
                      config = new { expression } },
                new { id = "end", type = "end", label = "End", order = 3, config = new { } }
            },
            edges = new[]
            {
                new { from = "start", to = "c", kind = "dependsOn" },
                new { from = "c", to = "end", kind = "dependsOn" }
            }
        })).RootElement.Clone();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        HttpResponseMessage res = await _client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post,
                "/api/studio/workflows/simulate-generic")
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", adminA) },
                Content = JsonContent.Create(new
                {
                    graph, tenantId = PersonaAdapter.TenantA, entity = "orders",
                    operation = "Create", record = new { total = 10 }
                })
            }, cts.Token);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        string body = await BodyAsync(res);
        Assert.DoesNotContain("root:", body);
        Assert.DoesNotContain(SecurityFactory.ApiKey, body);
        Assert.DoesNotContain(SecurityFactory.AuthSigningKey, body);
    }

    // ── MSEC303 per-token revocation ────────────────────────────────────

    [Fact]
    public async Task Msec303_RevokedSessionToken_Rejected_OtherSessionStillWorks()
    {
        string revoked = await AdminAAsync();
        string other = await AdminAAsync();
        Assert.NotEqual(revoked, other);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", revoked)).StatusCode);

        // Revoke exactly the first token's jti in the app's real
        // ITokenRevocationStore (same store PersonaTokenMinter uses).
        string payload = revoked.Split('.')[1];
        payload = payload.Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using JsonDocument doc = JsonDocument.Parse(Convert.FromBase64String(payload));
        string jti = doc.RootElement.GetProperty("jti").GetString()!;
        var store = factory.Services
            .GetRequiredService<Muonroi.Auth.Jwt.ITokenRevocationStore>();
        store.Revoke(jti, DateTime.UtcNow.AddHours(12));

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", revoked)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Get, "/api/api-keys", revoked)).StatusCode);
        // Per-token, not per-user: the second session is untouched.
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Get, "/api/auth/me", other)).StatusCode);

        // Evidence for the 4 documented MSEC303 model mismatches in the
        // full audit: capabilities / cep-status / rulesets are PUBLIC
        // endpoints - anonymous gets the same 200, and a revoked token
        // is pinned back to the public seed tenant, never its own.
        foreach (string path in new[]
                 {
                     "/api/rule-depth/capabilities", "/api/rule-depth/cep/status",
                     "/api/rule-depth/rulesets"
                 })
        {
            Assert.Equal(HttpStatusCode.OK,
                (await SendAsync(HttpMethod.Get, path)).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await SendAsync(HttpMethod.Get, path, revoked)).StatusCode);
        }
        HttpResponseMessage rulesets = await SendAsync(
            HttpMethod.Get, "/api/rule-depth/rulesets", revoked);
        string rulesetsBody = await BodyAsync(rulesets);
        Assert.Contains("\"tenantId\":\"default\"", rulesetsBody);
        Assert.DoesNotContain(PersonaAdapter.TenantA, rulesetsBody);
    }

    // ── Quota race ──────────────────────────────────────────────────────

    [Fact]
    public async Task QuotaRace_ParallelRegisters_NeverExceedFreeUserLimit()
    {
        string tenant = $"sec-quota-{Guid.NewGuid():N}"[..20];
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Shops.Add(new Shop
            {
                TenantId = tenant, ShopName = "Quota Race", Edition = "Free"
            });
            await db.SaveChangesAsync();
        }

        // Free plan: max 3 users. Fire 12 parallel registrations.
        Task<HttpResponseMessage>[] attempts = Enumerable.Range(0, 12)
            .Select(i => SendAsync(HttpMethod.Post, "/api/auth/register", body: new
            {
                email = $"quota-{i}-{tenant}@security.test",
                password = "Security@12345", displayName = $"Quota {i}",
                tenantId = tenant
            })).ToArray();
        HttpResponseMessage[] results = await Task.WhenAll(attempts);
        int created = results.Count(r => r.StatusCode == HttpStatusCode.Created);

        using IServiceScope verifyScope = factory.Services.CreateScope();
        AppDbContext verifyDb =
            verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        int users = await verifyDb.Users.CountAsync(u => u.TenantId == tenant);
        Assert.True(users <= 3,
            $"Quota race: {users} users created (HTTP 201 x{created}), Free limit is 3.");
    }
}
