using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.Testing.Golden;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// "Bộ đơn mẫu" (golden set) for shop owners: capture the current pricing
/// result of a fixed set of sample orders as a baseline, then — after
/// publishing a promotion or editing rules — re-run the same orders and
/// see exactly which ones changed and by how much money, in Vietnamese.
///
/// Capture/replay/diff are core code
/// (<see cref="GoldenSetRunner"/> in Muonroi.RuleEngine.Testing): this
/// service only supplies the sample orders, runs each through the real
/// <see cref="PricingService"/> (same orchestrator, decision tables and
/// auto promotions as a real quote, without polluting execution history),
/// and persists the baseline JSON per tenant. Money outputs are compared
/// exactly (core default tolerance 0): a 1đ move is reported.
/// </summary>
public sealed class GoldenOrderService(AppDbContext db, PricingService pricing)
{
    public const string SetName = "don-mau";

    /// <summary>Output key → Vietnamese label shown in the report.</summary>
    public static readonly IReadOnlyDictionary<string, string> OutputLabels =
        new Dictionary<string, string>
        {
            ["grandTotal"] = "Tổng khách trả",
            ["totalDiscountAmount"] = "Tổng tiền giảm",
            ["merchandiseTotal"] = "Tiền hàng sau giảm",
            ["shippingFee"] = "Phí vận chuyển",
            ["taxAmount"] = "Thuế",
            ["decision"] = "Quyết định duyệt đơn"
        };

    public sealed record BaselineInfo(
        bool Exists, int Version, DateTime? UpdatedAt,
        IReadOnlyList<string> CaseNames, string Message);

    public sealed record DiffLine(
        string Key, string Label, object? Expected, object? Actual,
        decimal? Delta, string Text);

    public sealed record CaseLine(
        string Name, string Status, string StatusLabel,
        IReadOnlyList<DiffLine> Diffs, string? Error);

    public sealed record RunReport(
        bool HasBaseline, int Version, bool Passed,
        int PassedCount, int ChangedCount, int ErrorCount, int TotalCount,
        IReadOnlyList<CaseLine> Cases, string Summary);

    /// <summary>The fixed sample orders. Inputs are stored in the baseline
    /// JSON, so replays always price the identical orders.</summary>
    public static IReadOnlyList<GoldenCase> SampleCases() =>
    [
        Case("Đơn thường 400.000đ", "standard", 0, 400_000m, null, "VN-HCM"),
        Case("Đơn thường 600.000đ", "standard", 0, 600_000m, null, "VN-HCM"),
        Case("Đơn VIP 600.000đ + mã WELCOME10", "vip", 6, 600_000m, "WELCOME10", "VN-HCM"),
        Case("Đơn Gold 1.500.000đ", "gold", 3, 1_500_000m, null, "VN-HCM"),
        Case("Đơn Silver 250.000đ giao Hà Nội", "silver", 2, 250_000m, null, "VN-HN")
    ];

    private static GoldenCase Case(string name, string tier, int loyaltyYears,
        decimal subtotal, string? couponCode, string region) => new()
    {
        Name = name,
        Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["tier"] = tier,
            ["loyaltyYears"] = loyaltyYears,
            ["subtotal"] = subtotal,
            ["couponCode"] = couponCode,
            ["region"] = region
        }
    };

    public async Task<BaselineInfo> GetBaselineAsync(
        string tenantId, CancellationToken ct)
    {
        GoldenBaselineRecord? record = await FindAsync(tenantId, ct);
        if (record is null)
            return new BaselineInfo(false, 0, null,
                SampleCases().Select(c => c.Name).ToList(),
                "Shop chưa có mốc so sánh (baseline) cho bộ đơn mẫu. Bấm " +
                "“Lưu mốc hiện tại” để chụp kết quả tính giá hôm nay; sau khi " +
                "đổi khuyến mãi/quy tắc, bấm “Chạy lại bộ đơn mẫu” để xem đơn " +
                "nào đổi tiền và đổi bao nhiêu.");
        GoldenSet set = GoldenSet.FromJson(record.SetJson);
        return new BaselineInfo(true, record.Version, record.UpdatedAt,
            set.Cases.Select(c => c.Name).ToList(),
            $"Đã có mốc so sánh phiên bản {record.Version} gồm " +
            $"{set.Cases.Count} đơn mẫu. Chạy lại sau mỗi lần đổi " +
            "khuyến mãi/quy tắc để kiểm tra tiền có đổi ngoài ý muốn không.");
    }

    /// <summary>Captures (or deliberately re-captures) the baseline from
    /// today's real pricing. Version bumps on every capture so a deliberate
    /// re-baseline is distinguishable from a regression.</summary>
    public async Task<BaselineInfo> CaptureAsync(
        string tenantId, CancellationToken ct)
    {
        GoldenBaselineRecord? record = await FindAsync(tenantId, ct);
        int version = (record?.Version ?? 0) + 1;
        GoldenSet set = await GoldenSetRunner.CaptureAsync(
            SetName, SampleCases(),
            (goldenCase, token) => ExecuteCaseAsync(tenantId, goldenCase, token),
            version.ToString(CultureInfo.InvariantCulture), ct);
        if (record is null)
        {
            record = new GoldenBaselineRecord
            {
                TenantId = tenantId, Name = SetName, CreatedAt = DateTime.UtcNow
            };
            db.GoldenBaselines.Add(record);
        }
        record.Version = version;
        record.SetJson = set.ToJson();
        record.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new BaselineInfo(true, version, record.UpdatedAt,
            set.Cases.Select(c => c.Name).ToList(),
            $"Đã lưu mốc so sánh phiên bản {version} từ kết quả tính giá " +
            $"hiện tại của {set.Cases.Count} đơn mẫu. Từ giờ, chạy lại bộ " +
            "đơn mẫu sẽ báo đơn nào đổi tiền so với mốc này.");
    }

    /// <summary>Replays the sample orders against the stored baseline and
    /// reports changed cases with the money delta (actual − baseline).</summary>
    public async Task<RunReport> RunAsync(string tenantId, CancellationToken ct)
    {
        GoldenBaselineRecord? record = await FindAsync(tenantId, ct);
        if (record is null)
            return new RunReport(false, 0, false, 0, 0, 0, 0, [],
                "Chưa có mốc so sánh nên chưa chạy lại được. Hãy bấm " +
                "“Lưu mốc hiện tại” trước, rồi mới đổi khuyến mãi/quy tắc " +
                "và chạy lại để so sánh.");
        GoldenSet set = GoldenSet.FromJson(record.SetJson);
        GoldenRunReport report = await GoldenSetRunner.RunAsync(
            set,
            (goldenCase, token) => ExecuteCaseAsync(tenantId, goldenCase, token),
            cancellationToken: ct);
        var cases = report.Results.Select(ToCaseLine).ToList();
        int passed = cases.Count(c => c.Status == "passed");
        int changed = cases.Count(c => c.Status == "changed");
        int errors = cases.Count(c => c.Status == "error");
        string summary = report.Passed
            ? $"Tất cả {cases.Count} đơn mẫu cho kết quả tiền y hệt mốc " +
              $"phiên bản {record.Version} — thay đổi vừa rồi không làm " +
              "đổi tiền của các đơn mẫu này."
            : $"Có {changed} đơn mẫu đổi kết quả" +
              (errors > 0 ? $" và {errors} đơn chạy lỗi" : "") +
              $" so với mốc phiên bản {record.Version} " +
              $"({passed}/{cases.Count} đơn giữ nguyên). Xem từng đơn " +
              "dưới đây: số tiền lệch là kết quả mới trừ mốc cũ. Nếu đúng " +
              "ý định, bấm “Lưu mốc hiện tại” để chốt mốc mới.";
        return new RunReport(true, record.Version, report.Passed,
            passed, changed, errors, cases.Count, cases, summary);
    }

    private async Task<GoldenBaselineRecord?> FindAsync(
        string tenantId, CancellationToken ct) =>
        await db.GoldenBaselines
            .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.Name == SetName, ct);

    private async Task<IReadOnlyDictionary<string, object?>> ExecuteCaseAsync(
        string tenantId, GoldenCase goldenCase, CancellationToken ct)
    {
        IReadOnlyDictionary<string, object?> inputs = goldenCase.Inputs;
        string tier = inputs.GetValueOrDefault("tier")?.ToString() ?? "standard";
        int loyaltyYears = Convert.ToInt32(
            inputs.GetValueOrDefault("loyaltyYears") ?? 0, CultureInfo.InvariantCulture);
        decimal subtotal = Convert.ToDecimal(
            inputs.GetValueOrDefault("subtotal") ?? 0m, CultureInfo.InvariantCulture);
        string? coupon = inputs.GetValueOrDefault("couponCode")?.ToString();
        string region = inputs.GetValueOrDefault("region")?.ToString() ?? "VN-HCM";
        var request = new PricingRequest
        {
            TenantId = tenantId,
            Customer = new CustomerInput
            {
                Id = "khach-mau-golden", Name = "Khách mẫu",
                Tier = tier, LoyaltyYears = loyaltyYears
            },
            Items =
            [
                new CartItemInput
                {
                    Sku = "AO-KHOAC-DA", Name = "Áo khoác dạ nữ",
                    Category = "fashion", UnitPrice = subtotal,
                    Quantity = 1, Stock = 10
                }
            ],
            CouponCode = string.IsNullOrWhiteSpace(coupon) ? null : coupon,
            Region = region, Country = "VN"
        };
        (PricingResponse response, _) = await pricing.EvaluateAsync(
            request, "golden", ct, persistAudit: false);
        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["grandTotal"] = response.GrandTotal,
            ["totalDiscountAmount"] = response.TotalDiscountAmount,
            ["merchandiseTotal"] = response.MerchandiseTotal,
            ["shippingFee"] = response.ShippingFee,
            ["taxAmount"] = response.TaxAmount,
            ["decision"] = response.Decision
        };
    }

    private static CaseLine ToCaseLine(GoldenCaseResult result)
    {
        (string status, string label) = result.Status switch
        {
            GoldenCaseStatus.Passed => ("passed", "Giữ nguyên"),
            GoldenCaseStatus.Changed => ("changed", "Đã đổi"),
            _ => ("error", "Chạy lỗi")
        };
        var diffs = result.Diffs.Select(diff =>
        {
            string labelVi = OutputLabels.GetValueOrDefault(diff.Key, diff.Key);
            string text = diff.NumericDelta is { } delta
                ? $"{labelVi}: mốc {Money(diff.Expected)} → mới " +
                  $"{Money(diff.Actual)} (lệch {(delta >= 0 ? "+" : "−")}" +
                  $"{VndMoney.Format(Math.Abs(delta))})"
                : $"{labelVi}: mốc {Render(diff.Expected)} → mới {Render(diff.Actual)}";
            return new DiffLine(diff.Key, labelVi, diff.Expected, diff.Actual,
                diff.NumericDelta, text);
        }).ToList();
        return new CaseLine(result.Name, status, label, diffs,
            result.Error is null ? null
                : $"Đơn mẫu này chạy lỗi: {result.Error}");
    }

    private static string Money(object? value) => value is null
        ? "—"
        : VndMoney.Format(Convert.ToDecimal(value, CultureInfo.InvariantCulture));

    private static string Render(object? value) => value?.ToString() ?? "—";
}
