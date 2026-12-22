#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests.Security;

/// <summary>
/// Wave15 Enterprise-audit demo fixes (licensed audit, 337 findings —
/// the real demo-owned ones):
///  1. MSEC101 x2 — RevokedToken persona reached agent manifest/list
///     with 200 because PersonaAdapter attached the trusted AgentApiKey
///     for the owner even when revoked. Adapter now attaches the key
///     only for a live owner session, and AgentController fails closed
///     on a dead presented session next to a valid key.
///  2. MSEC307 x2 — durable journal (Nhật ký / SystemLogs) could show
///     stack trace / exception detail to the tenant. SanitizeDetails
///     scrubs frames, exception headers and source paths at write and
///     read/export time; full detail stays in the server console log.
///  3. MSEC204 x2 — billing cancel/cancel-renewal second call 200.
///     Decision: idempotent by design (see BillingController), with
///     alreadyCancelled marker and no duplicate audit/state change.
///  4. MSEC201 — 8 concurrent quota-blocked reports threw on the
///     SQLite test host (single-writer + shared quota tracker).
///     Endpoint now serializes through QuotaGate; SQLite gets a busy
///     timeout. Postgres (live VPS) would not lock inserts out, but
///     the tracker reset still needs the gate.
/// </summary>
public sealed class Wave15EnterpriseFixTests(SecurityFactory factory)
    : IClassFixture<SecurityFactory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { HandleCookies = false });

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

    /// <summary>Dedicated tenant + Admin user so tests never poison the
    /// shared persona tenants (logout bumps SessionVersion, billing
    /// flips CancelAtPeriodEnd, …). Returns (tenantId, email).</summary>
    private async Task<(string Tenant, string Email)> SeedTenantAsync(
        string edition = "Free")
    {
        string tenant = $"wave15-{Guid.NewGuid():N}"[..24];
        string email = $"{tenant}@security.test";
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Shops.Add(new Shop
        {
            TenantId = tenant, ShopName = tenant, Edition = edition
        });
        db.Users.Add(new AppUser
        {
            Email = email, DisplayName = email, TenantId = tenant,
            Role = Permissions.RoleAdmin,
            PasswordHash = PasswordHasher.Hash(PersonaAdapter.Password)
        });
        await db.SaveChangesAsync();
        return (tenant, email);
    }

    private async Task<string> LoginAsync(string email)
    {
        HttpResponseMessage res = await SendAsync(HttpMethod.Post,
            "/api/auth/login",
            body: new { email, password = PersonaAdapter.Password });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
    }

    private async Task<int> AuditCountAsync(string tenant, string action)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AuditLogs.CountAsync(
            a => a.TenantId == tenant && a.Action == action);
    }

    // ── 1. MSEC101: revoked session must not unlock the Agent API ──────

    [Fact]
    public async Task Msec101_RevokedSessionWithAgentKey_Rejected401()
    {
        var (_, email) = await SeedTenantAsync();
        string token = await LoginAsync(email);

        // Key alone (normal agent shape) and live session + key: 200.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Get, "/api/agent/manifest",
            configure: req => req.Headers.TryAddWithoutValidation(
                "X-Api-Key", SecurityFactory.ApiKey))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Get, "/api/agent/manifest", token,
            configure: req => req.Headers.TryAddWithoutValidation(
                "X-Api-Key", SecurityFactory.ApiKey))).StatusCode);

        // Logout revokes the presented jti (per-token revocation).
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(
            HttpMethod.Post, "/api/auth/logout", token, new { })).StatusCode);

        // Post-revoke replay next to a VALID key: 401 on manifest + list.
        foreach (string path in new[] { "/api/agent/manifest", "/api/agent/workflows" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(
                HttpMethod.Get, path, token,
                configure: req => req.Headers.TryAddWithoutValidation(
                    "X-Api-Key", SecurityFactory.ApiKey))).StatusCode);
    }

    [Fact]
    public async Task Msec101_CraftedJwtWithAgentKey_Rejected401Not500()
    {
        // QA wave15 C1: crafted payloads used to throw
        // InvalidOperationException (GetString on a number / TryGetProperty
        // on an array root) out of PresentedSessionIsDead -> 500. They
        // must fail closed with 401 even next to a VALID AgentApiKey.
        static string B64(string json) => Convert.ToBase64String(
                System.Text.Encoding.UTF8.GetBytes(json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string header = B64("""{"alg":"HS256","typ":"JWT"}""");
        string[] craftedPayloads =
        [
            """{"iss":123,"scope":"user-session"}""",
            """[1,2]""",
            """{"iss":"muonroi-rule-engine","scope":123}""",
            """"just-a-string"""",
        ];
        foreach (string payload in craftedPayloads)
        {
            string token = $"{header}.{B64(payload)}.AAAA";
            HttpResponseMessage res = await SendAsync(
                HttpMethod.Get, "/api/agent/manifest", token,
                configure: req => req.Headers.TryAddWithoutValidation(
                    "X-Api-Key", SecurityFactory.ApiKey));
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
    }

    [Fact]
    public async Task Msec102_ZeroPermissionUser_CaptureAndQuotaBlocked_Forbidden403()
    {
        // Licensed audit wave15: both endpoints declare workflows.manage
        // but only resolved tenant scope, so a zero-permission session
        // could overwrite the golden baseline / write quota audit rows.
        var (tenant, _) = await SeedTenantAsync();
        string email = $"{tenant}-noperm@security.test";
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider
                .GetRequiredService<AppDbContext>();
            db.Users.Add(new AppUser
            {
                Email = email, DisplayName = email, TenantId = tenant,
                Role = Permissions.RoleUser, PermissionsJson = "[]",
                PasswordHash = PasswordHasher.Hash(PersonaAdapter.Password)
            });
            await db.SaveChangesAsync();
        }
        string token = await LoginAsync(email);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/studio/golden-orders/capture", token,
            new { tenantId = tenant })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(
            HttpMethod.Post, "/api/studio/workflows/quota-blocked", token,
            new { tenantId = tenant, actionLabel = "Tạo quy trình mới" }))
            .StatusCode);
    }

    [Fact]
    public async Task Msec101_PersonaAdapter_RevokedOwnerGetsNoAgentKey()
    {
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider
                .GetRequiredService<AppDbContext>();
            await PersonaAdapter.SeedAsync(db);
        }
        HttpClient personaClient = factory.CreateDefaultClient(
            new PersonaAdapterHandler(factory.Services));

        string PersonaJwt(string jti) => CraftPersonaJwt(jti);

        // Live owner persona: adapter attaches the key -> 200.
        using (var req = new HttpRequestMessage(
                   HttpMethod.Get, "/api/agent/manifest"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", PersonaJwt(Guid.NewGuid().ToString("N")));
            Assert.Equal(HttpStatusCode.OK,
                (await personaClient.SendAsync(req)).StatusCode);
        }

        // Revoked owner persona (minter pre-registers the jti): adapter
        // must NOT attach the key, and the dead session gets 401.
        string revokedJti = Guid.NewGuid().ToString("N");
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider
                .GetRequiredService<Muonroi.Auth.Jwt.ITokenRevocationStore>();
            store.Revoke(revokedJti, DateTime.UtcNow.AddHours(1));
        }
        foreach (string path in new[] { "/api/agent/manifest", "/api/agent/workflows" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", PersonaJwt(revokedJti));
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await personaClient.SendAsync(req)).StatusCode);
        }
    }

    private static string CraftPersonaJwt(string jti)
    {
        static string B64(object value) => Convert.ToBase64String(
                JsonSerializer.SerializeToUtf8Bytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        long exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        return B64(new { alg = "HS256", typ = "JWT" }) + "." + B64(new
        {
            sub = PersonaAdapter.UserA,
            tenant_id = PersonaAdapter.TenantA,
            permission = new[] { "agent.api-key" },
            jti,
            exp
        }) + ".persona-signature-not-verified-by-adapter";
    }

    // ── 2. MSEC307: journal must not expose stack / exception detail ───

    private const string StackSample =
        "wave15stack Lỗi khi chạy quy trình | System.InvalidOperationException: " +
        "Sequence contains no elements\n" +
        "   at MuonroiRuleEngine.Api.Services.WorkflowRunService.RunAsync() " +
        "in /srv/app/Services/WorkflowRunService.cs:line 123\n" +
        "   at MuonroiRuleEngine.Api.Controllers.StudioController.Run() " +
        "in /srv/app/Controllers/StudioController.cs:line 45\n" +
        "--- End of stack trace from previous location ---";

    [Fact]
    public void Msec307_SanitizeDetails_StripsStackAndExceptionDetail()
    {
        string clean = AuditService.SanitizeDetails(StackSample, 2000);
        Assert.Contains("wave15stack", clean);
        Assert.DoesNotContain("InvalidOperationException", clean);
        Assert.DoesNotContain("at MuonroiRuleEngine", clean);
        Assert.DoesNotContain(".cs:line", clean);
        Assert.DoesNotContain("End of stack trace", clean);
        Assert.DoesNotContain("/srv/app", clean);

        // Plain Vietnamese audit text is untouched.
        Assert.Equal("Huỷ gia hạn gói Pro; dùng tới hết kỳ.",
            AuditService.SanitizeDetails("Huỷ gia hạn gói Pro; dùng tới hết kỳ."));

        // Framework categories/messages must not fingerprint the stack
        // in the tenant journal (MSEC307 licensed-audit finding).
        Assert.Equal("Hệ thống", AuditService.SanitizeCategory(
            "Microsoft.AspNetCore.Hosting.Diagnostics"));
        Assert.Equal("Hệ thống", AuditService.SanitizeCategory(
            "Microsoft.EntityFrameworkCore.Database.Command"));
        Assert.Equal("WorkflowRunService", AuditService.SanitizeCategory(
            "MuonroiRuleEngine.Api.WorkflowRunService"));
        string frameworkMsg = AuditService.SanitizeDetails(
            "Request failed Microsoft.AspNetCore.Hosting.Diagnostics " +
            "System.InvalidOperationException StackTrace", 2000);
        Assert.DoesNotContain("Microsoft.AspNetCore", frameworkMsg);
        Assert.DoesNotContain("StackTrace", frameworkMsg);
    }

    [Fact]
    public async Task Msec307_JournalAndExport_DoNotLeakStackTrace()
    {
        var (tenant, email) = await SeedTenantAsync();
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider
                .GetRequiredService<AppDbContext>();
            // Simulate a pre-fix row already carrying a stack trace:
            // read/export scrubbing must still protect the tenant.
            db.SystemLogs.Add(new SystemLogEntry
            {
                TenantId = tenant, Level = "Error",
                Category = "MuonroiRuleEngine.Api.WorkflowRunService",
                Message = StackSample, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        string token = await LoginAsync(email);
        foreach (string path in new[]
                 {
                     "/api/studio/logs?type=system&q=wave15stack",
                     "/api/studio/logs/export?format=json&type=system&q=wave15stack",
                     "/api/studio/logs/export?format=csv&type=system&q=wave15stack"
                 })
        {
            HttpResponseMessage res = await SendAsync(HttpMethod.Get, path, token);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            string raw = await res.Content.ReadAsStringAsync();
            Assert.Contains("wave15stack", raw);
            Assert.DoesNotContain("InvalidOperationException", raw);
            Assert.DoesNotContain("at MuonroiRuleEngine", raw);
            Assert.DoesNotContain(".cs:line", raw);
            Assert.DoesNotContain("End of stack trace", raw);
        }
    }

    // ── 3. MSEC204: billing cancel is idempotent, consistently ────────

    [Fact]
    public async Task Msec204_CancelRenewal_IdempotentSecondCall200NoDuplicateAudit()
    {
        var (tenant, email) = await SeedTenantAsync();
        string token = await LoginAsync(email);

        HttpResponseMessage first = await SendAsync(
            HttpMethod.Post, "/api/billing/cancel-renewal", token, new { });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        JsonElement firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(firstBody.GetProperty("alreadyCancelled").GetBoolean());
        Assert.True(firstBody.GetProperty("subscription")
            .GetProperty("cancelAtPeriodEnd").GetBoolean());

        HttpResponseMessage second = await SendAsync(
            HttpMethod.Post, "/api/billing/cancel-renewal", token, new { });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        JsonElement secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(secondBody.GetProperty("alreadyCancelled").GetBoolean());
        Assert.True(secondBody.GetProperty("subscription")
            .GetProperty("cancelAtPeriodEnd").GetBoolean());

        Assert.Equal(1, await AuditCountAsync(tenant, "billing.cancel_renewal"));
    }

    [Fact]
    public async Task Msec204_Cancel_IdempotentSecondCall200NoDuplicateAudit()
    {
        var (tenant, email) = await SeedTenantAsync();
        string token = await LoginAsync(email);

        HttpResponseMessage first = await SendAsync(
            HttpMethod.Post, "/api/billing/cancel", token, new { });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        JsonElement firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(firstBody.GetProperty("alreadyCancelled").GetBoolean());
        Assert.True(firstBody.GetProperty("cancelAtPeriodEnd").GetBoolean());

        HttpResponseMessage second = await SendAsync(
            HttpMethod.Post, "/api/billing/cancel", token, new { });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        JsonElement secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(secondBody.GetProperty("alreadyCancelled").GetBoolean());
        Assert.True(secondBody.GetProperty("cancelAtPeriodEnd").GetBoolean());

        Assert.Equal(1, await AuditCountAsync(tenant, "billing.cancel"));
    }

    // ── 4. MSEC201: concurrent quota-blocked reports never 5xx ────────

    [Fact]
    public async Task Msec201_QuotaBlocked_ConcurrentReports_AllSucceed()
    {
        var (tenant, email) = await SeedTenantAsync(); // Free: 5 workflows
        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider
                .GetRequiredService<AppDbContext>();
            for (int i = 1; i <= 5; i++)
                db.Workflows.Add(new WorkflowDefinition
                {
                    TenantId = tenant, Name = $"wave15-full-{i}",
                    Status = "draft", GraphJson = "{}", Version = 1,
                    CreatedBy = "user"
                });
            await db.SaveChangesAsync();
        }
        string token = await LoginAsync(email);

        // Audit's 8 concurrent reports, doubled: every one must get the
        // blocked verdict (200), none may throw / 5xx on SQLite.
        const int parallel = 16;
        HttpResponseMessage[] responses = await Task.WhenAll(
            Enumerable.Range(0, parallel).Select(_ => SendAsync(
                HttpMethod.Post, "/api/studio/workflows/quota-blocked", token,
                new
                {
                    tenantId = tenant,
                    actionLabel = "Tạo quy trình mới",
                    workflowName = "wave15-thu-sau"
                })));
        foreach (HttpResponseMessage res in responses)
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(body.GetProperty("blocked").GetBoolean());
            Assert.Equal(5, body.GetProperty("used").GetInt32());
            Assert.Equal(5, body.GetProperty("max").GetInt32());
        }
        Assert.Equal(parallel, await AuditCountAsync(tenant, "quota.blocked"));
    }
}
