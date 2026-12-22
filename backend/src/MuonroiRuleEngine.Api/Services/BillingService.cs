using Microsoft.EntityFrameworkCore;
using Muonroi.Billing.Abstractions;
using Muonroi.Quota.Abstractions;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// SaaS billing on the Muonroi building-block seams:
///  - Plans map onto Muonroi.Quota TenantTier presets (Free / Professional /
///    Enterprise) with product limits for workflows, users and runs/month.
///  - Usage is computed from the DB (source of truth), synced into the
///    ITenantQuotaStore, and checked through ITenantQuotaTracker.
///  - Checkout is SIMULATED (clearly labelled in UI/API): it records a
///    BillableEvent through IBillingProvider (record-only default) and
///    writes a simulated invoice. A chuyển khoản/VNPay/MoMo adapter later replaces the
///    provider + webhook handler without changing this surface.
/// </summary>
public sealed class BillingService(
    AppDbContext db,
    ITenantQuotaStore quotaStore,
    ITenantQuotaTracker quotaTracker,
    IBillingProvider billingProvider,
    IUsageAggregator usageAggregator)
{
    /// <summary>All plan prices/invoices are VND (single currency surface;
    /// the Studio shows 0 ₫ / 449.000 ₫ / 2.490.000 ₫ per month).</summary>
    public const string Currency = "VND";

    public sealed record Plan(string Key, string NameVi, decimal MonthlyPriceVnd,
        int MaxWorkflows, int MaxUsers, int MaxRunsPerMonth, TenantTier Tier,
        string[] FeaturesVi);

    public static readonly Plan[] Plans =
    [
        new("Free", "Miễn phí", 0m, 5, 3, 100, TenantTier.Free,
            ["5 quy trình", "3 người dùng", "100 lượt chạy/tháng", "Thiết kế PDF cơ bản"]),
        new("Pro", "Pro", 449_000m, 50, 20, 5_000, TenantTier.Professional,
            ["50 quy trình", "20 người dùng", "5.000 lượt chạy/tháng",
             "Khoá kết nối Gmail (SMTP)/Slack/Telegram/Zalo OA", "Phòng ban & phân quyền"]),
        new("Enterprise", "Enterprise", 2_490_000m, int.MaxValue, int.MaxValue,
            int.MaxValue, TenantTier.Enterprise,
            ["Không giới hạn quy trình/người dùng/lượt chạy",
             "Đăng nhập thay mặt có kiểm toán", "Hỗ trợ ưu tiên"])
    ];

    /// <summary>Single display label for a tenant's plan, e.g.
    /// "Miễn phí (dùng thử)" for a guest trial, "Pro" otherwise. The plan
    /// always comes from the subscription/edition — never from the server
    /// license tier, which is labelled separately (licenseTier).</summary>
    public static string PlanLabelVi(string? edition, string? subscriptionStatus,
        bool isDemoSession = false)
    {
        Plan plan = PlanFor(edition);
        bool trial = isDemoSession ||
            string.Equals(subscriptionStatus, "trialing",
                StringComparison.OrdinalIgnoreCase);
        return trial ? $"{plan.NameVi} (dùng thử)" : plan.NameVi;
    }

    public static bool IsTrial(string? subscriptionStatus,
        bool isDemoSession = false) =>
        isDemoSession || string.Equals(subscriptionStatus, "trialing",
            StringComparison.OrdinalIgnoreCase);

    public static Plan PlanFor(string? edition) =>
        Plans.FirstOrDefault(p => p.Key.Equals(
            Permissions.NormalizeEdition(edition) ?? "Free",
            StringComparison.OrdinalIgnoreCase)) ?? Plans[0];

    /// <summary>Features sold as Pro-or-above on the public pricing page
    /// (connection keys, org units &amp; permissions).</summary>
    public static bool IsProOrAbove(string? edition) =>
        PlanFor(edition).Key is "Pro" or "Enterprise";

    /// <summary>Thứ hạng gói để phân biệt nâng/hạ (Free &lt; Pro &lt; Enterprise).</summary>
    public static int PlanRank(string? edition) => PlanFor(edition).Key switch
    {
        "Enterprise" => 2,
        "Pro" => 1,
        _ => 0
    };

    public async Task<Plan> CurrentPlanAsync(string tenantId, CancellationToken ct) =>
        PlanFor((await db.Shops.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId, ct))?.Edition);

    /// <summary>Vietnamese Pro-gate block message for a Free shop, or null
    /// when allowed. Callers audit "plan.gate_blocked" when blocked, so the
    /// pricing page and the system always agree.</summary>
    public async Task<string?> ProGateMessageAsync(
        string tenantId, string featureVi, CancellationToken ct)
    {
        Plan plan = await CurrentPlanAsync(tenantId, ct);
        return IsProOrAbove(plan.Key) ? null
            : $"Tính năng “{featureVi}” thuộc gói Pro (bảng giá ghi rõ), " +
              $"shop của bạn đang ở gói {plan.NameVi}. Hãy nâng cấp lên Pro ở mục " +
              "“Gói & thanh toán” rồi thử lại — bản demo nâng cấp giả lập, chưa thu tiền thật.";
    }

    /// <summary>Workflows = user-created workflow names counting toward
    /// quota; SeedWorkflows = sample workflows (CreatedBy="seed" only)
    /// shown for transparency but never charged to quota (P6-C).</summary>
    public sealed record Usage(int Workflows, int Users, int RunsThisMonth,
        DateTime PeriodStart, DateTime PeriodEnd, int SeedWorkflows = 0);

    public async Task<Usage> UsageAsync(string tenantId, CancellationToken ct = default)
    {
        DateTime now = DateTime.UtcNow;
        var periodStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        // P6-C: a workflow name counts toward quota only when the user
        // (or agent) created/saved it. Pure seed samples (every version
        // CreatedBy="seed") are free, so a fresh Free trial starts at
        // 0/5 and can create its first promotion right away.
        var workflowRows = await db.Workflows.AsNoTracking()
            .Where(w => w.TenantId == tenantId)
            .Select(w => new { w.Name, w.CreatedBy }).ToListAsync(ct);
        int workflows = workflowRows
            .Where(w => w.CreatedBy != StudioDefaults.SeedCreatedBy)
            .Select(w => w.Name).Distinct().Count();
        int seedWorkflows = workflowRows.Select(w => w.Name).Distinct()
            .Count(name => workflowRows.Where(w => w.Name == name)
                .All(w => w.CreatedBy == StudioDefaults.SeedCreatedBy));
        int users = await db.Users.CountAsync(u => u.TenantId == tenantId, ct);
        int runs = await db.WorkflowRuns.CountAsync(
            r => r.TenantId == tenantId && r.StartedAt >= periodStart, ct);
        return new Usage(workflows, users, runs, periodStart,
            periodStart.AddMonths(1), seedWorkflows);
    }

    /// <summary>Sync DB usage + plan limits into the building-block quota
    /// store so ITenantQuotaTracker / IUsageAggregator see real numbers.</summary>
    private async Task<Usage> SyncQuotaAsync(
        string tenantId, Plan plan, CancellationToken ct)
    {
        TenantQuota quota = plan.Tier switch
        {
            TenantTier.Enterprise => TenantQuotaPresets.Enterprise,
            TenantTier.Professional => TenantQuotaPresets.Professional,
            _ => TenantQuotaPresets.Free
        };
        quota.TenantId = tenantId;
        quota.MaxJsonWorkflows = plan.MaxWorkflows;
        // Product quota is workflows/users/runs-per-month. The rule engine
        // also reads this tracker for per-rule throttling
        // (RuleEvaluationsPerSecond / ConcurrentExecutions) with counters
        // that never decay in the in-memory store — leaving preset limits
        // here silently breaks pricing after a handful of evaluations.
        // Engine throttling is therefore unlimited; plan quota above is
        // enforced at the product surface.
        quota.MaxRuleEvaluationsPerSecond = int.MaxValue;
        quota.MaxConcurrentExecutions = int.MaxValue;
        quota.MaxRuleExecutionsPerDay = int.MaxValue;
        quota.MaxWorkflowExecutionsPerHour = int.MaxValue;
        await quotaStore.SaveQuotaAsync(tenantId, quota, ct);
        Usage usage = await UsageAsync(tenantId, ct);
        // InMemory store accumulates; reset then record current snapshot.
        await quotaStore.ResetDailyCountersAsync(ct);
        await quotaStore.RecordUsageAsync(
            tenantId, QuotaType.TotalWorkflows, usage.Workflows, ct);
        await quotaStore.RecordUsageAsync(
            tenantId, QuotaType.WorkflowExecutionsPerHour, usage.RunsThisMonth, ct);
        return usage;
    }

    public sealed record QuotaCheck(bool Allowed, string? ErrorVi, Plan Plan, Usage Usage);

    /// <summary>Soft-block check before creating a workflow / user / run.
    /// kind: workflow | user | run. Error is end-user Vietnamese with the
    /// upgrade path; nothing is charged or deleted when blocked.</summary>
    public async Task<QuotaCheck> CheckAsync(
        string tenantId, string kind, CancellationToken ct = default)
    {
        Shop? shop = await db.Shops.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);
        Plan plan = PlanFor(shop?.Edition);
        Usage usage = await SyncQuotaAsync(tenantId, plan, ct);
        bool allowed = kind switch
        {
            // Building-block tracker check for the workflow dimension.
            "workflow" => await quotaTracker.CheckQuotaAsync(
                tenantId, QuotaType.TotalWorkflows, 1, ct),
            "user" => usage.Users < plan.MaxUsers,
            "run" => usage.RunsThisMonth < plan.MaxRunsPerMonth,
            _ => true
        };
        if (allowed) return new QuotaCheck(true, null, plan, usage);
        string what = kind switch
        {
            "workflow" => $"số quy trình ({usage.Workflows}/{plan.MaxWorkflows})",
            "user" => $"số người dùng ({usage.Users}/{plan.MaxUsers})",
            _ => $"số lượt chạy trong tháng ({usage.RunsThisMonth}/{plan.MaxRunsPerMonth})"
        };
        return new QuotaCheck(false,
            $"Shop của bạn đã dùng hết hạn mức {what} của gói {plan.NameVi}. " +
            "Hãy nâng gói ở mục “Gói & thanh toán” để tiếp tục — dữ liệu hiện tại vẫn nguyên vẹn.",
            plan, usage);
    }

    /// <summary>Record a metered run through the billing seam (record-only).</summary>
    public Task RecordRunAsync(string tenantId, CancellationToken ct = default) =>
        billingProvider.RecordAsync(new BillableEvent(
            tenantId, QuotaType.WorkflowExecutionsPerHour, 1, DateTimeOffset.UtcNow), ct);

    /// <summary>Ensure a subscription row exists (lazily from shop edition).</summary>
    public async Task<Subscription> EnsureSubscriptionAsync(
        Shop shop, CancellationToken ct = default)
    {
        Subscription? sub = await db.Subscriptions
            .FirstOrDefaultAsync(s => s.TenantId == shop.TenantId, ct);
        if (sub is not null)
        {
            // One source of truth: an admin edition change (shop.Edition)
            // and the subscription plan must never disagree in the UI.
            string editionKey = PlanFor(shop.Edition).Key;
            if (!string.Equals(sub.Plan, editionKey, StringComparison.Ordinal))
            {
                sub.Plan = editionKey;
                sub.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            return sub;
        }
        sub = new Subscription
        {
            TenantId = shop.TenantId,
            Plan = PlanFor(shop.Edition).Key,
            Status = shop.SubscriptionStatus,
            Provider = "simulated",
            CurrentPeriodStart = DateTime.UtcNow,
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1)
        };
        db.Subscriptions.Add(sub);
        await db.SaveChangesAsync(ct);
        return sub;
    }

    public sealed record CheckoutResult(Subscription Subscription,
        BillingInvoice? Invoice, IReadOnlyList<UsageLineItem> Preview);

    /// <summary>
    /// SIMULATED checkout: no card, no external call. Switches the plan,
    /// writes a simulated paid invoice (when price &gt; 0) and records the
    /// billable event via IBillingProvider. Payment-ready (chuyển khoản/VNPay/MoMo): a real adapter
    /// would create a Checkout Session here and confirm via webhook.
    /// </summary>
    public async Task<CheckoutResult> SimulatedCheckoutAsync(
        Shop shop, Plan plan, CancellationToken ct = default)
    {
        Subscription sub = await EnsureSubscriptionAsync(shop, ct);
        DateTime now = DateTime.UtcNow;
        sub.Plan = plan.Key;
        sub.Status = "active";
        sub.Provider = "simulated";
        sub.CancelAtPeriodEnd = false;
        sub.CurrentPeriodStart = now;
        sub.CurrentPeriodEnd = now.AddMonths(1);
        sub.UpdatedAt = now;
        shop.Edition = plan.Key;
        shop.SubscriptionStatus = "active";
        shop.SubscriptionEndsAt = sub.CurrentPeriodEnd;

        BillingInvoice? invoice = null;
        if (plan.MonthlyPriceVnd > 0)
        {
            invoice = new BillingInvoice
            {
                TenantId = shop.TenantId, Plan = plan.Key,
                Amount = plan.MonthlyPriceVnd, Currency = Currency,
                Status = "paid", Provider = "simulated",
                ProviderRef = $"sim_{Guid.NewGuid():N}"[..20],
                PeriodStart = sub.CurrentPeriodStart,
                PeriodEnd = sub.CurrentPeriodEnd
            };
            db.BillingInvoices.Add(invoice);
        }
        await db.SaveChangesAsync(ct);
        await billingProvider.RecordAsync(new BillableEvent(
            shop.TenantId, QuotaType.TotalWorkflows, 1, DateTimeOffset.UtcNow), ct);
        Usage usage = await SyncQuotaAsync(shop.TenantId, plan, ct);
        var pricing = new PricingPlan(plan.Tier,
            new Dictionary<QuotaType, decimal>(), plan.MonthlyPriceVnd);
        IReadOnlyList<UsageLineItem> preview = await usageAggregator.AggregateAsync(
            shop.TenantId, pricing, usage.PeriodStart, usage.PeriodEnd, ct);
        return new CheckoutResult(sub, invoice, preview);
    }
}

/// <summary>
/// ITenantQuotaStore decorator: tenants with no synced quota yet get an
/// engine-unlimited Enterprise-shaped quota instead of null (the tracker
/// would otherwise fall back to the Free preset and the rule engine would
/// throttle pricing after ~10 rule evaluations — see BillingService).
/// Product plan limits are synced explicitly by BillingService before any
/// quota check, so this default never grants extra product quota.
/// </summary>
public sealed class AppTenantQuotaStore(InMemoryTenantQuotaStore inner)
    : ITenantQuotaStore
{
    public async Task<TenantQuota?> GetQuotaAsync(
        string tenantId, CancellationToken ct = default)
    {
        TenantQuota? quota = await inner.GetQuotaAsync(tenantId, ct);
        if (quota is not null) return quota;
        TenantQuota fallback = TenantQuotaPresets.Enterprise;
        fallback.TenantId = tenantId;
        return fallback;
    }

    public Task SaveQuotaAsync(string tenantId, TenantQuota quota,
        CancellationToken ct = default) =>
        inner.SaveQuotaAsync(tenantId, quota, ct);

    public Task RecordUsageAsync(string tenantId, QuotaType type, int amount,
        CancellationToken ct = default) =>
        inner.RecordUsageAsync(tenantId, type, amount, ct);

    public Task<QuotaUsage> GetUsageAsync(string tenantId,
        CancellationToken ct = default) => inner.GetUsageAsync(tenantId, ct);

    public Task ResetDailyCountersAsync(CancellationToken ct = default) =>
        inner.ResetDailyCountersAsync(ct);
}
