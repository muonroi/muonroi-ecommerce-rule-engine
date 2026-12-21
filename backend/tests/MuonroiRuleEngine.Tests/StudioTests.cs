#pragma warning disable MBB002 // tests use JsonSerializer directly for payload shaping
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

public sealed class StudioIntegrationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<JsonElement> TemplateGraphAsync(string key)
    {
        JsonElement templates = await _client.GetFromJsonAsync<JsonElement>("/api/studio/workflow-templates");
        return templates.EnumerateArray().First(t => t.GetProperty("key").GetString() == key)
            .GetProperty("graph").Clone();
    }

    private static object VipCart() => new
    {
        tenantId = "default",
        customer = new { id = "c1", name = "An Nguyen", tier = "vip", loyaltyYears = 6 },
        items = new[] { new { sku = "SKU1", name = "Laptop", category = "electronics", unitPrice = 600_000m, quantity = 1, stock = 5 } },
        couponCode = "WELCOME10", region = "VN-HCM", country = "VN"
    };

    [Fact]
    public async Task StudioPage_HasGuideAndDemoEntryPoints()
    {
        string html = await _client.GetStringAsync("/studio.html");
        Assert.Contains("Hướng dẫn nhanh", html);
        Assert.Contains("Thử ngay", html);
        Assert.Contains("Tạo quy tắc cho dữ liệu", html);
        Assert.Contains("Chạy campaign", html);
        Assert.Contains("Thiết kế PDF", html);
        string home = await _client.GetStringAsync("/");
        Assert.Contains("/studio.html", home);
    }

    [Fact]
    public async Task Simulate_CustomDiscountNode_ChangesTotal()
    {
        JsonElement graph = await TemplateGraphAsync("pricing");
        // Inject 10% custom discount into the node config via raw JSON round-trip.
        using JsonDocument doc = JsonDocument.Parse(graph.GetRawText());
        var nodes = doc.RootElement.GetProperty("nodes").EnumerateArray()
            .Select(n => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(n.GetRawText())!).ToList();
        foreach (var node in nodes.Where(n => n["type"].GetString() == "customDiscount"))
            node["config"] = JsonDocument.Parse(
                """{"mode":"percent","value":10,"minSubtotal":0,"requiredTier":""}""").RootElement.Clone();
        var payload = new
        {
            graph = new
            {
                workflow = "ecommerce-pricing",
                nodes,
                edges = doc.RootElement.GetProperty("edges"),
                metadata = doc.RootElement.GetProperty("metadata")
            },
            request = VipCart()
        };
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/studio/workflows/simulate", payload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(432_000m, body.GetProperty("baseline").GetProperty("grandTotal").GetDecimal());
        Assert.Equal("review", body.GetProperty("baseline").GetProperty("decision").GetString());
        // 10% of 600.000đ = 60.000đ less merchandise, plus 8% tax on that
        // = 64.800đ less total.
        Assert.Equal(367_200m, body.GetProperty("result").GetProperty("grandTotal").GetDecimal());
        Assert.Equal(-64_800m, body.GetProperty("deltaVsBaseline").GetDecimal());
        Assert.True(body.GetProperty("executionOrder").GetArrayLength() >= 10);
    }

    [Fact]
    public async Task Simulate_CycleGraph_Rejected()
    {
        var graph = new
        {
            workflow = "cycle",
            nodes = new object[]
            {
                new { id = "a", type = "cart", label = "Giỏ hàng", order = 10, x = 0, y = 0, config = new { }, metadata = new { } },
                new { id = "b", type = "final", label = "Tổng kết", order = 20, x = 0, y = 0, config = new { }, metadata = new { } }
            },
            edges = new object[]
            {
                new { from = "a", to = "b", kind = "dependsOn" },
                new { from = "b", to = "a", kind = "dependsOn" }
            },
            metadata = new { templateType = "pricing" }
        };
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/studio/workflows/simulate", new { graph, request = VipCart() });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        string body = await res.Content.ReadAsStringAsync();
        Assert.Contains("cycle", body);
    }

    [Fact]
    public async Task Workflow_SavePublish_AndLoadVersion()
    {
        JsonElement graph = await TemplateGraphAsync("crud");
        string name = "Test workflow " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage created = await _client.PostAsJsonAsync("/api/studio/workflows",
            new { tenantId = "fashion-shop", name, status = "published", graph });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonElement saved = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, saved.GetProperty("version").GetInt32());

        HttpResponseMessage again = await _client.PostAsJsonAsync("/api/studio/workflows",
            new { tenantId = "fashion-shop", name, status = "draft", graph });
        JsonElement saved2 = await again.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, saved2.GetProperty("version").GetInt32());

        JsonElement versions = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/studio/workflows/versions?tenantId=fashion-shop&name={Uri.EscapeDataString(name)}");
        Assert.Equal(2, versions.GetArrayLength());
    }

    [Fact]
    public async Task DynamicCrud_PublishedRule_RejectsAndTransforms()
    {
        JsonElement graph = await TemplateGraphAsync("crud");
        string name = "CRUD rule " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage publish = await _client.PostAsJsonAsync("/api/studio/workflows",
            new { tenantId = "fashion-shop", name, status = "published", graph });
        Assert.Equal(HttpStatusCode.Created, publish.StatusCode);

        // Negative price is rejected by the validation step.
        HttpResponseMessage bad = await _client.PostAsJsonAsync(
            "/api/dynamic/products?tenantId=fashion-shop",
            new { name = "Bad", sku = "BAD1", price = -5, stock = 1, category = "general" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("Giá sản phẩm phải lớn hơn 0", await bad.Content.ReadAsStringAsync());

        // Fashion price gets +5% packing fee from the set-field step.
        HttpResponseMessage ok = await _client.PostAsJsonAsync(
            "/api/dynamic/products?tenantId=fashion-shop",
            new { name = "Áo thun nữ", sku = "AO-THUN", price = 100000, stock = 3, category = "fashion" });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        JsonElement body = await ok.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(105000m, body.GetProperty("record").GetProperty("data").GetProperty("price").GetDecimal());
        Assert.True(body.GetProperty("trace").GetArrayLength() >= 4);
    }

    [Fact]
    public async Task Campaign_Simulate_CountsVipCustomers()
    {
        JsonElement graph = await TemplateGraphAsync("campaign");
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/studio/campaigns/simulate", new { graph, tenantId = "default" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("matchedCount").GetInt32()); // 2 seeded VIP customers
        Assert.Equal(150000m, body.GetProperty("estimatedCost").GetDecimal()); // 2 * 500.000đ * 15% (VND basket)
        Assert.Equal("VIP15", body.GetProperty("couponCodePreview").GetString());
    }

    [Fact]
    public async Task PdfTemplate_SaveLoad_AndPreviewReturnsPdf()
    {
        JsonElement def = await _client.GetFromJsonAsync<JsonElement>("/api/studio/pdf-templates/default");
        JsonElement template = def.GetProperty("template");
        string name = "Mẫu test " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage saved = await _client.PostAsJsonAsync("/api/studio/pdf-templates",
            new { tenantId = "default", name, status = "published", template });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        JsonElement savedBody = await saved.Content.ReadFromJsonAsync<JsonElement>();
        int id = savedBody.GetProperty("id").GetInt32();

        JsonElement loaded = await _client.GetFromJsonAsync<JsonElement>($"/api/studio/pdf-templates/{id}");
        Assert.Equal(name, loaded.GetProperty("name").GetString());

        HttpResponseMessage preview = await _client.PostAsJsonAsync(
            "/api/studio/pdf-templates/preview", new { template, request = VipCart() });
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("application/pdf", preview.Content.Headers.ContentType?.MediaType);
        byte[] bytes = await preview.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 5_000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
    }

    [Fact]
    public async Task LicenseStatus_FreeFallback_WhenNoLicense()
    {
        JsonElement status = await _client.GetFromJsonAsync<JsonElement>("/api/license/status");
        // Test host has no license env: Free tier, still valid, app fully working.
        Assert.Equal("Free", status.GetProperty("tier").GetString());
        Assert.True(status.GetProperty("valid").GetBoolean());
    }
}

/// <summary>Fake/invalid license must not break the app (Free fallback).</summary>
public sealed class FakeLicenseFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"muonroi-test-{Guid.NewGuid():N}.db");
    private readonly string _licensePath = Path.Combine(Path.GetTempPath(), $"fake-license-{Guid.NewGuid():N}.json");
    private readonly string _keyPath = Path.Combine(Path.GetTempPath(), $"fake-key-{Guid.NewGuid():N}.pem");

    public FakeLicenseFactory()
    {
        using RSA rsa = RSA.Create(2048);
        File.WriteAllText(_keyPath, rsa.ExportSubjectPublicKeyInfoPem());
        File.WriteAllText(_licensePath, JsonSerializer.Serialize(new
        {
            LicenseId = "FAKE-TEST",
            ProjectId = "test",
            TenantId = "test",
            AllowedFeatures = new[] { "*" },
            Fingerprint = (string?)null,
            HardwareId = (string?)null,
            ServerNonce = (string?)null,
            NotBefore = DateTimeOffset.UtcNow.AddDays(-1),
            ExpiresAt = DateTimeOffset.UtcNow.AddYears(1),
            Signature = Convert.ToBase64String(new byte[256]) // invalid signature on purpose
        }));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
        builder.UseSetting("LicenseConfigs:LicenseFilePath", _licensePath);
        builder.UseSetting("LicenseConfigs:PublicKeyPath", _keyPath);
        builder.UseSetting("Schedule:Enabled", "false");
        builder.UseEnvironment("Development");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (string p in new[] { _dbPath, _licensePath, _keyPath })
            try { File.Delete(p); } catch { /* best effort */ }
    }
}

public sealed class FakeLicenseTests(FakeLicenseFactory factory) : IClassFixture<FakeLicenseFactory>
{
    [Fact]
    public async Task InvalidLicense_FallsBackToFree_AppStillWorks()
    {
        HttpClient client = factory.CreateClient();
        JsonElement status = await client.GetFromJsonAsync<JsonElement>("/api/license/status");
        Assert.False(status.GetProperty("valid").GetBoolean());
        Assert.Equal("Free", status.GetProperty("tier").GetString());
        HttpResponseMessage health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }
}

public sealed class StudioUnitTests
{
    private static (PricingRequest Req, PricingResponse Res, ShopSettings Shop) Sample(string tier, string name)
    {
        var req = new PricingRequest
        {
            Customer = new CustomerInput { Id = "c1", Name = name, Tier = tier },
            Items = [new CartItemInput { Sku = "SKU1", Name = "Laptop", UnitPrice = 600_000, Quantity = 1, Stock = 5 }],
            CouponCode = "WELCOME10"
        };
        var res = new PricingResponse
        {
            Decision = "review", Subtotal = 600_000, DiscountAmount = 150_000, CouponDiscountAmount = 50_000,
            ShippingFee = 0, TaxRate = 0.08m, TaxAmount = 32_000, GrandTotal = 432_000, Currency = "VND"
        };
        var shop = new ShopSettings("default", "Muonroi Store", "#0c6b6b", "VND", 500_000, 0.4m, 60);
        return (req, res, shop);
    }

    [Fact]
    public void PdfTemplate_ConditionalBadge_VipOnly()
    {
        PdfTemplate template = StudioDefaults.DefaultPdfTemplate();
        var (vipReq, vipRes, shop) = Sample("vip", "An");
        string vipHtml = StudioPdfRenderer.BuildHtml(template, vipReq, vipRes, shop);
        Assert.Contains("VIP", vipHtml); // badge text (diacritics are HTML-encoded)

        var (stdReq, stdRes, _) = Sample("standard", "Binh");
        string stdHtml = StudioPdfRenderer.BuildHtml(template, stdReq, stdRes, shop);
        Assert.DoesNotContain("VIP", stdHtml);
    }

    [Fact]
    public void PdfTemplate_VariableSubstitution_IsEscaped()
    {
        PdfTemplate template = StudioDefaults.DefaultPdfTemplate();
        var (req, res, shop) = Sample("vip", "<script>alert(1)</script>");
        string html = StudioPdfRenderer.BuildHtml(template, req, res, shop);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void WorkflowValidation_TopologicalOrder_AndCycle()
    {
        WorkflowGraph graph = StudioDefaults.DefaultWorkflow();
        var (errors, _, ordered) = WorkflowSimulationService.ValidateAndOrder(graph);
        Assert.Empty(errors);
        Assert.Equal("cart", ordered[0].Id);
        Assert.True(ordered.FindIndex(n => n.Id == "final") >
                    ordered.FindIndex(n => n.Id == "coupon"));

        graph.Edges.Add(new WorkflowEdge { From = "pdf", To = "cart" });
        var (cycleErrors, _, _) = WorkflowSimulationService.ValidateAndOrder(graph);
        Assert.Contains(cycleErrors, e => e.Code == "cycle");
    }
}
