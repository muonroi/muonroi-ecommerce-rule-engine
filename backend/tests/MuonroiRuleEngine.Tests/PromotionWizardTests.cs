using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P3 nhánh B — wizard "Tạo khuyến mãi" (SHOP-04/05/06) + clean fashion
/// seed. Preview must run the real pricing engine on 600.000đ/400.000đ
/// sample orders, list every stacked discount, keep the coupon strictly
/// opt-in, and save a short workflow that actually applies.
/// </summary>
public sealed class PromotionWizardUnitTests
{
    [Theory]
    [InlineData("percent", 0, 0, null, null)]
    [InlineData("percent", 101, 0, null, null)]
    [InlineData("fixed", 0, 0, null, null)]
    [InlineData("fixed", 600_000, 500_000, null, null)] // giảm > đơn tối thiểu
    [InlineData("percent", 10, -1, null, null)]
    [InlineData("percent", 10, 0, "mã có dấu!", null)]
    [InlineData("percent", 10, 0, null, "diamond")]
    [InlineData("bogus", 10, 0, null, null)]
    public void Normalize_RejectsInvalidInput(
        string mode, decimal value, decimal min, string? coupon, string? tier)
    {
        var (promo, errors) = PromotionWizardService.Normalize(new()
        {
            Mode = mode, Value = value, MinSubtotal = min,
            CouponCode = coupon, RequiredTier = tier
        });
        Assert.Null(promo);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void Normalize_BuildsVietnameseNameAndSummary()
    {
        var (promo, errors) = PromotionWizardService.Normalize(new()
        {
            Mode = "percent", Value = 10, MinSubtotal = 500_000
        });
        Assert.Empty(errors);
        Assert.NotNull(promo);
        Assert.Contains("giảm 10% cho đơn từ 500.000đ", promo!.Summary);
        Assert.StartsWith("Khuyến mãi: ", promo.Name);
        Assert.Equal("standard", promo.SampleTier); // P4-B: khách Thường mặc định, không giảm chồng VIP
    }

    [Fact]
    public void BuildGraph_IsShortThreeStepPricingWorkflow()
    {
        var (promo, _) = PromotionWizardService.Normalize(new()
        {
            Mode = "fixed", Value = 50_000, MinSubtotal = 300_000, RequiredTier = "gold"
        });
        var graph = PromotionWizardService.BuildGraph(promo!);
        Assert.Equal(3, graph.Nodes.Count);
        Assert.Equal(["cart", "customDiscount", "final"],
            graph.Nodes.Select(n => n.Type).ToArray());
        Assert.Equal("pricing", graph.Metadata["templateType"]);
        var node = graph.Nodes[1];
        Assert.Equal("fixed", node.Config["mode"].GetString());
        Assert.Equal(50_000m, node.Config["value"].GetDecimal());
        Assert.Equal("gold", node.Config["requiredTier"].GetString());
    }

    [Fact]
    public void BuildGraph_CouponMode_CarriesCouponNodeWithExactCode()
    {
        var (promo, _) = PromotionWizardService.Normalize(new()
        {
            Mode = "percent", Value = 15, CouponCode = " sale15 "
        });
        var graph = PromotionWizardService.BuildGraph(promo!);
        Assert.Equal("coupon", graph.Nodes[1].Type);
        Assert.Equal("SALE15", graph.Nodes[1].Config["code"].GetString());
    }
}

public sealed class PromotionWizardApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<JsonElement> PreviewAsync(object body)
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/studio/promotion-wizard/preview", body);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static JsonElement Sample(JsonElement preview, decimal subtotal) =>
        preview.GetProperty("samples").EnumerateArray()
            .Single(s => s.GetProperty("subtotal").GetDecimal() == subtotal);

    [Fact]
    public async Task Preview_Percent10Min500k_ListsEveryStackedDiscount()
    {
        JsonElement preview = await PreviewAsync(new
        {
            tenantId = "default", mode = "percent", value = 10,
            minSubtotal = 500_000, sampleTier = "vip"
        });
        JsonElement big = Sample(preview, 600_000m);
        Assert.True(big.GetProperty("wizardApplied").GetBoolean());
        Assert.Equal(60_000m, big.GetProperty("wizardAmount").GetDecimal());
        // VIP 15% + bảng quyết định 5% + thân thiết 5% chồng lên wizard.
        var stacking = big.GetProperty("stacking").EnumerateArray().ToList();
        Assert.Equal(150_000m, big.GetProperty("stackingTotal").GetDecimal());
        Assert.Contains(stacking, s => s.GetProperty("code").GetString() == "tier-discount"
            && s.GetProperty("amount").GetDecimal() == 90_000m);
        Assert.Contains(stacking, s => s.GetProperty("code").GetString() == "decision-table-discount"
            && s.GetProperty("amount").GetDecimal() == 30_000m);
        Assert.Contains(stacking, s => s.GetProperty("code").GetString() == "loyalty-discount"
            && s.GetProperty("amount").GetDecimal() == 30_000m);
        string warning = string.Join(" ", big.GetProperty("warnings")
            .EnumerateArray().Select(w => w.GetString()));
        Assert.Contains("Cảnh báo giảm chồng", warning);
        Assert.Contains("90.000đ", warning);
        // Tiền hàng 600 − 150 − 60 = 390; thuế 8% = 31.200; tổng 421.200.
        Assert.Equal(390_000m, big.GetProperty("merchandiseTotal").GetDecimal());
        Assert.Equal(421_200m, big.GetProperty("grandTotal").GetDecimal());
        Assert.Equal(486_000m, big.GetProperty("grandTotalWithoutWizard").GetDecimal());

        JsonElement small = Sample(preview, 400_000m);
        Assert.False(small.GetProperty("wizardApplied").GetBoolean());
        Assert.Equal(0m, small.GetProperty("wizardAmount").GetDecimal());
        Assert.Contains("500.000đ", small.GetProperty("wizardNote").GetString());
    }

    [Fact]
    public async Task Preview_FixedAmount_StandardCustomer_NoStackingWarning()
    {
        JsonElement preview = await PreviewAsync(new
        {
            tenantId = "default", mode = "fixed", value = 50_000,
            minSubtotal = 0, sampleTier = "standard"
        });
        foreach (decimal subtotal in new[] { 600_000m, 400_000m })
        {
            JsonElement sample = Sample(preview, subtotal);
            Assert.True(sample.GetProperty("wizardApplied").GetBoolean());
            Assert.Equal(50_000m, sample.GetProperty("wizardAmount").GetDecimal());
            Assert.Equal(0m, sample.GetProperty("stackingTotal").GetDecimal());
            Assert.DoesNotContain(sample.GetProperty("warnings").EnumerateArray(),
                w => w.GetString()!.Contains("giảm chồng"));
        }
    }

    [Fact]
    public async Task Preview_CouponMode_ExplainsEmptyCodeNeverApplies()
    {
        JsonElement preview = await PreviewAsync(new
        {
            tenantId = "default", mode = "percent", value = 10,
            minSubtotal = 500_000, couponCode = "WIZARD10", sampleTier = "vip"
        });
        JsonElement big = Sample(preview, 600_000m);
        Assert.Equal(60_000m, big.GetProperty("wizardAmount").GetDecimal());
        Assert.Equal(421_200m, big.GetProperty("grandTotal").GetDecimal());
        Assert.Equal(486_000m, big.GetProperty("grandTotalWithoutWizard").GetDecimal());
        Assert.Contains("để trống ô mã giảm giá", big.GetProperty("wizardNote").GetString());
        JsonElement couponLine = big.GetProperty("breakdown").EnumerateArray()
            .Single(l => l.GetProperty("code").GetString() == "coupon");
        Assert.True(couponLine.GetProperty("applied").GetBoolean());
        Assert.Equal(-60_000m, couponLine.GetProperty("amount").GetDecimal());
        // Breakdown reconciles: tiền hàng + vận chuyển + thuế = tổng.
        Assert.Equal(big.GetProperty("grandTotal").GetDecimal(),
            big.GetProperty("merchandiseTotal").GetDecimal() +
            big.GetProperty("shippingFee").GetDecimal() +
            big.GetProperty("taxAmount").GetDecimal());

        JsonElement small = Sample(preview, 400_000m);
        Assert.False(small.GetProperty("wizardApplied").GetBoolean());
        Assert.Contains("đơn tối thiểu", small.GetProperty("wizardNote").GetString());
    }

    [Fact]
    public async Task Preview_InvalidInput_VietnameseErrors()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/studio/promotion-wizard/preview",
            new { tenantId = "default", mode = "percent", value = 0, minSubtotal = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        string body = await res.Content.ReadAsStringAsync();
        Assert.Contains("phần trăm", body);
    }

    [Fact]
    public async Task Save_PublishedWorkflow_AppliesInSimulation()
    {
        string name = "KM wizard test " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/studio/promotion-wizard/save", new
            {
                tenantId = "default", name, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "published"
            });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        JsonElement saved = await res.Content.ReadFromJsonAsync<JsonElement>();
        JsonElement workflow = saved.GetProperty("workflow");
        Assert.Equal("published", workflow.GetProperty("status").GetString());
        Assert.Equal(3, workflow.GetProperty("graph").GetProperty("nodes").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("coupon").ValueKind);
        // P5-A: no-code publish also creates the enabled auto promotion
        // that discounts real orders (full coverage: AutoPromotionTests).
        Assert.True(saved.GetProperty("autoPromotion").GetProperty("active").GetBoolean());
        Assert.Contains("tự được giảm", saved.GetProperty("howToUse").GetString());
        int autoId = saved.GetProperty("autoPromotion").GetProperty("id").GetInt32();

        // The saved graph really applies: standard customer, 600.000đ,
        // no coupon entered -> wizard −60.000, tiền hàng 540.000.
        HttpResponseMessage sim = await _client.PostAsJsonAsync(
            "/api/studio/workflows/simulate", new
            {
                graph = workflow.GetProperty("graph"),
                request = new
                {
                    tenantId = "default",
                    customer = new { id = "c-std", name = "Khách thường", tier = "standard", loyaltyYears = 0 },
                    items = new[]
                    {
                        new
                        {
                            sku = "AO-KHOAC-DA", name = "Áo khoác dạ nữ", category = "fashion",
                            unitPrice = 600_000m, quantity = 1, stock = 5
                        }
                    },
                    couponCode = (string?)null, region = "VN-HCM", country = "VN"
                }
            });
        Assert.Equal(HttpStatusCode.OK, sim.StatusCode);
        JsonElement simBody = await sim.Content.ReadFromJsonAsync<JsonElement>();
        JsonElement result = simBody.GetProperty("result");
        Assert.Equal(540_000m, result.GetProperty("merchandiseTotal").GetDecimal());
        Assert.Equal("none", result.GetProperty("couponStatus").GetString());

        // Switch the auto promotion back off so it cannot leak into
        // other tests sharing the default tenant.
        HttpResponseMessage toggle = await _client.PostAsJsonAsync(
            $"/api/studio/promotion-wizard/auto-promotions/{autoId}/toggle",
            new { tenantId = "default", active = false });
        Assert.Equal(HttpStatusCode.OK, toggle.StatusCode);
    }

    [Fact]
    public async Task Save_CouponPromotion_AppliesOnlyWhenCodeEntered()
    {
        string code = "WIZ" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        HttpResponseMessage res = await _client.PostAsJsonAsync(
            "/api/studio/promotion-wizard/save", new
            {
                tenantId = "default", mode = "percent", value = 10,
                minSubtotal = 500_000, couponCode = code, status = "published"
            });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        JsonElement saved = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(saved.GetProperty("coupon").GetProperty("active").GetBoolean());

        object Quote(string? coupon) => new
        {
            tenantId = "default",
            customer = new { id = "c-std2", name = "Khách thường", tier = "standard", loyaltyYears = 0 },
            items = new[]
            {
                new
                {
                    sku = "AO-KHOAC-DA", name = "Áo khoác dạ nữ", category = "fashion",
                    unitPrice = 600_000m, quantity = 1, stock = 5
                }
            },
            couponCode = coupon, region = "VN-HCM", country = "VN"
        };

        JsonElement withCode = await (await _client.PostAsJsonAsync(
            "/api/pricing/quote", Quote(code))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("applied", withCode.GetProperty("couponStatus").GetString());
        Assert.Equal(60_000m, withCode.GetProperty("couponDiscountAmount").GetDecimal());
        Assert.Equal(583_200m, withCode.GetProperty("grandTotal").GetDecimal());

        JsonElement empty = await (await _client.PostAsJsonAsync(
            "/api/pricing/quote", Quote(null))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("none", empty.GetProperty("couponStatus").GetString());
        Assert.Equal(0m, empty.GetProperty("couponDiscountAmount").GetDecimal());
        Assert.Equal(648_000m, empty.GetProperty("grandTotal").GetDecimal());
    }

    [Fact]
    public async Task GuestSeed_IsCleanFashionCatalog_NoQaPayloads()
    {
        HttpResponseMessage guestRes = await _client.PostAsJsonAsync(
            "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, guestRes.StatusCode);
        JsonElement guest = await guestRes.Content.ReadFromJsonAsync<JsonElement>();
        string token = guest.GetProperty("token").GetString()!;
        string tenantId = guest.GetProperty("user").GetProperty("tenantId").GetString()!;

        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"/api/dynamic/products?tenantId={tenantId}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        JsonElement products = await (await _client.SendAsync(req))
            .Content.ReadFromJsonAsync<JsonElement>();
        var data = products.EnumerateArray()
            .Select(p => p.GetProperty("data")).ToList();
        Assert.Equal(3, data.Count);
        Assert.All(data, d =>
            Assert.Equal("fashion", d.GetProperty("category").GetString()));
        string all = string.Join(" ", data.Select(d => d.ToString()));
        Assert.Contains("Áo khoác dạ nữ", all);
        Assert.Contains("Váy mùa hè", all);
        Assert.Contains("Túi xách da nữ", all);
        foreach (string banned in new[]
                 { "Laptop", "Chuột", "electronics", "XSS", "QA-", "<script", "onerror" })
            Assert.DoesNotContain(banned, all, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>PROMO-05: a live DB seeded before the fashion catalog
    /// still carries Laptop Pro 14/SKU1 + Chuột không dây (Wireless
    /// Mouse)/SKU7 in the shared demo tenants. Startup cleanup must
    /// sweep exactly those legacy electronics — never a real/guest
    /// shop's products, never the owner's own electronics.</summary>
    [Fact]
    public async Task StartupCleanup_RemovesLegacyElectronicsSeed_OnlySharedDemo()
    {
        string marker = Guid.NewGuid().ToString("N")[..8];
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        void Add(string tenantId, string json) => db.DynamicRecords.Add(
            new DynamicRecord { TenantId = tenantId, Entity = "products", DataJson = json });
        // Legacy seed rows exactly as the old catalog wrote them.
        Add("default",
            """{"name":"Laptop Pro 14","sku":"SKU1","price":600,"stock":5,"category":"electronics"}""");
        Add("default",
            """{"name":"Wireless Mouse","sku":"SKU7","price":25,"stock":100,"category":"electronics"}""");
        Add("fashion-shop",
            """{"name":"Chuột không dây","sku":"SKU7","price":250000,"currency":"VND","stock":100,"category":"electronics"}""");
        // Must survive: owner's own electronics in the shared demo,
        // the fashion seed, and the same legacy rows in another shop.
        Add("default",
            $$"""{"name":"Điện thoại {{marker}}","sku":"DT-{{marker}}","price":5000000,"stock":3,"category":"electronics"}""");
        Add("shop-that-" + marker,
            """{"name":"Laptop Pro 14","sku":"SKU1","price":600,"stock":5,"category":"electronics"}""");
        await db.SaveChangesAsync();

        // Simulate a restart against the existing DB.
        await SeedData.SeedAsync(db);

        var shared = await db.DynamicRecords.AsNoTracking()
            .Where(r => r.TenantId == "default" || r.TenantId == "fashion-shop")
            .Select(r => r.DataJson).ToListAsync();
        Assert.DoesNotContain(shared, j => j.Contains("Laptop Pro 14"));
        Assert.DoesNotContain(shared, j => j.Contains("Wireless Mouse"));
        Assert.DoesNotContain(shared, j => j.Contains("Chuột không dây"));
        Assert.Contains(shared, j => j.Contains("Điện thoại " + marker));
        Assert.Contains(shared, j => j.Contains("AO-KHOAC-DA"));
        Assert.True(await db.DynamicRecords.AnyAsync(
            r => r.TenantId == "shop-that-" + marker &&
                 r.DataJson.Contains("Laptop Pro 14")));
    }

    /// <summary>P3 verify FAIL: a pre-fashion guest workspace
    /// (demo-xxxxxxxx) kept alive by a shared browser profile still
    /// showed Laptop/Chuột, an XSS QA product and a "QA quota 5"
    /// workflow. Startup cleanup must sweep demo/guest tenants too,
    /// restore the fashion catalog, and never touch a real shop.</summary>
    [Fact]
    public async Task StartupCleanup_SweepsGuestDemoTenant_RestoresFashionSeed()
    {
        string marker = Guid.NewGuid().ToString("N")[..8];
        string guest = "demo-" + marker;
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        void Add(string tenantId, string json) => db.DynamicRecords.Add(
            new DynamicRecord { TenantId = tenantId, Entity = "products", DataJson = json });
        Add(guest, """{"name":"Laptop Pro 14","sku":"SKU1","price":600000,"currency":"VND","stock":5,"category":"electronics"}""");
        Add(guest, """{"name":"Váy mùa hè","sku":"DRS1","price":180000,"currency":"VND","stock":10,"category":"fashion"}""");
        Add(guest, """{"name":"Chuột không dây","sku":"SKU7","price":250000,"currency":"VND","stock":100,"category":"electronics"}""");
        Add(guest, """{"name":"<img src=x onerror=alert(1)>QA","sku":"QAXSS1","price":1050,"stock":1,"category":"electronics"}""");
        db.Workflows.Add(new WorkflowDefinition
            { TenantId = guest, Name = "QA quota 5", Status = "draft", GraphJson = "{}" });
        db.Workflows.Add(new WorkflowDefinition
            { TenantId = "shop-that-" + marker, Name = "QA quota 5", Status = "draft", GraphJson = "{}" });
        await db.SaveChangesAsync();

        await SeedData.SeedAsync(db);

        var products = await db.DynamicRecords.AsNoTracking()
            .Where(r => r.TenantId == guest && r.Entity == "products")
            .Select(r => r.DataJson).ToListAsync();
        Assert.Equal(3, products.Count);
        string all = string.Join(" ", products);
        Assert.Contains("AO-KHOAC-DA", all);
        Assert.Contains("VAY-MUA-HE", all);
        Assert.Contains("TUI-DA-NU", all);
        foreach (string banned in new[] { "Laptop", "Chuột", "electronics", "onerror", "QAXSS" })
            Assert.DoesNotContain(banned, all, StringComparison.OrdinalIgnoreCase);
        Assert.False(await db.Workflows.AnyAsync(
            w => w.TenantId == guest && w.Name == "QA quota 5"));
        Assert.True(await db.Workflows.AnyAsync(
            w => w.TenantId == "shop-that-" + marker && w.Name == "QA quota 5"));
    }

    /// <summary>Wizard save hitting the workflow quota must leave the
    /// same quota.blocked audit entry as the Studio save path.</summary>
    [Fact]
    public async Task Save_QuotaBlocked_WritesQuotaBlockedAudit()
    {
        HttpResponseMessage guestRes = await _client.PostAsJsonAsync(
            "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, guestRes.StatusCode);
        JsonElement guest = await guestRes.Content.ReadFromJsonAsync<JsonElement>();
        string token = guest.GetProperty("token").GetString()!;
        string tenantId = guest.GetProperty("user").GetProperty("tenantId").GetString()!;

        async Task<HttpResponseMessage> SaveWizardAsync(string name)
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Post, "/api/studio/promotion-wizard/save");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = JsonContent.Create(new
            {
                tenantId, name, mode = "percent", value = 10,
                minSubtotal = 500_000, status = "draft"
            });
            return await _client.SendAsync(req);
        }

        // Guest Free plan: quota is 5 user workflows; the 2 seed workflows
        // do not count (P6-C), so fill all 5 before the blocked 6th.
        string suffix = Guid.NewGuid().ToString("N")[..8];
        for (int i = 1; i <= 5; i++)
            Assert.Equal(HttpStatusCode.Created,
                (await SaveWizardAsync($"KM quota {suffix} {i}")).StatusCode);
        HttpResponseMessage blocked = await SaveWizardAsync($"KM quota {suffix} 6");
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);

        using var auditReq = new HttpRequestMessage(HttpMethod.Get,
            "/api/admin/audit?take=50&q=quota.blocked");
        auditReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage auditRes = await _client.SendAsync(auditReq);
        Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
        JsonElement audit = await auditRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(audit.EnumerateArray(), e =>
            e.GetProperty("action").GetString() == "quota.blocked" &&
            (e.GetProperty("details").GetString() ?? "")
                .Contains($"wizard khuyến mãi “KM quota {suffix} 6”"));
    }
}
