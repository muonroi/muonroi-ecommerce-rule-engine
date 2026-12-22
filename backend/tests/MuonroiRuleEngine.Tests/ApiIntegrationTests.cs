using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace MuonroiRuleEngine.Tests;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"muonroi-test-{Guid.NewGuid():N}.db");
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
        builder.UseSetting("Schedule:Enabled", "false");
        builder.UseSetting("RuleStore:RootPath",
            Path.Combine(Path.GetTempPath(), $"muonroi-rulesets-{Guid.NewGuid():N}"));
        builder.UseEnvironment("Development");
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }
}

public sealed class ApiIntegrationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static object VipOrder() => new
    {
        tenantId = "default",
        customer = new { id = "c1", name = "An Nguyen", tier = "vip", loyaltyYears = 6 },
        items = new[] { new { sku = "SKU1", name = "Laptop", category = "electronics", unitPrice = 600_000m, quantity = 1, stock = 5 } },
        couponCode = "WELCOME10", region = "VN-HCM", country = "VN"
    };

    [Fact]
    public async Task Health_Ok()
    {
        HttpResponseMessage res = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Root_ServesWebUi()
    {
        HttpResponseMessage res = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
        string html = await res.Content.ReadAsStringAsync();
        Assert.Contains("Muonroi Studio — Quy tắc tính giá", html);
    }

    [Fact]
    public async Task Catalog_ContainsCompiledAndGeneratedRules()
    {
        JsonElement catalog = await _client.GetFromJsonAsync<JsonElement>("/api/rules/catalog");
        string[] codes = catalog.EnumerateArray().Select(e => e.GetProperty("code").GetString()!).ToArray();
        Assert.Contains("CART_VALIDATION", codes);
        Assert.Contains("LOYALTY_DISCOUNT", codes); // source-generated
        Assert.Contains("DECISION_TABLE_PRICING", codes);
        Assert.Contains("FINAL_PRICING", codes);
        Assert.Contains("AUTO_PROMOTION", codes); // P5-A no-code promotions
        Assert.Equal(11, codes.Length);
    }

    [Fact]
    public async Task Quote_VipOrder_ReviewsAtVndThresholdWithExpectedTotal()
    {
        // Sample order 600.000đ crosses the 500.000đ manual-review
        // threshold (pre-discount subtotal), even though discounts bring
        // the payable total to 432.000đ.
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/pricing/quote", VipOrder());
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("review", body.GetProperty("decision").GetString());
        Assert.Equal("VND", body.GetProperty("currency").GetString());
        Assert.Equal(432_000m, body.GetProperty("grandTotal").GetDecimal());
        Assert.Equal(50_000m, body.GetProperty("couponDiscountAmount").GetDecimal());
        string reasons = string.Join("\n", body.GetProperty("reasons")
            .EnumerateArray().Select(r => r.GetString()));
        Assert.Contains("600.000đ", reasons);
        Assert.Contains("500.000đ", reasons);
        Assert.DoesNotContain("USD", reasons);
        Assert.DoesNotContain("row ", reasons);
        Assert.Equal(0.25m, body.GetProperty("totalDiscountRate").GetDecimal());
        Assert.Equal(11, body.GetProperty("trace").GetArrayLength()); // + AUTO_PROMOTION (P5-A)
        Assert.All(body.GetProperty("trace").EnumerateArray(),
            t => Assert.True(t.GetProperty("isSuccess").GetBoolean()));
    }

    [Fact]
    public async Task Quote_UnitPriceAboveOneMillionVnd_AcceptedWholeDong()
    {
        // QA M2/M3: VND unit prices routinely exceed 1.000.000đ (cap is now
        // 1 tỷ) and every money field is whole đồng, never decimals.
        var order = new
        {
            tenantId = "default",
            customer = new { id = "c-big", name = "Big", tier = "vip", loyaltyYears = 6 },
            items = new[] { new { sku = "SKU-BIG", name = "Xe máy", category = "general", unitPrice = 25_999_999m, quantity = 1, stock = 2 } },
            couponCode = "WELCOME10", region = "VN-HCM", country = "VN"
        };
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/pricing/quote", order);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        foreach (string field in new[]
                 { "subtotal", "discountAmount", "couponDiscountAmount", "merchandiseTotal",
                   "shippingFee", "taxAmount", "grandTotal" })
        {
            decimal value = body.GetProperty(field).GetDecimal();
            Assert.True(value == decimal.Truncate(value), $"{field}={value} must be whole đồng");
        }
    }

    [Fact]
    public async Task Quote_UnitPriceAboveOneBillionVnd_VietnameseValidationError()
    {
        var order = new
        {
            tenantId = "default",
            customer = new { id = "c-huge", name = "Huge", tier = "standard" },
            items = new[] { new { sku = "SKU-HUGE", name = "Nhà", category = "general", unitPrice = 2_000_000_000m, quantity = 1, stock = 1 } },
            region = "VN-HCM", country = "VN"
        };
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/pricing/quote", order);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        string body = await res.Content.ReadAsStringAsync();
        Assert.Contains("Đơn giá phải từ 0 đến 1.000.000.000đ", body);
    }

    [Fact]
    public async Task Order_OutOfStock_Rejects()
    {
        var order = new
        {
            tenantId = "default",
            customer = new { id = "c2", name = "Binh", tier = "standard" },
            items = new[] { new { sku = "SKU9", name = "Phone", category = "electronics", unitPrice = 300_000m, quantity = 2, stock = 1 } },
            region = "VN-HN", country = "VN"
        };
        JsonElement body = await (await _client.PostAsJsonAsync("/api/orders/evaluate", order))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("reject", body.GetProperty("decision").GetString());
    }

    [Fact]
    public async Task Order_CouponAbuseAndVelocity_GoesToReview()
    {
        var order = new
        {
            tenantId = "default",
            customer = new
            {
                id = "c3", name = "Risky", tier = "standard",
                ordersLastHour = 12, failedPayments24h = 4, couponUses24h = 9
            },
            items = new[] { new { sku = "SKU2", name = "Watch", category = "fashion", unitPrice = 800_000m, quantity = 1, stock = 3 } },
            couponCode = "SALE20", region = "INTL", country = "US"
        };
        JsonElement body = await (await _client.PostAsJsonAsync("/api/orders/evaluate", order))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("review", body.GetProperty("decision").GetString());
        Assert.True(body.GetProperty("riskScore").GetInt32() >= 60);
    }

    [Fact]
    public async Task Quote_UnknownTenant_BadRequest()
    {
        var order = new
        {
            tenantId = "no-such-shop",
            customer = new { id = "c1", name = "An", tier = "vip" },
            items = new[] { new { sku = "S", name = "X", category = "general", unitPrice = 10m, quantity = 1, stock = 1 } }
        };
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/pricing/quote", order);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Quote_EmptyItems_ValidationError()
    {
        var order = new
        {
            tenantId = "default",
            customer = new { id = "c1", name = "An", tier = "vip" },
            items = Array.Empty<object>()
        };
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/pricing/quote", order);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task DecisionTable_ExecuteEndpoint()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/decision-tables/shipping-pricing/execute",
            new { inputs = new Dictionary<string, object> { ["region"] = "INTL", ["subtotal"] = 100 } });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        JsonElement body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("matched").GetBoolean());
        Assert.Equal("intl-paid", body.GetProperty("matchedRowIds")[0].GetString());
    }

    [Fact]
    public async Task Promotion_CreateNewVersion_ThenApply()
    {
        var promo = new
        {
            tenantId = "default", code = "TEST25", description = "test", discountType = "Percent",
            value = 0.25m, maxDiscountAmount = (decimal?)null, minSubtotal = 0m,
            requiredTier = (string?)null, category = (string?)null,
            startsAt = (DateTimeOffset?)null, endsAt = (DateTimeOffset?)null, isActive = true
        };
        HttpResponseMessage created = await _client.PostAsJsonAsync("/api/rule-definitions", promo);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var order = new
        {
            tenantId = "default",
            customer = new { id = "c9", name = "Test", tier = "standard" },
            items = new[] { new { sku = "SKU3", name = "Bag", category = "fashion", unitPrice = 100m, quantity = 1, stock = 9 } },
            couponCode = "TEST25", region = "VN-HCM", country = "VN"
        };
        JsonElement body = await (await _client.PostAsJsonAsync("/api/pricing/quote", order))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(25.00m, body.GetProperty("couponDiscountAmount").GetDecimal());

        JsonElement versions = await _client.GetFromJsonAsync<JsonElement>("/api/rule-definitions/TEST25/versions");
        Assert.True(versions.GetArrayLength() >= 1);
    }

    [Fact]
    public async Task Executions_ArePersisted()
    {
        await _client.PostAsJsonAsync("/api/pricing/quote", VipOrder());
        JsonElement body = await _client.GetFromJsonAsync<JsonElement>("/api/executions?tenantId=default&pageSize=5");
        Assert.True(body.GetProperty("total").GetInt32() >= 1);
    }

    [Theory]
    [InlineData("/api/pdf/invoice")]
    [InlineData("/api/pdf/quotation")]
    [InlineData("/api/pdf/decision-report")]
    public async Task PdfEndpoints_ReturnRealPdf(string url)
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync(url, VipOrder());
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/pdf", res.Content.Headers.ContentType?.MediaType);
        byte[] bytes = await res.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 5_000, $"PDF too small: {bytes.Length} bytes");
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.True(res.Headers.Contains("X-Pdf-Page-Count"));
    }
    [Fact]
    public async Task UiEngineManifest_DeclaresScreensAndLicensedSwapIns()
    {
        var json = await _client.GetStringAsync("/api/v1/auth/ui-engine/current");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("mui.engine.v2", doc.RootElement.GetProperty("schema").GetString());
        Assert.True(doc.RootElement.GetProperty("screens").GetArrayLength() >= 3);
        Assert.Contains("mu-decision-table", json);
        Assert.Contains("Licensed", json);
    }

    [Fact]
    public async Task UiEngineCatalogGraph_HasNodesAndDependencyEdges()
    {
        var json = await _client.GetStringAsync("/ui-engine/catalog/graph");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(10, doc.RootElement.GetProperty("nodes").GetArrayLength());
        Assert.True(doc.RootElement.GetProperty("edges").GetArrayLength() >= 5);
    }
}
