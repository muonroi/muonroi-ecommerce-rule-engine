using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Per-visitor demo session isolation: one tap creates an ephemeral tenant
/// (demo-xxxxxxxx) with a guest Admin user and a minimal seed clone
/// (sample workflows, CRUD records, PDF template, promotions, decision
/// tables, org units). The workspace auto-deletes after 2h of inactivity —
/// activity slides the TTL in UserAuthService.ResolveFreshAsync and the
/// recurring BackgroundJobs (Quartz) cleanup job sweeps expired tenants.
/// Guests never touch the shared demo/host tenants, and two guests never
/// see each other's data (tenant scope is enforced from the session).
/// </summary>
public sealed class DemoSessionService(
    AppDbContext db, IConfiguration configuration,
    Muonroi.Logging.Abstractions.IMLog<DemoSessionService> log)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(2);

    /// <summary>Hard caps per demo session (on top of plan quota).</summary>
    public const int MaxDynamicRecords = 200;
    public const int MaxPayloadBytes = 256 * 1024;

    private int MaxActiveSessions =>
        configuration.GetValue("Demo:MaxActiveSessions", 200);

    public sealed record GuestSession(AppUser User, Shop Shop);

    /// <summary>Create a fresh ephemeral workspace. Returns null + error when
    /// the active-session cap is hit (abuse guard).</summary>
    public async Task<(GuestSession? Session, string? Error)> CreateGuestAsync(
        CancellationToken ct = default)
    {
        await CleanupExpiredAsync(db, DateTime.UtcNow, ct);
        int active = await db.Shops.CountAsync(s => s.IsDemoSession, ct);
        if (active >= MaxActiveSessions)
            return (null,
                "Hệ thống đang có quá nhiều phiên dùng thử cùng lúc. " +
                "Hãy chờ vài phút rồi thử lại, hoặc đăng nhập bằng tài khoản demo.");

        string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4))
            .ToLowerInvariant();
        string tenantId = $"demo-{suffix}";
        DateTime now = DateTime.UtcNow;
        var shop = new Shop
        {
            TenantId = tenantId,
            ShopName = "Shop dùng thử của bạn",
            BrandColor = "#0c6b6b",
            // Guest/trial workspaces use Vietnamese đồng scale end to end.
            Currency = "VND",
            HighValueThreshold = VndMoney.HighValueThreshold,
            Edition = "Free",
            SubscriptionStatus = "trialing",
            IsActive = true,
            IsDemoSession = true,
            DemoLastSeenAt = now,
            DemoExpiresAt = now.Add(Ttl)
        };
        var user = new AppUser
        {
            Email = $"guest-{suffix}@demo.local",
            DisplayName = "Khách dùng thử",
            // Random unusable password: guests authenticate only via the
            // issued session token, never by typing credentials.
            PasswordHash = PasswordHasher.Hash(
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
            TenantId = tenantId,
            Role = Permissions.RoleAdmin,
            IsGuest = true,
            IsActive = true
        };
        db.Shops.Add(shop);
        db.Users.Add(user);
        await SeedWorkspaceAsync(tenantId, ct);
        // First Nhật ký entry of the workspace: the guest can see their
        // session start (and later actions) instead of only seed logs.
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = 0, ActorEmail = user.Email,
            Action = "demo.session.create", TargetType = "Tenant",
            TargetId = tenantId, TenantId = tenantId,
            Details = $"Tạo phiên dùng thử riêng (shop {tenantId}); " +
                      "dữ liệu tự xoá sau 2 giờ không hoạt động hoặc khi đăng xuất."
        });
        await db.SaveChangesAsync(ct);
        log.Info("Demo guest session created for tenant {TenantId}, expires {ExpiresAt}",
            tenantId, shop.DemoExpiresAt);
        return (new GuestSession(user, shop), null);
    }

    /// <summary>Minimal seed clone so every Studio area works immediately.</summary>
    private async Task SeedWorkspaceAsync(string tenantId, CancellationToken ct)
    {
        string Json(object value) => JsonSerializer.Serialize(value, SeedData.JsonOptions);

        db.Workflows.Add(new WorkflowDefinition
        {
            TenantId = tenantId, Name = StudioDefaults.DefaultPricingWorkflowName,
            Status = "published", Version = 1,
            CreatedBy = StudioDefaults.SeedCreatedBy,
            GraphJson = Json(StudioDefaults.DefaultWorkflow())
        });
        db.Workflows.Add(new WorkflowDefinition
        {
            TenantId = tenantId, Name = StudioDefaults.CrudSampleWorkflowName,
            Status = "published", Version = 1,
            CreatedBy = StudioDefaults.SeedCreatedBy,
            GraphJson = Json(StudioDefaults.CrudTemplate())
        });
        var template = StudioDefaults.DefaultPdfTemplate();
        db.PdfTemplates.Add(new PdfTemplateDefinition
        {
            TenantId = tenantId, Name = template.Name,
            DocumentType = template.DocumentType, Status = "published",
            Version = 1, TemplateJson = Json(template)
        });
        void Record(string entity, object data) => db.DynamicRecords.Add(new DynamicRecord
        {
            TenantId = tenantId, Entity = entity, DataJson = Json(data)
        });
        // Sample data in VND scale from the shared fashion catalog
        // (SeedData.FashionSampleProducts) with the currency carried on
        // each money record for display. Clean seed only: no QA/XSS
        // payload products, nothing from another session.
        foreach ((string name, string sku, int price, int stock) in SeedData.FashionSampleProducts)
            Record("products", new { name, sku, price, currency = "VND", stock, category = "fashion" });
        Record("customers", new { name = "An Nguyễn", email = "an@example.com", tier = "vip", totalSpent = 5200000, currency = "VND", lastOrderDays = 3 });
        Record("customers", new { name = "Bình Trần", email = "binh@example.com", tier = "standard", totalSpent = 240000, currency = "VND", lastOrderDays = 45 });
        Record("customers", new { name = "Chi Lê", email = "chi@example.com", tier = "gold", totalSpent = 1800000, currency = "VND", lastOrderDays = 10 });
        Record("orders", new { customerName = "An Nguyễn", total = 600000, currency = "VND", quantity = 1, status = "new" });
        Record("promotions", new { code = "WELCOME10", discountPercent = 10, maxDiscount = 50000, currency = "VND", active = true });

        db.Promotions.Add(new PromotionRule
        {
            TenantId = tenantId, Code = "WELCOME10",
            Description = "Giảm 10%, tối đa 50.000đ", DiscountType = "Percent",
            Value = 0.10m, MaxDiscountAmount = 50000m
        });
        foreach (var table in SeedData.BuildTables())
        {
            db.DecisionTables.Add(new DecisionTableRecord
            {
                TenantId = tenantId, TableId = table.Id, Name = table.Name,
                TableJson = Json(table), Version = table.Version
            });
        }
        // Sample org tree so the org-units UI is tryable right away.
        var sales = new OrgUnit { TenantId = tenantId, Name = "Kinh doanh" };
        var ops = new OrgUnit
        {
            TenantId = tenantId, Name = "Vận hành",
            PermissionsJson = Permissions.SerializeExplicit([Permissions.CampaignsManage])
        };
        db.OrgUnits.AddRange(sales, ops);
        db.Subscriptions.Add(new Subscription
        {
            TenantId = tenantId, Plan = "Free", Status = "trialing",
            Provider = "simulated",
            CurrentPeriodStart = DateTime.UtcNow,
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1)
        });
        await Task.CompletedTask;
        _ = ct;
    }

    /// <summary>Delete every expired demo tenant and all of its data.
    /// Returns how many sessions were swept. Static so the Quartz job and
    /// tests can call it with any scoped DbContext.</summary>
    public static async Task<int> CleanupExpiredAsync(
        AppDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var expired = await db.Shops.AsNoTracking()
            .Where(s => s.IsDemoSession && s.DemoExpiresAt != null &&
                        s.DemoExpiresAt <= nowUtc)
            .Select(s => s.TenantId).ToListAsync(ct);
        foreach (string tenantId in expired)
            await DeleteTenantDataAsync(db, tenantId, ct);
        return expired.Count;
    }

    /// <summary>Delete ALL rows belonging to a tenant (every table), then the
    /// shop itself. Used by TTL cleanup and the host demo-reset.</summary>
    public static async Task DeleteTenantDataAsync(
        AppDbContext db, string tenantId, CancellationToken ct = default)
    {
        var runIds = await db.WorkflowRuns.Where(r => r.TenantId == tenantId)
            .Select(r => r.Id).ToListAsync(ct);
        await db.WorkflowStepRuns.Where(s => runIds.Contains(s.RunId)).ExecuteDeleteAsync(ct);
        await db.WorkflowRuns.Where(r => r.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.Workflows.Where(w => w.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.PdfTemplates.Where(t => t.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.DynamicRecords.Where(r => r.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.Outbox.Where(o => o.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.Executions.Where(e => e.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.Promotions.Where(p => p.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.DecisionTables.Where(t => t.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.GeneratedPdfFiles.Where(f => f.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.TenantCredentials.Where(c => c.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.OrgUnits.Where(o => o.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.Subscriptions.Where(s => s.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.BillingInvoices.Where(i => i.TenantId == tenantId).ExecuteDeleteAsync(ct);
        // P4-A: these tenant tables were missing from the sweep, so a
        // deleted guest shop left API keys / delivery history behind.
        await db.TenantApiKeys.Where(k => k.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.NotifyDeliveries.Where(d => d.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.GoldenBaselines.Where(g => g.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.RuleSetControls.Where(r => r.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.AuditLogs.Where(a => a.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.SystemLogs.Where(l => l.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.Users.Where(u => u.TenantId == tenantId && !u.IsHostAdmin)
            .ExecuteDeleteAsync(ct);
        await db.Shops.Where(s => s.TenantId == tenantId).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Host-only reset of the public demo back to clean seed: wipe every
    /// tenant except the seeded default/fashion-shop (which are re-seeded),
    /// delete accumulated runs/executions/outbox/audit/PDF files and
    /// non-seed users. License, env and the host account are untouched
    /// (they do not live in these tables / host user is preserved).
    /// </summary>
    public async Task<object> ResetDemoDataAsync(CancellationToken ct = default)
    {
        var tenantIds = await db.Shops.AsNoTracking()
            .Select(s => s.TenantId).ToListAsync(ct);
        int removedTenants = 0;
        foreach (string tenantId in tenantIds.Where(
                     t => t is not ("default" or "fashion-shop")))
        {
            await DeleteTenantDataAsync(db, tenantId, ct);
            removedTenants++;
        }
        foreach (string tenantId in new[] { "default", "fashion-shop" })
            await DeleteTenantDataAsync(db, tenantId, ct);
        // Non-seed users that lived in removed/seed tenants are gone; host
        // admin (pseudo-tenant "host") survives DeleteTenantDataAsync.
        await SeedData.SeedShopsAsync(db, ct);
        await SeedData.SeedStudioDefaultsAsync(db, ct);
        await SeedData.SeedDemoUserAsync(db, ct);
        // Seed shops start on Free; the public demo shows the licensed tier
        // via dashboard fallback, but billing quota should not block the
        // shared demo account — put the seeded tenants on Enterprise.
        foreach (Shop shop in await db.Shops
                     .Where(s => s.TenantId == "default" || s.TenantId == "fashion-shop")
                     .ToListAsync(ct))
        {
            shop.Edition = "Enterprise";
            shop.SubscriptionStatus = "active";
            if (!await db.Subscriptions.AnyAsync(s => s.TenantId == shop.TenantId, ct))
                db.Subscriptions.Add(new Subscription
                {
                    TenantId = shop.TenantId, Plan = "Enterprise",
                    Status = "active", Provider = "simulated",
                    CurrentPeriodStart = DateTime.UtcNow,
                    CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1)
                });
        }
        await db.SaveChangesAsync(ct);
        log.Warn("Demo data reset to clean seed by host admin; removed {Removed} tenants",
            removedTenants);
        return new { reset = true, removedTenants };
    }
}

/// <summary>Recurring TTL sweep, scheduled through Muonroi.BackgroundJobs
/// (Quartz provider, in-memory store) every 10 minutes. Also runs once at
/// startup so a restart never resurrects expired guest workspaces.</summary>
public sealed class DemoSessionCleanupJob(
    IServiceScopeFactory scopeFactory,
    Muonroi.Logging.Abstractions.IMLog<DemoSessionCleanupJob> log)
{
    public async Task CleanupAsync()
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        int swept = await DemoSessionService.CleanupExpiredAsync(
            db, DateTime.UtcNow);
        if (swept > 0)
            log.Info("Demo session TTL cleanup swept {Count} expired guest workspaces",
                swept);
    }
}
