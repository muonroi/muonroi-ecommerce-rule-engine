#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Phase 0/3 UI contract + activation (docs/UI-ENGINE-UPGRADE-PLAN.md):
/// contract shape/ports/ETag, agent manifest contract fields, and the
/// soft-downgrade activation token in Free mode (ApiFactory has no license;
/// Phase3Factory provides the AgentApiKey for the manifest).
/// </summary>
public sealed class UiContractActivationTests(ApiFactory factory, Phase3Factory agentFactory)
    : IClassFixture<ApiFactory>, IClassFixture<Phase3Factory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<JsonElement> ContractAsync() =>
        await _client.GetFromJsonAsync<JsonElement>("/api/ui/contract");

    private static JsonElement Node(JsonElement contract, string type) =>
        contract.GetProperty("nodes").EnumerateArray()
            .First(n => n.GetProperty("type").GetString() == type);

    [Fact]
    public async Task Contract_Has33Nodes_WithPortsAndBilingualMetadata()
    {
        JsonElement contract = await ContractAsync();
        Assert.Equal("1.0", contract.GetProperty("contractVersion").GetString());
        Assert.Equal("muonroi-ecommerce-rule-engine", contract.GetProperty("appId").GetString());
        // generatedAt is ISO-8601 UTC ending in "Z" (not "+00:00").
        string generatedAt = contract.GetProperty("generatedAt").GetString()!;
        Assert.EndsWith("Z", generatedAt);
        Assert.Equal(33, contract.GetProperty("nodes").GetArrayLength());
        Assert.Equal(NodeCatalog.All.Length, contract.GetProperty("nodes").GetArrayLength());

        // Branch node: two outputs labelled Đúng/Sai (vi) + True/False (en).
        JsonElement condition = Node(contract, "condition");
        JsonElement outputs = condition.GetProperty("ports").GetProperty("outputs");
        Assert.Equal(2, outputs.GetArrayLength());
        Assert.Equal("true", outputs[0].GetProperty("kind").GetString());
        Assert.Equal("Đúng", outputs[0].GetProperty("label").GetProperty("vi").GetString());
        Assert.Equal("True", outputs[0].GetProperty("label").GetProperty("en").GetString());
        Assert.Equal("false", outputs[1].GetProperty("kind").GetString());
        Assert.Equal("Sai", outputs[1].GetProperty("label").GetProperty("vi").GetString());
        Assert.Equal(1, condition.GetProperty("ports").GetProperty("inputs").GetArrayLength());

        // Triggers have no input; end/pdfOutput have no output (studio ports).
        foreach (string trigger in new[] { "trigger", "webhook-trigger", "schedule-trigger", "cart" })
            Assert.Equal(0, Node(contract, trigger).GetProperty("ports")
                .GetProperty("inputs").GetArrayLength());
        foreach (string terminal in new[] { "end", "pdfOutput" })
            Assert.Equal(0, Node(contract, terminal).GetProperty("ports")
                .GetProperty("outputs").GetArrayLength());

        // Bilingual label/group/description + config metadata.
        JsonElement http = Node(contract, "http-request");
        Assert.False(string.IsNullOrWhiteSpace(
            http.GetProperty("label").GetProperty("en").GetString()));
        Assert.Equal("Integration", http.GetProperty("group").GetProperty("en").GetString());
        JsonElement url = http.GetProperty("config").EnumerateArray()
            .First(f => f.GetProperty("key").GetString() == "url");
        Assert.True(url.GetProperty("required").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(
            url.GetProperty("label").GetProperty("en").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(
            url.GetProperty("description").GetProperty("vi").GetString()));

        // Graph schema + rules + error codes ride along.
        JsonElement schema = contract.GetProperty("graphSchema");
        Assert.Contains("json-schema.org", schema.GetProperty("$schema").GetString());
        // @muonroi/ui-engine-contract requires string[] here (its
        // loadContract validates); structured versions are *Details extras.
        Assert.True(contract.GetProperty("factRules").GetArrayLength() >= 3);
        Assert.All(contract.GetProperty("factRules").EnumerateArray(),
            r => Assert.Equal(JsonValueKind.String, r.ValueKind));
        Assert.All(contract.GetProperty("validationRules").EnumerateArray(),
            r => Assert.Equal(JsonValueKind.String, r.ValueKind));
        Assert.Contains(contract.GetProperty("validationRuleDetails").EnumerateArray(),
            r => r.GetProperty("code").GetString() == "cycle");
        string[] errorCodes = contract.GetProperty("errorCodes").EnumerateArray()
            .Select(e => e.GetProperty("code").GetString()!).ToArray();
        Assert.Equal(
            new[] { "missing-api-key", "missing-agent-api-key", "validation-failed", "not-found" },
            errorCodes);
    }

    [Fact]
    public async Task Contract_ETag_IfNoneMatch_Returns304()
    {
        HttpResponseMessage first = await _client.GetAsync("/api/ui/contract");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        string? etag = first.Headers.ETag?.Tag;
        Assert.False(string.IsNullOrWhiteSpace(etag));
        string cacheControl = first.Headers.CacheControl?.ToString() ?? "";
        Assert.Contains("private", cacheControl);
        Assert.Contains("max-age=60", cacheControl);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ui/contract");
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        HttpResponseMessage second = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Equal("", await second.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AgentManifest_ContainsContractVersionAndUrl()
    {
        HttpClient agent = agentFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/agent/manifest");
        request.Headers.Add("X-Api-Key", "test-agent-key");
        HttpResponseMessage res = await agent.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement manifest = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("1.0", manifest.GetProperty("contractVersion").GetString());
        Assert.EndsWith("/api/ui/contract",
            manifest.GetProperty("contractUrl").GetString());
        // Existing manifest shape unchanged: nodes still from NodeCatalog.
        Assert.Equal(33, manifest.GetProperty("nodes").GetArrayLength());
    }

    private static JsonElement DecodeJwtPayload(string token)
    {
        string payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.Clone();
    }

    [Fact]
    public async Task ActivationToken_FreeMode_LimitedOssToken_VerifiesAndTamperFails()
    {
        // Activation now requires login; use the seeded demo account.
        HttpResponseMessage login = await _client.PostAsJsonAsync("/api/auth/login",
            new { email = "demo@muonroi.com", password = "Demo@12345" });
        string session = (await login.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ui/activation-token");
        request.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", session);
        HttpResponseMessage res = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();

        // Soft downgrade: Free mode still gets a token, scoped ui-oss.
        Assert.True(body.GetProperty("limited").GetBoolean());
        Assert.Equal("ui-oss", body.GetProperty("scope").GetString());
        Assert.Equal("Free", body.GetProperty("tier").GetString());
        Assert.Equal("Bearer", body.GetProperty("tokenType").GetString());

        string token = body.GetProperty("token").GetString()!;
        Assert.Equal(3, token.Split('.').Length);
        JsonElement claims = DecodeJwtPayload(token);
        Assert.Equal("demo@muonroi.com", claims.GetProperty("sub").GetString());
        Assert.Equal("muonroi-rule-engine", claims.GetProperty("iss").GetString());
        Assert.Equal("default", claims.GetProperty("tenant").GetString());
        Assert.Equal("ui-oss", claims.GetProperty("scope").GetString());
        long lifetime = claims.GetProperty("exp").GetInt64() -
                        claims.GetProperty("iat").GetInt64();
        Assert.Equal(30 * 60, lifetime);

        UiActivationTokenService service =
            factory.Services.GetRequiredService<UiActivationTokenService>();
        Assert.True(service.TryVerify(token, out JsonDocument? payload));
        using (payload)
            Assert.Equal("ui-oss",
                payload!.RootElement.GetProperty("scope").GetString());

        // Tampered signature must fail verification.
        string[] parts = token.Split('.');
        char flipped = parts[2][0] == 'A' ? 'B' : 'A';
        string tampered = $"{parts[0]}.{parts[1]}.{flipped}{parts[2][1..]}";
        Assert.False(service.TryVerify(tampered, out JsonDocument? bad));
        Assert.Null(bad);
    }

    [Fact]
    public async Task ActivationStatus_Shape_NoToken()
    {
        JsonElement status = await _client.GetFromJsonAsync<JsonElement>(
            "/api/ui/activation-status");
        Assert.Equal("Free", status.GetProperty("tier").GetString());
        // No license configured: Free state is "valid" OSS, just not licensed.
        Assert.True(status.GetProperty("valid").GetBoolean());
        Assert.Equal("ui-oss", status.GetProperty("scope").GetString());
        Assert.Equal(30, status.GetProperty("expiresInMinutes").GetInt32());
        Assert.True(status.TryGetProperty("signingKeyConfigured", out JsonElement configured));
        Assert.Contains(configured.ValueKind,
            new[] { JsonValueKind.True, JsonValueKind.False });
        Assert.False(status.TryGetProperty("token", out _));
    }
}
