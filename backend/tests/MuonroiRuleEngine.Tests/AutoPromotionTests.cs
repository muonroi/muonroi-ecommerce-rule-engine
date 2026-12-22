using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P5-A (blind round 6, PROMO-06..09): a published no-code wizard
/// promotion ("giảm 10% đơn từ 500.000đ") must discount real orders by
/// itself — pricing quote/order, orders created in Dữ liệu, and
/// Excel/CSV imports — stacking with coupon/VIP, explaining itself in
/// Vietnamese, respecting the threshold and the on/off toggle, and
/// leaving audit entries. Every test runs in a fresh guest tenant so
/// auto promotions never leak into the shared demo tenants.
/// </summary>
public sealed class AutoPromotionTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<(string Token, string TenantId)> GuestAsync()
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        JsonElement guest = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (guest.GetProperty("token").GetString()!,
                guest.GetProperty("user").GetProperty("tenantId").GetString()!);
    }

    private async Task<JsonElement> SendAsync(
        string token, HttpMethod method, string url, object? body = null,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        HttpResponseMessage res = await _client.SendAsync(req);
        Assert.Equal(expected, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<JsonElement> SaveWizardAsync(
        string token, string tenantId, string name, string status = "published",
        string? couponCode = null) =>
        SendAsync(token, HttpMethod.Post, "/api/studio/promotion-wizard/save", new
        {
            tenantId, name, mode = "percent", value = 10,
            minSubtotal = 500_000, couponCode, status
        }, HttpStatusCode.Created);

    private Task<JsonElement> QuoteAsync(
        string token, string tenantId, decimal subtotal,
        string tier = "standard", string? coupon = null, int loyaltyYears = 0) =>
        SendAsync(token, HttpMethod.Post, "/api/pricing/quote", new
        {
            tenantId,
            customer = new { id = "c-auto", name = "Khách test", tier, loyaltyYears },
            items = new[]
            {
                new
                {
                    sku = "AO-KHOAC-DA", name = "Áo khoác dạ nữ", category = "fashion",
                    unitPrice = subtotal, quantity = 1, stock = 5
                }
            },
            couponCode = coupon, region = "VN-HCM", country = "VN"
        });

    private static JsonElement AutoLine(JsonElement quote) =>
        quote.GetProperty("breakdown").EnumerateArray()
            .Single(l => l.GetProperty("code").GetString()!.StartsWith("auto-promo-"));

    [Fact]
    public async Task PublishedNoCodePromotion_AutoAppliesToRealQuote_BelowThresholdExplains()
    {
        (string token, string tenantId) = await GuestAsync();
        string name = "KM tự động " + Guid.NewGuid().ToString("N")[..8];
        JsonElement saved = await SaveWizardAsync(token, tenantId, name);
        Assert.True(saved.GetProperty("autoPromotion").GetProperty("active").GetBoolean());
        Assert.Contains("tự được giảm", saved.GetProperty("howToUse").GetString());
        Assert.DoesNotContain("chưa tự trừ", saved.GetProperty("howToUse").GetString());

        // 600.000đ, khách thường, không nhập mã: tự giảm 60.000đ,
        // tiền hàng 540.000đ, thuế 8% 43.200đ, tổng 583.200đ (số vòng 6).
        JsonElement quote = await QuoteAsync(token, tenantId, 600_000m);
        Assert.Equal(60_000m, quote.GetProperty("autoPromotionDiscountAmount").GetDecimal());
        Assert.Equal(540_000m, quote.GetProperty("merchandiseTotal").GetDecimal());
        Assert.Equal(583_200m, quote.GetProperty("grandTotal").GetDecimal());
        Assert.Equal("none", quote.GetProperty("couponStatus").GetString());
        JsonElement line = AutoLine(quote);
        Assert.True(line.GetProperty("applied").GetBoolean());
        Assert.Equal(-60_000m, line.GetProperty("amount").GetDecimal());
        Assert.Contains("không cần mã", line.GetProperty("note").GetString());
        Assert.Contains("cộng dồn", line.GetProperty("note").GetString());

        // 400.000đ dưới ngưỡng: không giảm, lý do tiếng Việt rõ ràng.
        JsonElement small = await QuoteAsync(token, tenantId, 400_000m);
        Assert.Equal(0m, small.GetProperty("autoPromotionDiscountAmount").GetDecimal());
        JsonElement smallLine = AutoLine(small);
        Assert.False(smallLine.GetProperty("applied").GetBoolean());
        Assert.Contains("chưa đạt đơn tối thiểu 500.000đ",
            smallLine.GetProperty("note").GetString());
    }

    [Fact]
    public async Task AutoPromotion_StacksWithCouponAndVipTier()
    {
        (string token, string tenantId) = await GuestAsync();
        string suffix = Guid.NewGuid().ToString("N")[..8];
        await SaveWizardAsync(token, tenantId, "KM tự động " + suffix);
        string code = "STACK" + suffix[..4].ToUpperInvariant();
        await SaveWizardAsync(token, tenantId, "KM coupon " + suffix, couponCode: code);

        // Cộng dồn coupon: tự động 60.000 + coupon nhập mã 60.000,
        // tiền hàng 480.000, thuế 38.400, tổng 518.400.
        JsonElement withCoupon = await QuoteAsync(token, tenantId, 600_000m, coupon: code);
        Assert.Equal(60_000m, withCoupon.GetProperty("autoPromotionDiscountAmount").GetDecimal());
        Assert.Equal(60_000m, withCoupon.GetProperty("couponDiscountAmount").GetDecimal());
        Assert.Equal(120_000m, withCoupon.GetProperty("totalDiscountAmount").GetDecimal());
        Assert.Equal(518_400m, withCoupon.GetProperty("grandTotal").GetDecimal());

        // Cộng dồn VIP: hạng 15% (90.000) + bảng quyết định 5% (30.000)
        // + tự động 60.000 → tiền hàng 420.000, tổng 453.600.
        JsonElement vip = await QuoteAsync(token, tenantId, 600_000m, tier: "vip");
        Assert.Equal(60_000m, vip.GetProperty("autoPromotionDiscountAmount").GetDecimal());
        Assert.Contains(vip.GetProperty("breakdown").EnumerateArray(), l =>
            l.GetProperty("code").GetString() == "tier-discount" &&
            l.GetProperty("amount").GetDecimal() == -90_000m);
        Assert.Equal(453_600m, vip.GetProperty("grandTotal").GetDecimal());
    }

    [Fact]
    public async Task DraftDoesNotApply_ToggleOffStopsNewOrders_ToggleOnResumes_AuditWritten()
    {
        (string token, string tenantId) = await GuestAsync();
        string name = "KM bật tắt " + Guid.NewGuid().ToString("N")[..8];

        JsonElement draft = await SaveWizardAsync(token, tenantId, name, status: "draft");
        int autoId = draft.GetProperty("autoPromotion").GetProperty("id").GetInt32();
        Assert.False(draft.GetProperty("autoPromotion").GetProperty("active").GetBoolean());
        JsonElement draftQuote = await QuoteAsync(token, tenantId, 600_000m);
        Assert.Equal(0m, draftQuote.GetProperty("autoPromotionDiscountAmount").GetDecimal());
        Assert.Contains("đang tắt", AutoLine(draftQuote).GetProperty("note").GetString());

        // Bật từ danh sách → đơn mới tự giảm.
        JsonElement on = await SendAsync(token, HttpMethod.Post,
            $"/api/studio/promotion-wizard/auto-promotions/{autoId}/toggle",
            new { tenantId, active = true });
        Assert.True(on.GetProperty("autoPromotion").GetProperty("active").GetBoolean());
        int onId = on.GetProperty("autoPromotion").GetProperty("id").GetInt32();
        Assert.Equal(60_000m, (await QuoteAsync(token, tenantId, 600_000m))
            .GetProperty("autoPromotionDiscountAmount").GetDecimal());

        // Tắt → đơn mới không giảm nữa.
        JsonElement off = await SendAsync(token, HttpMethod.Post,
            $"/api/studio/promotion-wizard/auto-promotions/{onId}/toggle",
            new { tenantId, active = false });
        Assert.False(off.GetProperty("autoPromotion").GetProperty("active").GetBoolean());
        JsonElement offQuote = await QuoteAsync(token, tenantId, 600_000m);
        Assert.Equal(0m, offQuote.GetProperty("autoPromotionDiscountAmount").GetDecimal());
        Assert.Equal(648_000m, offQuote.GetProperty("grandTotal").GetDecimal());

        // Danh sách hiện đúng trạng thái tắt.
        JsonElement list = await SendAsync(token, HttpMethod.Get,
            $"/api/studio/promotion-wizard/auto-promotions?tenantId={tenantId}");
        JsonElement listed = Assert.Single(list.EnumerateArray());
        Assert.Equal(name, listed.GetProperty("name").GetString());
        Assert.False(listed.GetProperty("active").GetBoolean());

        // Audit: áp dụng + bật + tắt đều có dòng Nhật ký.
        JsonElement audit = await SendAsync(token, HttpMethod.Get,
            "/api/admin/audit?take=50&q=promotion.auto");
        var actions = audit.EnumerateArray()
            .Select(e => e.GetProperty("action").GetString()).ToList();
        Assert.Contains("promotion.auto.applied", actions);
        Assert.Contains("promotion.auto.enable", actions);
        Assert.Contains("promotion.auto.disable", actions);
    }

    [Fact]
    public async Task DynamicOrderAndImport_AutoDiscountVisibleOnOrder_NoDoubleDiscountOnEdit()
    {
        (string token, string tenantId) = await GuestAsync();
        await SaveWizardAsync(token, tenantId,
            "KM đơn thật " + Guid.NewGuid().ToString("N")[..8]);

        // Tạo đơn trong Dữ liệu: 600.000 − 60.000 + thuế 43.200 = phải trả
        // 583.200, khớp xem trước wizard (P6-A), hiện rõ từng thành phần.
        JsonElement created = await SendAsync(token, HttpMethod.Post,
            $"/api/dynamic/orders?tenantId={tenantId}", new
            {
                code = "DH-AUTO-1", customerName = "Nguyễn Văn A",
                total = 600_000m, quantity = 1, status = "new"
            }, HttpStatusCode.Created);
        JsonElement data = created.GetProperty("record").GetProperty("data");
        int recordId = created.GetProperty("record").GetProperty("id").GetInt32();
        Assert.Equal(600_000m, data.GetProperty("originalTotal").GetDecimal());
        Assert.Equal(60_000m, data.GetProperty("promotionDiscount").GetDecimal());
        Assert.Equal(540_000m, data.GetProperty("merchandiseTotal").GetDecimal());
        Assert.Equal(0m, data.GetProperty("shippingFee").GetDecimal());
        Assert.Equal(43_200m, data.GetProperty("taxAmount").GetDecimal());
        Assert.Equal(583_200m, data.GetProperty("total").GetDecimal());
        Assert.Contains("không cần mã", data.GetProperty("promotionNote").GetString());

        // Sửa đơn mà không đổi tổng hiển thị (583.200) → không giảm/thuế đôi.
        JsonElement edited = await SendAsync(token, HttpMethod.Put,
            $"/api/dynamic/orders/{recordId}?tenantId={tenantId}", new
            {
                code = "DH-AUTO-1", customerName = "Nguyễn Văn A",
                total = 583_200m, quantity = 2, status = "paid"
            });
        JsonElement editedData = edited.GetProperty("record").GetProperty("data");
        Assert.Equal(583_200m, editedData.GetProperty("total").GetDecimal());
        Assert.Equal(60_000m, editedData.GetProperty("promotionDiscount").GetDecimal());

        // Đơn dưới ngưỡng: không giảm, nhưng vẫn thuế 8% như xem trước
        // (400.000 + 32.000 = 432.000), ghi lý do.
        JsonElement small = await SendAsync(token, HttpMethod.Post,
            $"/api/dynamic/orders?tenantId={tenantId}", new
            {
                code = "DH-AUTO-2", customerName = "Trần Thị B",
                total = 400_000m, quantity = 1, status = "new"
            }, HttpStatusCode.Created);
        JsonElement smallData = small.GetProperty("record").GetProperty("data");
        Assert.Equal(432_000m, smallData.GetProperty("total").GetDecimal());
        Assert.Equal(32_000m, smallData.GetProperty("taxAmount").GetDecimal());
        Assert.Equal(0m, smallData.GetProperty("promotionDiscount").GetDecimal());
        Assert.Contains("chưa đạt đơn tối thiểu 500.000đ",
            smallData.GetProperty("promotionNote").GetString());

        // Nhập CSV: đơn đủ ngưỡng tự giảm, thông điệp kết quả nói rõ.
        string csv = "Mã đơn,Khách hàng,Tổng tiền,Số lượng,Trạng thái\n" +
                     "DH-AUTO-3,Lê Văn C,600000,1,new\n" +
                     "DH-AUTO-4,Phạm Thị D,400000,1,new\n";
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"/api/data/orders/import?tenantId={tenantId}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "don.csv");
        req.Content = form;
        HttpResponseMessage importRes = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, importRes.StatusCode);
        JsonElement imported = await importRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("tự được giảm", imported.GetProperty("message").GetString());
        Assert.Contains("60.000đ", imported.GetProperty("message").GetString());

        JsonElement orders = await SendAsync(token, HttpMethod.Get,
            $"/api/dynamic/orders?tenantId={tenantId}");
        JsonElement importedOrder = orders.EnumerateArray()
            .Select(o => o.GetProperty("data"))
            .Single(d => d.TryGetProperty("code", out JsonElement code) && code.GetString() == "DH-AUTO-3");
        Assert.Equal(583_200m, importedOrder.GetProperty("total").GetDecimal());
        Assert.Equal(60_000m, importedOrder.GetProperty("promotionDiscount").GetDecimal());

        // Audit áp dụng cho đơn Dữ liệu + đơn nhập file.
        JsonElement audit = await SendAsync(token, HttpMethod.Get,
            "/api/admin/audit?take=50&q=promotion.auto.applied");
        var details = audit.EnumerateArray()
            .Select(e => e.GetProperty("details").GetString() ?? "").ToList();
        Assert.Contains(details, d => d.Contains("DH-AUTO-1"));
        Assert.Contains(details, d => d.Contains("DH-AUTO-3"));
    }
}
