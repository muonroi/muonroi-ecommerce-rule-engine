using Muonroi.RuleEngine.CEP;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// E-commerce CEP use cases on the real Muonroi CEP engine
/// (docs/RULE-ENGINE-DEPTH-PLAN.md §3):
///  - coupon abuse: many coupon attempts by one customer in a short window;
///  - order burst: many orders by one customer in a short window
///    (bot / card-testing pattern).
///
/// Each pattern is a sliding <see cref="CepEngine{T}"/> window. Upstream note:
/// the tenantId parameter of AddEvent is only a telemetry tag — window state
/// is keyed by the correlation key alone — so keys are tenant-prefixed here
/// ("{tenant}:{customer}") to keep tenants isolated.
/// State is in-memory per process (demo); a multi-instance deployment needs a
/// shared stream processor in front of the same window definitions.
/// </summary>
public sealed class CepAbuseService
{
    public sealed record CepEventPayload(
        string TenantId, string CustomerId, string Kind, string? CouponCode,
        decimal? Amount, DateTime TimestampUtc);

    public sealed record Verdict(
        string Kind, string CustomerId, int CountInWindow, int Threshold,
        int WindowMinutes, bool Flagged, string MessageVi);

    public const int CouponThreshold = 5;
    public const int CouponWindowMinutes = 10;
    public const int OrderThreshold = 8;
    public const int OrderWindowMinutes = 5;

    private readonly CepEngine<CepEventPayload> _couponWindow = new(
        TimeSpan.FromMinutes(CouponWindowMinutes), WindowType.Sliding,
        ttl: TimeSpan.FromMinutes(CouponWindowMinutes * 2));
    private readonly CepEngine<CepEventPayload> _orderWindow = new(
        TimeSpan.FromMinutes(OrderWindowMinutes), WindowType.Sliding,
        ttl: TimeSpan.FromMinutes(OrderWindowMinutes * 2));

    /// <summary>Record one event and return the pattern verdict.
    /// kind: "coupon" | "order".</summary>
    public Verdict Record(string tenantId, string kind, string customerId,
        string? couponCode = null, decimal? amount = null, DateTime? timestampUtc = null)
    {
        string normalizedKind = (kind ?? "").Trim().ToLowerInvariant();
        string customer = string.IsNullOrWhiteSpace(customerId) ? "anonymous" : customerId.Trim();
        DateTime ts = timestampUtc ?? DateTime.UtcNow;
        if (ts.Kind != DateTimeKind.Utc) ts = ts.ToUniversalTime();
        var payload = new CepEventPayload(tenantId, customer, normalizedKind,
            couponCode, amount, ts);
        string key = $"{tenantId}:{customer}";

        (CepEngine<CepEventPayload> engine, int threshold, int windowMinutes, string labelVi) =
            normalizedKind switch
            {
                "coupon" => (_couponWindow, CouponThreshold, CouponWindowMinutes,
                    "lần thử coupon"),
                "order" => (_orderWindow, OrderThreshold, OrderWindowMinutes,
                    "đơn hàng"),
                _ => throw new ArgumentException(
                    "Loại sự kiện CEP phải là 'coupon' hoặc 'order'.", nameof(kind))
            };

        IReadOnlyList<CepEvent<CepEventPayload>> window =
            engine.AddEvent(key, payload, ts, configId: normalizedKind, tenantId: tenantId);
        bool flagged = window.Count >= threshold;
        string message = flagged
            ? $"Cảnh báo: khách {customer} đã có {window.Count} {labelVi} trong " +
              $"{windowMinutes} phút (ngưỡng {threshold}) — dấu hiệu lạm dụng, " +
              "nên chặn hoặc duyệt tay."
            : $"Khách {customer}: {window.Count} {labelVi} trong {windowMinutes} " +
              $"phút (ngưỡng cảnh báo {threshold}) — bình thường.";
        return new Verdict(normalizedKind, customer, window.Count, threshold,
            windowMinutes, flagged, message);
    }

    public object Status() => new
    {
        engine = "Muonroi.RuleEngine.CEP CepEngine<T> (sliding windows)",
        patterns = new object[]
        {
            new { kind = "coupon", labelVi = "Lạm dụng coupon",
                  threshold = CouponThreshold, windowMinutes = CouponWindowMinutes },
            new { kind = "order", labelVi = "Bùng nổ đơn hàng (bot)",
                  threshold = OrderThreshold, windowMinutes = OrderWindowMinutes }
        }
    };
}
