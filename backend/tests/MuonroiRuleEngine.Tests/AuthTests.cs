#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>User auth + activation gate: anonymous 401, wrong password,
/// register/login happy path, tenant claim in activation token.</summary>
public sealed class AuthTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static JsonElement DecodeJwtPayload(string token)
    {
        string payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.Clone();
    }

    private async Task<string> LoginDemoAsync()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("default", body.GetProperty("user").GetProperty("tenantId").GetString());
        return body.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task ActivationToken_Anonymous_401()
    {
        HttpResponseMessage res = await _client.PostAsync("/api/ui/activation-token", null);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Me_Anonymous_401_And_LoginWrongPassword_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.GetAsync("/api/auth/me")).StatusCode);
        HttpResponseMessage wrong = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "demo@muonroi.com", password = "sai-mat-khau" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        HttpResponseMessage unknown = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "khong-co@example.com", password = "Demo@12345" });
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
    }

    [Fact]
    public async Task LoginDemo_ThenActivationToken_HasTenantAndTierClaims()
    {
        string session = await LoginDemoAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ui/activation-token");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
        HttpResponseMessage res = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("default", body.GetProperty("tenant").GetString());
        JsonElement claims = DecodeJwtPayload(body.GetProperty("token").GetString()!);
        Assert.Equal("default", claims.GetProperty("tenant").GetString());
        Assert.Equal("demo@muonroi.com", claims.GetProperty("sub").GetString());
        Assert.Equal("Free", claims.GetProperty("tier").GetString()); // no license in tests
        Assert.Equal("ui-oss", claims.GetProperty("scope").GetString());

        // Session token must not double as an activation token and vice versa:
        // /api/auth/me rejects the activation token.
        using var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        meReq.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", body.GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(meReq)).StatusCode);
    }

    [Fact]
    public async Task Register_Login_Me_Logout_HappyPath_AndDuplicate409()
    {
        string email = $"user-{Guid.NewGuid():N}@example.com";
        HttpResponseMessage reg = await _client.PostAsJsonAsync("/api/auth/register",
            new { email, password = "MatKhau123", displayName = "Người dùng thử", tenantId = "fashion-shop" });
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
        JsonElement regBody = await reg.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("fashion-shop",
            regBody.GetProperty("user").GetProperty("tenantId").GetString());
        Assert.Contains(reg.Headers, h => h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase));

        HttpResponseMessage dup = await _client.PostAsJsonAsync("/api/auth/register",
            new { email, password = "MatKhau123" });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);

        HttpResponseMessage shortPw = await _client.PostAsJsonAsync("/api/auth/register",
            new { email = $"x-{Guid.NewGuid():N}@example.com", password = "ngan" });
        Assert.Equal(HttpStatusCode.BadRequest, shortPw.StatusCode);

        HttpResponseMessage login = await _client.PostAsJsonAsync("/api/auth/login",
            new { email, password = "MatKhau123" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string token = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;

        using var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        JsonElement me = await (await _client.SendAsync(meReq)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(email, me.GetProperty("user").GetProperty("email").GetString());

        // Activation token carries the registered user's tenant.
        using var actReq = new HttpRequestMessage(HttpMethod.Post, "/api/ui/activation-token");
        actReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        JsonElement act = await (await _client.SendAsync(actReq)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("fashion-shop",
            DecodeJwtPayload(act.GetProperty("token").GetString()!)
                .GetProperty("tenant").GetString());

        HttpResponseMessage logout = await _client.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
    }
}

/// <summary>Factory with ApiKey set so the login-or-ApiKey mutation gate is on.</summary>
public sealed class AuthzFactory : Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"muonroi-authz-{Guid.NewGuid():N}.db");
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
        builder.UseSetting("Schedule:Enabled", "false");
        builder.UseSetting("ApiKey", "test-api-key");
        builder.UseEnvironment("Development");
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }
}

/// <summary>Host/tenant + role/permission model (ASP.NET Zero pattern).</summary>
public sealed class RolePermissionTests(AuthzFactory factory) : IClassFixture<AuthzFactory>
{
    // No cookie jar: each call must present its Bearer explicitly.
    private readonly HttpClient _client = factory.CreateClient(
        new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { HandleCookies = false });

    private async Task<string> LoginAsync(string email, string password)
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/auth/login",
            new { email, password });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string? token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(req);
    }

    [Fact]
    public async Task DemoIsTenantAdmin_HostAdminListsTenants_Others403()
    {
        string demo = await LoginAsync("demo@muonroi.com", "Demo@12345");
        JsonElement me = await (await GetAsync("/api/auth/me", demo))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Admin", me.GetProperty("user").GetProperty("role").GetString());
        Assert.Contains("campaigns.manage",
            me.GetProperty("user").GetProperty("permissions").EnumerateArray()
                .Select(p => p.GetString()));

        // Tenant admin cannot list tenants; host admin can (with edition).
        Assert.Equal(HttpStatusCode.Forbidden,
            (await GetAsync("/api/admin/tenants", demo)).StatusCode);
        string host = await LoginAsync("host@muonroi.com", "Host@12345");
        HttpResponseMessage tenantsRes = await GetAsync("/api/admin/tenants", host);
        Assert.Equal(HttpStatusCode.OK, tenantsRes.StatusCode);
        JsonElement tenants = await tenantsRes.Content.ReadFromJsonAsync<JsonElement>();
        JsonElement def = tenants.EnumerateArray()
            .First(t => t.GetProperty("tenantId").GetString() == "default");
        Assert.True(def.TryGetProperty("edition", out _));
        Assert.True(def.GetProperty("userCount").GetInt32() >= 1);

        // Tenant admin lists own users; anonymous gets 401.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/api/admin/users", demo)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await GetAsync("/api/admin/users", null)).StatusCode);
    }

    [Fact]
    public async Task PlainUser_LimitedPermissions_CampaignRun403_Users403_DashboardOk()
    {
        string email = $"plain-{Guid.NewGuid():N}@example.com";
        HttpResponseMessage reg = await _client.PostAsJsonAsync("/api/auth/register",
            new { email, password = "MatKhau123" });
        JsonElement regBody = await reg.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("User", regBody.GetProperty("user").GetProperty("role").GetString());
        string token = regBody.GetProperty("token").GetString()!;

        Assert.Equal(HttpStatusCode.Forbidden,
            (await GetAsync("/api/admin/users", token)).StatusCode);

        using var campaign = new HttpRequestMessage(HttpMethod.Post, "/api/studio/campaigns/run");
        campaign.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        campaign.Content = JsonContent.Create(new { });
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(campaign)).StatusCode);

        // Anonymous mutation is 401 (gate on via ApiKey), dashboard works for User.
        HttpResponseMessage anon = await _client.PostAsJsonAsync("/api/studio/campaigns/run", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        HttpResponseMessage dash = await GetAsync("/api/admin/dashboard", token);
        Assert.Equal(HttpStatusCode.OK, dash.StatusCode);
        JsonElement dashBody = await dash.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("default", dashBody.GetProperty("tenantId").GetString());
        Assert.True(dashBody.GetProperty("counts").TryGetProperty("workflows", out _));
        Assert.True(dashBody.TryGetProperty("licenseTier", out _));
    }

    [Fact]
    public async Task ActivationToken_CarriesRolePermissionsEdition()
    {
        string demo = await LoginAsync("demo@muonroi.com", "Demo@12345");
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/ui/activation-token");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", demo);
        JsonElement body = await (await _client.SendAsync(req))
            .Content.ReadFromJsonAsync<JsonElement>();
        string payload = body.GetProperty("token").GetString()!.Split('.')[1]
            .Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        JsonElement claims = JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement;
        Assert.Equal("Admin", claims.GetProperty("role").GetString());
        Assert.Contains("users.manage", claims.GetProperty("permissions")
            .EnumerateArray().Select(p => p.GetString()));
        Assert.True(claims.TryGetProperty("edition", out _));
    }
}
