using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Muonroi.Governance.License;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Minimal SaaS-shell admin API (ASP.NET Zero pattern): host admin lists
/// tenants, tenant admin lists own users, dashboard stats are tenant-scoped.
/// All endpoints require login; wrong role/permission -> 403.
/// </summary>
[ApiController]
[Route("api/admin")]
public sealed class AdminApiController(
    AppDbContext db, UserAuthService auth, LicenseState license) : ControllerBase
{
    private UserAuthService.SessionUser? CurrentUser => auth.Resolve(HttpContext);

    private IActionResult Forbidden(string message) =>
        StatusCode(StatusCodes.Status403Forbidden, new { error = message });

    /// <summary>Host admin only: every tenant with edition/subscription + user count.</summary>
    [HttpGet("tenants")]
    public async Task<IActionResult> Tenants(CancellationToken ct)
    {
        UserAuthService.SessionUser? user = CurrentUser;
        if (user is null) return Unauthorized(new { error = "Bạn cần đăng nhập." });
        if (!user.Has(Permissions.TenantsManage))
            return Forbidden("Chỉ quản trị hệ thống (host admin) mới xem được danh sách tenant.");
        var shops = await db.Shops.OrderBy(s => s.TenantId).ToListAsync(ct);
        var counts = await db.Users.GroupBy(u => u.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() }).ToListAsync(ct);
        return Ok(shops.Select(s => new
        {
            tenantId = s.TenantId, shopName = s.ShopName, currency = s.Currency,
            edition = s.Edition, subscriptionStatus = s.SubscriptionStatus,
            subscriptionEndsAt = s.SubscriptionEndsAt,
            userCount = counts.FirstOrDefault(c => c.TenantId == s.TenantId)?.Count ?? 0
        }));
    }

    /// <summary>Tenant admin (users.manage): users of own tenant.
    /// Host admin may pass ?tenantId= to inspect any tenant.</summary>
    [HttpGet("users")]
    public async Task<IActionResult> Users([FromQuery] string? tenantId, CancellationToken ct)
    {
        UserAuthService.SessionUser? user = CurrentUser;
        if (user is null) return Unauthorized(new { error = "Bạn cần đăng nhập." });
        if (!user.Has(Permissions.UsersManage))
            return Forbidden("Bạn chưa có quyền quản lý người dùng (users.manage). Hãy nhờ quản trị shop cấp quyền Admin.");
        string scope = user.IsHostAdmin && !string.IsNullOrWhiteSpace(tenantId)
            ? tenantId : user.TenantId;
        var users = await db.Users.Where(u => u.TenantId == scope)
            .OrderBy(u => u.Email).ToListAsync(ct);
        return Ok(users.Select(u => new
        {
            id = u.Id, email = u.Email, displayName = u.DisplayName,
            tenantId = u.TenantId, role = u.Role, isHostAdmin = u.IsHostAdmin,
            permissions = Permissions.For(u.Role, u.IsHostAdmin), createdAt = u.CreatedAt
        }));
    }

    /// <summary>Tenant-scoped dashboard counts for the Studio home/admin page.</summary>
    [HttpGet("dashboard")]
    public async Task<IActionResult> Dashboard(CancellationToken ct)
    {
        UserAuthService.SessionUser? user = CurrentUser;
        if (user is null) return Unauthorized(new { error = "Bạn cần đăng nhập." });
        if (!user.Has(Permissions.DashboardView))
            return Forbidden("Bạn chưa có quyền xem tổng quan (dashboard.view).");
        string tenant = user.TenantId;
        bool allTenants = user.IsHostAdmin;
        DateTime weekAgo = DateTime.UtcNow.AddDays(-7);
        Shop? shop = await db.Shops.FirstOrDefaultAsync(s => s.TenantId == tenant, ct);
        return Ok(new
        {
            tenantId = tenant,
            shopName = shop?.ShopName,
            edition = shop?.Edition ?? license.TrustedTier.ToString(),
            subscriptionStatus = shop?.SubscriptionStatus,
            licenseTier = license.TrustedTier.ToString(),
            licenseValid = license.IsValid,
            role = user.Role,
            isHostAdmin = user.IsHostAdmin,
            permissions = user.PermissionsList,
            counts = new
            {
                workflows = await db.Workflows
                    .Where(w => allTenants || w.TenantId == tenant)
                    .Select(w => w.Name).Distinct().CountAsync(ct),
                pdfTemplates = await db.PdfTemplates
                    .Where(t => allTenants || t.TenantId == tenant)
                    .Select(t => t.Name).Distinct().CountAsync(ct),
                users = await db.Users.CountAsync(u => allTenants || u.TenantId == tenant, ct),
                tenants = allTenants ? await db.Shops.CountAsync(ct) : 1,
                runsTotal = await db.WorkflowRuns
                    .CountAsync(r => allTenants || r.TenantId == tenant, ct),
                runsLast7Days = await db.WorkflowRuns
                    .CountAsync(r => (allTenants || r.TenantId == tenant) && r.StartedAt >= weekAgo, ct),
                executions = await db.Executions
                    .CountAsync(e => allTenants || e.TenantId == tenant, ct)
            },
            recentRuns = await db.WorkflowRuns
                .Where(r => allTenants || r.TenantId == tenant)
                .OrderByDescending(r => r.StartedAt).Take(5)
                .Select(r => new
                {
                    id = r.Id, workflowName = r.WorkflowName, status = r.Status,
                    triggerType = r.TriggerType, startedAt = r.StartedAt
                }).ToListAsync(ct)
        });
    }
}
