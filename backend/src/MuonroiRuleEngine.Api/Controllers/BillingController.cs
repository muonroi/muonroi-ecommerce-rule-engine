using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Billing &amp; plans (Studio “Gói &amp; thanh toán”). Checkout is SIMULATED
/// and labelled as such everywhere: no card is collected and no external
/// payment call happens. When real payment opens it will be Vietnamese
/// rails — chuyển khoản ngân hàng / VNPay / MoMo (not Stripe). The seam is
/// POST /api/billing/webhook/payment (HMAC signature verification via
/// Billing:PaymentWebhookSecret; unconfigured → 503, nothing accepted; the old
/// webhook/stripe path stays as a legacy alias) plus the
/// Muonroi.Billing.Abstractions.IBillingProvider record-only rail.
/// </summary>
[ApiController]
[Route("api/billing")]
public sealed class BillingController(
    AppDbContext db, UserAuthService auth, BillingService billing,
    IConfiguration configuration,
    Muonroi.Logging.Abstractions.IMLog<BillingController> log) : ControllerBase
{
    public sealed record CheckoutRequest(string? Plan);

    /// <summary>Vietnamese VND amount, e.g. 449.000đ (no decimals).</summary>
    private static string VndText(decimal amount) =>
        amount.ToString("N0", CultureInfo.GetCultureInfo("vi-VN")) + "đ";

    private static object PlanDto(BillingService.Plan p) => new
    {
        key = p.Key, nameVi = p.NameVi, monthlyPriceVnd = p.MonthlyPriceVnd,
        currency = BillingService.Currency,
        maxWorkflows = p.MaxWorkflows == int.MaxValue ? (int?)null : p.MaxWorkflows,
        maxUsers = p.MaxUsers == int.MaxValue ? (int?)null : p.MaxUsers,
        maxRunsPerMonth = p.MaxRunsPerMonth == int.MaxValue ? (int?)null : p.MaxRunsPerMonth,
        featuresVi = p.FeaturesVi
    };

    private async Task<(UserAuthService.SessionUser? User, Shop? Shop, IActionResult? Error)>
        RequireShopAsync(string? permission, CancellationToken ct)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return (null, null, StatusCode(fresh.Status, new { error = fresh.Error }));
        UserAuthService.SessionUser user = fresh.User!;
        if (permission is not null && !user.Has(permission))
            return (null, null, StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Bạn chưa có quyền xem/thay đổi gói thanh toán (billing.manage). " +
                        "Hãy nhờ quản trị shop thực hiện."
            }));
        if (user.IsHostAdmin)
            return (null, null, BadRequest(new
            {
                error = "Quản trị hệ thống (host) xem doanh thu giả lập ở mục quản trị; " +
                        "gói thanh toán thuộc về từng shop."
            }));
        Shop? shop = await db.Shops.FirstOrDefaultAsync(s => s.TenantId == user.TenantId, ct);
        if (shop is null)
            return (null, null, NotFound(new { error = "Không tìm thấy shop của bạn." }));
        return (user, shop, null);
    }

    private static string PlanChangeVerb(string before, string after) =>
        BillingService.PlanRank(after) > BillingService.PlanRank(before) ? "Nâng"
        : BillingService.PlanRank(after) < BillingService.PlanRank(before) ? "Hạ"
        : "Đổi";

    private void Audit(UserAuthService.SessionUser actor, string action,
        string tenantId, string details)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actor.Id, ActorEmail = actor.Email, Action = action,
            TargetType = "Subscription", TargetId = tenantId, TenantId = tenantId,
            Details = details + (actor.IsImpersonating
                ? $" (thực hiện khi đăng nhập thay mặt bởi {actor.ImpersonatedByEmail})" : "")
        });
        log.Audit(action, "Subscription", tenantId, isSuccess: true,
            extraData: new { actor = actor.Email, tenantId, details });
    }

    /// <summary>Plan catalog (public, for the pricing page).</summary>
    [HttpGet("plans")]
    public IActionResult Plans() => Ok(new
    {
        simulated = true,
        currency = BillingService.Currency,
        note = "Thanh toán đang ở chế độ giả lập để dùng thử: chưa thu tiền thật, " +
               "không cần thẻ. Khi mở thu tiền thật, thanh toán qua chuyển khoản ngân hàng, " +
               "VNPay hoặc MoMo; giá đã gồm hay chưa gồm VAT sẽ ghi rõ tại trang gói.",
        plans = BillingService.Plans.Select(PlanDto)
    });

    /// <summary>Current subscription + usage vs quota + invoices.</summary>
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var (user, shop, error) = await RequireShopAsync(Permissions.DashboardView, ct);
        if (error is not null) return error;
        return Ok(await MePayloadAsync(user!, shop!, ct));
    }

    private async Task<object> MePayloadAsync(
        UserAuthService.SessionUser user, Shop shop, CancellationToken ct,
        bool? alreadyCancelled = null)
    {
        Subscription sub = await billing.EnsureSubscriptionAsync(shop!, ct);
        // Subscription plan is the single source of truth (EnsureSubscription
        // syncs it with the shop edition); never the license tier.
        BillingService.Plan plan = BillingService.PlanFor(sub.Plan);
        BillingService.Usage usage = await billing.UsageAsync(shop!.TenantId, ct);
        var invoices = await db.BillingInvoices.AsNoTracking()
            .Where(i => i.TenantId == shop!.TenantId)
            .OrderByDescending(i => i.Id).Take(24).ToListAsync(ct);
        return new
        {
            simulated = true,
            // Only set by cancel-renewal (idempotency marker, MSEC204).
            alreadyCancelled,
            tenantId = shop.TenantId,
            isDemoSession = shop.IsDemoSession,
            demoExpiresAt = shop.DemoExpiresAt,
            subscription = new
            {
                plan = sub.Plan, status = sub.Status, provider = sub.Provider,
                currentPeriodStart = sub.CurrentPeriodStart,
                currentPeriodEnd = sub.CurrentPeriodEnd,
                cancelAtPeriodEnd = sub.CancelAtPeriodEnd
            },
            plan = PlanDto(plan),
            planLabelVi = BillingService.PlanLabelVi(
                sub.Plan, sub.Status, shop!.IsDemoSession),
            isTrial = BillingService.IsTrial(sub.Status, shop!.IsDemoSession),
            usage = new
            {
                workflows = usage.Workflows, seedWorkflows = usage.SeedWorkflows,
                users = usage.Users,
                runsThisMonth = usage.RunsThisMonth,
                periodStart = usage.PeriodStart, periodEnd = usage.PeriodEnd
            },
            invoices = invoices.Select(i => new
            {
                i.Id, i.Plan, i.Amount, i.Currency, i.Status, i.Provider,
                i.ProviderRef, i.PeriodStart, i.PeriodEnd, i.CreatedAt
            }),
            canManage = user.Has(Permissions.BillingManage)
        };
    }

    /// <summary>Simulated checkout: switch plan instantly, simulated invoice.</summary>
    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout(
        [FromBody] CheckoutRequest request, CancellationToken ct)
    {
        var (user, shop, error) = await RequireShopAsync(Permissions.BillingManage, ct);
        if (error is not null) return error;
        string? planKey = Permissions.NormalizeEdition(request.Plan);
        if (planKey is null)
            return BadRequest(new { error = "Gói phải là Free, Pro hoặc Enterprise." });
        BillingService.Plan plan = BillingService.PlanFor(planKey);
        string before = shop!.Edition;
        BillingService.CheckoutResult result =
            await billing.SimulatedCheckoutAsync(shop, plan, ct);
        Audit(user!, "billing.checkout.simulated", shop.TenantId,
            $"{PlanChangeVerb(before, plan.Key)} gói {before} → {plan.Key} (thanh toán giả lập, chưa thu tiền thật).");
        Audit(user!, "billing.change_plan", shop.TenantId,
            $"{PlanChangeVerb(before, plan.Key)} gói {before} → {plan.Key} (giả lập, chưa thu tiền thật).");
        await db.SaveChangesAsync(ct);
        return Ok(new
        {
            simulated = true,
            message = plan.MonthlyPriceVnd > 0
                ? $"Đã nâng lên gói {plan.NameVi} (thanh toán giả lập {VndText(plan.MonthlyPriceVnd)}/tháng — " +
                  "chưa thu tiền thật, không cần thẻ)."
                : $"Đã chuyển về gói {plan.NameVi}.",
            subscription = new
            {
                plan = result.Subscription.Plan, status = result.Subscription.Status,
                currentPeriodEnd = result.Subscription.CurrentPeriodEnd
            },
            invoice = result.Invoice is null ? null : new
            {
                result.Invoice.Id, result.Invoice.Amount, result.Invoice.Currency,
                result.Invoice.Status, result.Invoice.ProviderRef
            }
        });
    }

    /// <summary>Simulated plan change returning the /me payload so the plan
    /// page and the shell header (via /api/auth/me, fresh from DB) agree
    /// immediately after upgrade — no stale Free label.</summary>
    [HttpPost("change-plan")]
    public async Task<IActionResult> ChangePlan(
        [FromBody] CheckoutRequest request, CancellationToken ct)
    {
        var (user, shop, error) = await RequireShopAsync(Permissions.BillingManage, ct);
        if (error is not null) return error;
        string? planKey = Permissions.NormalizeEdition(request.Plan);
        if (planKey is null)
            return BadRequest(new { error = "Gói chưa hợp lệ. Hãy chọn Miễn phí, Pro hoặc Enterprise." });
        BillingService.Plan plan = BillingService.PlanFor(planKey);
        string before = shop!.Edition;
        await billing.SimulatedCheckoutAsync(shop, plan, ct);
        Audit(user!, "billing.change_plan", shop.TenantId,
            $"{PlanChangeVerb(before, plan.Key)} gói {before} → {plan.Key} (giả lập, {VndText(plan.MonthlyPriceVnd)}/tháng, chưa thu tiền thật).");
        await db.SaveChangesAsync(ct);
        return Ok(await MePayloadAsync(user!, shop, ct));
    }

    // MSEC204 (wave15) decision: cancel / cancel-renewal are IDEMPOTENT
    // by design (standard billing API behaviour — a retried/double-clicked
    // cancel must not error or double-apply). First call flips
    // CancelAtPeriodEnd + writes one audit row; repeats return 200 with
    // the same end state, alreadyCancelled=true, and no duplicate audit
    // or state change. Both endpoints behave identically. Documented in
    // docs/SECURITY-TESTING.md; do not "fix" to 409.

    /// <summary>Cancel renewal (simulated, idempotent), returning the
    /// /me payload plus alreadyCancelled.</summary>
    [HttpPost("cancel-renewal")]
    public async Task<IActionResult> CancelRenewal(CancellationToken ct)
    {
        var (user, shop, error) = await RequireShopAsync(Permissions.BillingManage, ct);
        if (error is not null) return error;
        Subscription sub = await billing.EnsureSubscriptionAsync(shop!, ct);
        bool alreadyCancelled = sub.CancelAtPeriodEnd;
        if (!alreadyCancelled)
        {
            sub.CancelAtPeriodEnd = true;
            sub.UpdatedAt = DateTime.UtcNow;
            shop!.SubscriptionStatus = "cancelled";
            Audit(user!, "billing.cancel_renewal", shop.TenantId,
                $"Huỷ gia hạn gói {sub.Plan}; gói hiện tại vẫn dùng tới hết kỳ giả lập.");
            await db.SaveChangesAsync(ct);
        }
        return Ok(await MePayloadAsync(user!, shop!, ct, alreadyCancelled));
    }

    /// <summary>Cancel at period end (simulated, idempotent; plan stays
    /// until period end). Repeat calls: 200 + alreadyCancelled=true.</summary>
    [HttpPost("cancel")]
    public async Task<IActionResult> Cancel(CancellationToken ct)
    {
        var (user, shop, error) = await RequireShopAsync(Permissions.BillingManage, ct);
        if (error is not null) return error;
        Subscription sub = await billing.EnsureSubscriptionAsync(shop!, ct);
        bool alreadyCancelled = sub.CancelAtPeriodEnd;
        if (!alreadyCancelled)
        {
            sub.CancelAtPeriodEnd = true;
            sub.UpdatedAt = DateTime.UtcNow;
            Audit(user!, "billing.cancel", shop!.TenantId,
                $"Huỷ gia hạn gói {sub.Plan} vào cuối kỳ (giả lập).");
            await db.SaveChangesAsync(ct);
        }
        return Ok(new
        {
            simulated = true, cancelAtPeriodEnd = true, alreadyCancelled,
            message = alreadyCancelled
                ? "Gói đã được huỷ gia hạn từ trước (giả lập). Gói hiện tại vẫn dùng tới hết kỳ."
                : "Đã ghi nhận huỷ gia hạn (giả lập). Gói hiện tại vẫn dùng tới hết kỳ."
        });
    }

    /// <summary>
    /// Payment webhook STUB for the future Vietnamese rails (chuyển khoản
    /// ngân hàng / VNPay / MoMo). It never mutates subscriptions, and it
    /// must not acknowledge forged events either (MSEC203):
    ///  - no Billing:PaymentWebhookSecret configured → 503, nothing accepted;
    ///  - secret configured → the caller must send X-Webhook-Signature =
    ///    hex HMAC-SHA256(secret, raw body); mismatch → 401;
    ///  - valid signature → 200 stub acknowledgement (still no mutation
    ///    until a real adapter lands).
    /// webhook/stripe is a legacy alias kept only so old integrations do
    /// not break.
    /// </summary>
    [HttpPost("webhook/payment")]
    [HttpPost("webhook/stripe")]
    public async Task<IActionResult> PaymentWebhook(CancellationToken ct)
    {
        string raw;
        using (var reader = new StreamReader(Request.Body))
            raw = await reader.ReadToEndAsync(ct);
        string? eventType = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("type", out JsonElement typeEl))
                eventType = typeEl.GetString();
        }
        catch (JsonException)
        {
            return BadRequest(new { error = "Payload webhook chưa đúng JSON." });
        }
        string? secret = configuration["Billing:PaymentWebhookSecret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            log.Warn("Payment webhook rejected: Billing:PaymentWebhookSecret " +
                     "is not configured, so no event is accepted (stub).");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                received = false, stub = true, eventType,
                error = "Cổng thanh toán thật (chuyển khoản/VNPay/MoMo) chưa được " +
                        "cấu hình nên hệ thống chưa nhận sự kiện webhook nào. " +
                        "Thanh toán trong bản demo vẫn là giả lập."
            });
        }
        string? signature = Request.Headers["X-Webhook-Signature"].FirstOrDefault()?.Trim();
        byte[] expected = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(raw));
        byte[]? provided = null;
        if (!string.IsNullOrWhiteSpace(signature))
        {
            try { provided = Convert.FromHexString(signature); }
            catch (FormatException) { provided = null; }
        }
        if (provided is null ||
            !CryptographicOperations.FixedTimeEquals(expected, provided))
        {
            log.Warn("Payment webhook rejected: missing/invalid X-Webhook-Signature.");
            return StatusCode(StatusCodes.Status401Unauthorized, new
            {
                received = false, stub = true, eventType,
                error = "Chữ ký webhook không hợp lệ nên sự kiện bị từ chối."
            });
        }
        log.Info("Payment webhook stub received verified event {EventType} " +
                 "(stub: no subscription mutation)", eventType ?? "unknown");
        return Ok(new
        {
            received = true, stub = true, eventType,
            note = "Webhook stub: chữ ký hợp lệ, sự kiện chỉ được ghi nhận, " +
                   "chưa thay đổi subscription."
        });
    }

    /// <summary>Host admin: all subscriptions + simulated revenue.</summary>
    [HttpGet("host/overview")]
    public async Task<IActionResult> HostOverview(CancellationToken ct)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return StatusCode(fresh.Status, new { error = fresh.Error });
        if (!fresh.User!.Has(Permissions.TenantsManage))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Chỉ quản trị hệ thống (host admin) mới xem được tổng quan thanh toán."
            });
        var shops = await db.Shops.AsNoTracking().OrderBy(s => s.TenantId).ToListAsync(ct);
        var subs = await db.Subscriptions.AsNoTracking().ToListAsync(ct);
        var invoices = await db.BillingInvoices.AsNoTracking()
            .OrderByDescending(i => i.Id).Take(100).ToListAsync(ct);
        DateTime monthStart = new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1,
            0, 0, 0, DateTimeKind.Utc);
        decimal mrr = shops.Where(s => !s.IsDemoSession)
            .Sum(s => BillingService.PlanFor(s.Edition).MonthlyPriceVnd);
        return Ok(new
        {
            simulated = true,
            note = "Doanh thu giả lập (chưa nối cổng thanh toán thật).",
            currency = BillingService.Currency,
            mrrSimulatedVnd = mrr,
            // VND invoices only: legacy simulated USD rows (pre-VND
            // unification) must not pollute the VND revenue total.
            revenueThisMonthSimulatedVnd = invoices
                .Where(i => i.Status == "paid" && i.CreatedAt >= monthStart
                    && i.Currency == BillingService.Currency)
                .Sum(i => i.Amount),
            subscriptions = shops.Select(s =>
            {
                Subscription? sub = subs.FirstOrDefault(x => x.TenantId == s.TenantId);
                return new
                {
                    tenantId = s.TenantId, shopName = s.ShopName,
                    plan = BillingService.PlanFor(s.Edition).Key,
                    status = sub?.Status ?? s.SubscriptionStatus,
                    isDemoSession = s.IsDemoSession,
                    demoExpiresAt = s.DemoExpiresAt,
                    monthlyPriceVnd = BillingService.PlanFor(s.Edition).MonthlyPriceVnd,
                    currency = BillingService.Currency,
                    currentPeriodEnd = sub?.CurrentPeriodEnd
                };
            }),
            recentInvoices = invoices.Take(20).Select(i => new
            {
                i.Id, i.TenantId, i.Plan, i.Amount, i.Currency, i.Status,
                i.Provider, i.CreatedAt
            })
        });
    }
}
