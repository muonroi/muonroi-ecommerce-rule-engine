using System.Text.Json;
using System.Text.RegularExpressions;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Muonroi.Governance.License;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// SaaS-shell admin API (ASP.NET Zero pattern): host admin manages tenants,
/// tenant admin manages own users, dashboard stats are tenant-scoped.
/// Every endpoint resolves the caller fresh from DB (role/permissions/
/// suspension changes apply immediately to existing tokens). All writes are
/// recorded in AuditLogs + IMLog audit; passwords are never logged/audited
/// and a generated temporary password is returned exactly once.
/// </summary>
[ApiController]
[Route("api/admin")]
public sealed partial class AdminApiController(
    AppDbContext db, UserAuthService auth, LicenseState license,
    BillingService billing, DemoSessionService demoSessions,
    Muonroi.Logging.Abstractions.IMLog<AdminApiController> log) : ControllerBase
{
    public sealed record CreateTenantRequest(string? TenantId, string? ShopName,
        string? Edition, string? AdminEmail, string? AdminDisplayName, string? AdminPassword);
    public sealed record CreateUserRequest(string? Email, string? DisplayName,
        string? Role, string? TenantId, string? Password);
    public sealed record ResetPasswordRequest(string? Password);

    private IActionResult Forbidden(string message) =>
        StatusCode(StatusCodes.Status403Forbidden, new { error = message });

    private async Task<(UserAuthService.SessionUser? User, IActionResult? Error)>
        RequireAsync(string? permission, string forbiddenMessage, CancellationToken ct)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return (null, StatusCode(fresh.Status, new { error = fresh.Error }));
        if (permission is not null && !fresh.User!.Has(permission))
            return (null, Forbidden(forbiddenMessage));
        return (fresh.User, null);
    }

    private void Audit(UserAuthService.SessionUser actor, string action, string targetType,
        string targetId, string tenantId, string details)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actor.Id, ActorEmail = actor.Email, Action = action,
            TargetType = targetType, TargetId = targetId, TenantId = tenantId,
            Details = details + (actor.IsImpersonating
                ? $" (đăng nhập thay mặt bởi {actor.ImpersonatedByEmail})" : "")
        });
        log.Audit(action, targetType, targetId, isSuccess: true,
            extraData: new { actor = actor.Email, tenantId, details });
    }

    private static string NormalizeEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    private static bool LooksLikeEmail(string email) =>
        email.Length is >= 3 and <= 254 && email.Contains('@') &&
        email.IndexOf('@') > 0 && email[(email.IndexOf('@') + 1)..].Contains('.');

    private static object TenantDto(Shop s, int userCount) => new
    {
        tenantId = s.TenantId, shopName = s.ShopName, currency = s.Currency,
        edition = BillingService.PlanFor(s.Edition).Key,
        plan = BillingService.PlanFor(s.Edition).Key,
        planLabelVi = BillingService.PlanLabelVi(
            s.Edition, s.SubscriptionStatus, s.IsDemoSession),
        isTrial = BillingService.IsTrial(s.SubscriptionStatus, s.IsDemoSession),
        subscriptionStatus = s.SubscriptionStatus,
        subscriptionEndsAt = s.SubscriptionEndsAt, isActive = s.IsActive,
        isDemoSession = s.IsDemoSession, demoExpiresAt = s.DemoExpiresAt,
        userCount
    };

    private static object UserDto(AppUser u) => new
    {
        id = u.Id, email = u.Email, displayName = u.DisplayName,
        tenantId = u.TenantId, role = u.Role, isHostAdmin = u.IsHostAdmin,
        isActive = u.IsActive,
        permissions = UserAuthService.FromUser(u).PermissionsList,
        explicitPermissions = Permissions.ParseExplicit(u.PermissionsJson),
        isGuest = u.IsGuest, orgUnitId = u.OrgUnitId,
        createdAt = u.CreatedAt
    };

    // ── Tenants ─────────────────────────────────────────────────────────────

    /// <summary>Host admin only: every tenant with edition/subscription + user count.</summary>
    [HttpGet("tenants")]
    public async Task<IActionResult> Tenants(CancellationToken ct)
    {
        var (user, error) = await RequireAsync(Permissions.TenantsManage,
            "Chỉ quản trị hệ thống (host admin) mới xem được danh sách tenant.", ct);
        if (error is not null) return error;
        var shops = await db.Shops.OrderBy(s => s.TenantId).ToListAsync(ct);
        var counts = await db.Users.GroupBy(u => u.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() }).ToListAsync(ct);
        return Ok(shops.Select(s => TenantDto(s,
            counts.FirstOrDefault(c => c.TenantId == s.TenantId)?.Count ?? 0)));
    }

    /// <summary>Host admin only: create a tenant + its first Admin user.
    /// Without adminPassword a strong temporary password is generated and
    /// returned once in temporaryPassword.</summary>
    [HttpPost("tenants")]
    public async Task<IActionResult> CreateTenant(
        [FromBody] CreateTenantRequest request, CancellationToken ct)
    {
        var (actor, error) = await RequireAsync(Permissions.TenantsManage,
            "Chỉ quản trị hệ thống (host admin) mới tạo được tenant.", ct);
        if (error is not null) return error;

        string tenantId = (request.TenantId ?? "").Trim().ToLowerInvariant();
        if (!SlugRegex().IsMatch(tenantId) || tenantId == "host")
            return BadRequest(new
            {
                error = "Mã tenant chưa hợp lệ: chỉ gồm chữ thường, số và dấu gạch ngang " +
                        "(vd cua-hang-abc), và không được là 'host'."
            });
        string shopName = (request.ShopName ?? "").Trim();
        if (shopName.Length == 0)
            return BadRequest(new { error = "Hãy nhập tên shop." });
        string? edition = string.IsNullOrWhiteSpace(request.Edition)
            ? "Free" : Permissions.NormalizeEdition(request.Edition);
        if (edition is null)
            return BadRequest(new { error = "Gói (edition) phải là Free, Pro hoặc Enterprise." });
        string adminEmail = NormalizeEmail(request.AdminEmail);
        if (!LooksLikeEmail(adminEmail))
            return BadRequest(new { error = "Email quản trị chưa hợp lệ. Hãy nhập dạng ten@congty.com." });
        if (request.AdminPassword is { Length: > 0 and < 8 })
            return BadRequest(new { error = "Mật khẩu cần ít nhất 8 ký tự." });
        if (await db.Shops.AnyAsync(s => s.TenantId == tenantId, ct))
            return Conflict(new { error = $"Tenant '{tenantId}' đã tồn tại." });
        if (await db.Users.AnyAsync(u => u.Email == adminEmail, ct))
            return Conflict(new { error = "Email này đã có tài khoản." });

        string? temporaryPassword = string.IsNullOrEmpty(request.AdminPassword)
            ? TemporaryPassword.Generate() : null;
        var shop = new Shop
        {
            TenantId = tenantId, ShopName = shopName, Edition = edition,
            IsActive = true,
            // New shops start on Vietnamese đồng scale.
            Currency = "VND", HighValueThreshold = VndMoney.HighValueThreshold
        };
        var admin = new AppUser
        {
            Email = adminEmail,
            DisplayName = string.IsNullOrWhiteSpace(request.AdminDisplayName)
                ? adminEmail[..adminEmail.IndexOf('@')] : request.AdminDisplayName.Trim(),
            PasswordHash = PasswordHasher.Hash(temporaryPassword ?? request.AdminPassword!),
            TenantId = tenantId, Role = Permissions.RoleAdmin, IsActive = true
        };
        db.Shops.Add(shop);
        db.Users.Add(admin);
        Audit(actor!, "tenant.create", "Tenant", tenantId, tenantId,
            $"Tạo tenant '{tenantId}' ({shopName}, gói {edition}) với quản trị {adminEmail}.");
        await db.SaveChangesAsync(ct);
        return StatusCode(StatusCodes.Status201Created, new
        {
            tenant = TenantDto(shop, 1),
            admin = UserDto(admin),
            temporaryPassword
        });
    }

    /// <summary>Host admin only: rename shop and/or change edition.</summary>
    [HttpPatch("tenants/{tenantId}")]
    public async Task<IActionResult> UpdateTenant(
        string tenantId, [FromBody] JsonElement body, CancellationToken ct)
    {
        var (actor, error) = await RequireAsync(Permissions.TenantsManage,
            "Chỉ quản trị hệ thống (host admin) mới sửa được tenant.", ct);
        if (error is not null) return error;
        Shop? shop = await db.Shops.FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);
        if (shop is null) return NotFound(new { error = $"Không tìm thấy tenant '{tenantId}'." });

        var changes = new List<string>();
        if (body.TryGetProperty("shopName", out JsonElement nameEl) &&
            nameEl.ValueKind == JsonValueKind.String)
        {
            string shopName = (nameEl.GetString() ?? "").Trim();
            if (shopName.Length == 0)
                return BadRequest(new { error = "Tên shop không được để trống." });
            if (shopName != shop.ShopName) changes.Add($"tên shop → {shopName}");
            shop.ShopName = shopName;
        }
        if (body.TryGetProperty("edition", out JsonElement editionEl) &&
            editionEl.ValueKind == JsonValueKind.String)
        {
            string? edition = Permissions.NormalizeEdition(editionEl.GetString());
            if (edition is null)
                return BadRequest(new { error = "Gói (edition) phải là Free, Pro hoặc Enterprise." });
            if (edition != shop.Edition) changes.Add($"gói {shop.Edition} → {edition}");
            shop.Edition = edition;
        }
        Audit(actor!, "tenant.update", "Tenant", tenantId, tenantId,
            changes.Count > 0
                ? $"Cập nhật tenant '{tenantId}': {string.Join(", ", changes)}."
                : $"Cập nhật tenant '{tenantId}' (không thay đổi).");
        await db.SaveChangesAsync(ct);
        int userCount = await db.Users.CountAsync(u => u.TenantId == tenantId, ct);
        return Ok(new { tenant = TenantDto(shop, userCount) });
    }

    [HttpPost("tenants/{tenantId}/suspend")]
    public Task<IActionResult> SuspendTenant(string tenantId, CancellationToken ct) =>
        SetTenantActiveAsync(tenantId, active: false, ct);

    [HttpPost("tenants/{tenantId}/activate")]
    public Task<IActionResult> ActivateTenant(string tenantId, CancellationToken ct) =>
        SetTenantActiveAsync(tenantId, active: true, ct);

    private async Task<IActionResult> SetTenantActiveAsync(
        string tenantId, bool active, CancellationToken ct)
    {
        var (actor, error) = await RequireAsync(Permissions.TenantsManage,
            "Chỉ quản trị hệ thống (host admin) mới tạm ngưng/mở lại tenant.", ct);
        if (error is not null) return error;
        if (tenantId == "host" || tenantId == actor!.TenantId)
            return BadRequest(new { error = "Không thể tạm ngưng tenant của chính quản trị hệ thống." });
        Shop? shop = await db.Shops.FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);
        if (shop is null) return NotFound(new { error = $"Không tìm thấy tenant '{tenantId}'." });
        shop.IsActive = active;
        Audit(actor, active ? "tenant.activate" : "tenant.suspend", "Tenant",
            tenantId, tenantId,
            active ? $"Mở lại tenant '{tenantId}'." : $"Tạm ngưng tenant '{tenantId}'.");
        await db.SaveChangesAsync(ct);
        int userCount = await db.Users.CountAsync(u => u.TenantId == tenantId, ct);
        return Ok(new { tenant = TenantDto(shop, userCount) });
    }

    // ── Users ───────────────────────────────────────────────────────────────

    /// <summary>Tenant admin (users.manage): users of own tenant.
    /// Host admin may pass ?tenantId= to inspect any tenant.</summary>
    [HttpGet("users")]
    public async Task<IActionResult> Users([FromQuery] string? tenantId, CancellationToken ct)
    {
        var (user, error) = await RequireAsync(Permissions.UsersManage,
            "Bạn chưa có quyền quản lý người dùng (users.manage). Hãy nhờ quản trị shop cấp quyền Admin.", ct);
        if (error is not null) return error;
        string scope = user!.IsHostAdmin && !string.IsNullOrWhiteSpace(tenantId)
            ? tenantId : user.TenantId;
        var users = await db.Users.Where(u => u.TenantId == scope)
            .OrderBy(u => u.Email).ToListAsync(ct);
        return Ok(users.Select(UserDto));
    }

    /// <summary>Create a user (users.manage). Tenant admin creates inside own
    /// tenant only; host admin passes tenantId. Without password a temporary
    /// password is generated and returned once.</summary>
    [HttpPost("users")]
    public async Task<IActionResult> CreateUser(
        [FromBody] CreateUserRequest request, CancellationToken ct)
    {
        var (actor, error) = await RequireAsync(Permissions.UsersManage,
            "Bạn chưa có quyền quản lý người dùng (users.manage).", ct);
        if (error is not null) return error;

        string tenantId;
        if (actor!.IsHostAdmin)
        {
            tenantId = (request.TenantId ?? "").Trim();
            if (tenantId.Length == 0 || tenantId == "host")
                return BadRequest(new { error = "Hãy chọn tenant cho người dùng mới." });
        }
        else
        {
            tenantId = actor.TenantId;
            if (!string.IsNullOrWhiteSpace(request.TenantId) &&
                request.TenantId.Trim() != tenantId)
                return Forbidden("Bạn chỉ tạo được người dùng trong shop của mình.");
        }
        if (!await db.Shops.AnyAsync(s => s.TenantId == tenantId, ct))
            return BadRequest(new { error = $"Chưa có shop (tenant) '{tenantId}'." });

        string email = NormalizeEmail(request.Email);
        if (!LooksLikeEmail(email))
            return BadRequest(new { error = "Email chưa hợp lệ. Hãy nhập dạng ten@congty.com." });
        string role = string.IsNullOrWhiteSpace(request.Role)
            ? Permissions.RoleUser : request.Role.Trim();
        if (role is not (Permissions.RoleAdmin or Permissions.RoleUser))
            return BadRequest(new { error = "Vai trò phải là Admin hoặc User." });
        if (request.Password is { Length: > 0 and < 8 })
            return BadRequest(new { error = "Mật khẩu cần ít nhất 8 ký tự." });
        if (await db.Users.AnyAsync(u => u.Email == email, ct))
            return Conflict(new { error = "Email này đã có tài khoản." });
        using IDisposable quotaLock = await QuotaGate.AcquireAsync(ct);
        BillingService.QuotaCheck quota = await billing.CheckAsync(tenantId, "user", ct);
        if (!quota.Allowed)
        {
            Audit(actor!, "quota.blocked", "Tenant", tenantId, tenantId,
                quota.ErrorVi ?? "Vượt hạn mức người dùng.");
            await db.SaveChangesAsync(ct);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = quota.ErrorVi });
        }

        string? temporaryPassword = string.IsNullOrEmpty(request.Password)
            ? TemporaryPassword.Generate() : null;
        var user = new AppUser
        {
            Email = email,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName)
                ? email[..email.IndexOf('@')] : request.DisplayName.Trim(),
            PasswordHash = PasswordHasher.Hash(temporaryPassword ?? request.Password!),
            TenantId = tenantId, Role = role, IsActive = true
        };
        db.Users.Add(user);
        Audit(actor, "user.create", "User", email, tenantId,
            $"Tạo người dùng {email} (vai trò {role}) trong tenant '{tenantId}'.");
        await db.SaveChangesAsync(ct);
        return StatusCode(StatusCodes.Status201Created, new
        {
            user = UserDto(user),
            temporaryPassword
        });
    }

    /// <summary>Load a target user the actor may manage, enforcing tenant scope.</summary>
    private async Task<(AppUser? Target, IActionResult? Error)> LoadManageableUserAsync(
        UserAuthService.SessionUser actor, int id, CancellationToken ct)
    {
        AppUser? target = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (target is null)
            return (null, NotFound(new { error = "Không tìm thấy người dùng." }));
        if (!actor.IsHostAdmin &&
            (target.TenantId != actor.TenantId || target.IsHostAdmin))
            return (null, Forbidden("Bạn chỉ quản lý được người dùng trong shop của mình."));
        return (target, null);
    }

    private async Task<bool> IsLastActiveTenantAdminAsync(AppUser target, CancellationToken ct) =>
        target.Role == Permissions.RoleAdmin && !target.IsHostAdmin &&
        !await db.Users.AnyAsync(u => u.TenantId == target.TenantId && u.Id != target.Id &&
            u.Role == Permissions.RoleAdmin && !u.IsHostAdmin && u.IsActive, ct);

    /// <summary>Change role and/or explicit permissions (users.manage).
    /// permissions: absent = unchanged, null = back to role default,
    /// array = explicit list. Guards: no self-demotion, no demoting the
    /// last tenant Admin, tenant admin cannot grant tenants.manage.</summary>
    [HttpPatch("users/{id:int}")]
    public async Task<IActionResult> UpdateUser(
        int id, [FromBody] JsonElement body, CancellationToken ct)
    {
        var (actor, error) = await RequireAsync(Permissions.UsersManage,
            "Bạn chưa có quyền quản lý người dùng (users.manage).", ct);
        if (error is not null) return error;
        var (target, loadError) = await LoadManageableUserAsync(actor!, id, ct);
        if (loadError is not null) return loadError;

        string newRole = target!.Role;
        if (body.TryGetProperty("role", out JsonElement roleEl) &&
            roleEl.ValueKind == JsonValueKind.String)
        {
            newRole = (roleEl.GetString() ?? "").Trim();
            if (newRole is not (Permissions.RoleAdmin or Permissions.RoleUser))
                return BadRequest(new { error = "Vai trò phải là Admin hoặc User." });
        }

        bool permissionsPresent = body.TryGetProperty("permissions", out JsonElement permEl);
        string[]? newExplicit = Permissions.ParseExplicit(target.PermissionsJson);
        if (permissionsPresent)
        {
            if (permEl.ValueKind == JsonValueKind.Null)
            {
                newExplicit = null;
            }
            else if (permEl.ValueKind == JsonValueKind.Array)
            {
                var list = permEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!.Trim()).ToList();
                string? unknown = list.FirstOrDefault(k => !Permissions.IsKnown(k));
                if (unknown is not null)
                    return BadRequest(new { error = $"Quyền '{unknown}' không tồn tại." });
                if (!actor!.IsHostAdmin &&
                    list.Contains(Permissions.TenantsManage, StringComparer.OrdinalIgnoreCase))
                    return Forbidden("Quyền quản lý tenant (tenants.manage) chỉ dành cho quản trị hệ thống.");
                newExplicit = list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            else
            {
                return BadRequest(new
                {
                    error = "permissions phải là danh sách quyền, hoặc null để về mặc định theo vai trò."
                });
            }
        }

        bool demoting = target.Role == Permissions.RoleAdmin && newRole != Permissions.RoleAdmin;
        if (demoting && actor!.Id == target.Id && !actor.IsHostAdmin)
            return Forbidden("Bạn không thể tự hạ vai trò của chính mình.");
        if (demoting && await IsLastActiveTenantAdminAsync(target, ct))
            return Conflict(new
            {
                error = "Đây là quản trị (Admin) cuối cùng của shop — hãy cấp Admin cho người khác trước."
            });
        if (actor!.Id == target.Id && !actor.IsHostAdmin)
        {
            string[] before = UserAuthService.FromUser(target).PermissionsList;
            string[] after = Permissions.For(newRole, target.IsHostAdmin, newExplicit);
            if (before.Contains(Permissions.UsersManage) &&
                !after.Contains(Permissions.UsersManage))
                return Forbidden("Bạn không thể tự hạ quyền quản lý người dùng của chính mình.");
        }

        var changes = new List<string>();
        if (newRole != target.Role) changes.Add($"vai trò {target.Role} → {newRole}");
        if (permissionsPresent)
            changes.Add(newExplicit is null
                ? "quyền về mặc định theo vai trò"
                : $"quyền riêng: {string.Join(", ", newExplicit)}");
        target.Role = newRole;
        if (permissionsPresent)
            target.PermissionsJson = Permissions.SerializeExplicit(newExplicit);
        if (body.TryGetProperty("orgUnitId", out JsonElement orgEl))
        {
            int? orgUnitId = orgEl.ValueKind == JsonValueKind.Number &&
                orgEl.TryGetInt32(out int oid) ? oid : null;
            if (orgUnitId is { } oid2 &&
                !await db.OrgUnits.AnyAsync(
                    o => o.Id == oid2 && o.TenantId == target.TenantId, ct))
                return BadRequest(new
                {
                    error = "Phòng ban không tồn tại trong shop của người dùng này."
                });
            if (target.OrgUnitId != orgUnitId)
                changes.Add(orgUnitId is null
                    ? "bỏ gán phòng ban" : $"gán phòng ban #{orgUnitId}");
            target.OrgUnitId = orgUnitId;
        }
        Audit(actor, "user.update", "User", target.Id.ToString(), target.TenantId,
            changes.Count > 0
                ? $"Cập nhật người dùng {target.Email}: {string.Join("; ", changes)}."
                : $"Cập nhật người dùng {target.Email} (không thay đổi).");
        await db.SaveChangesAsync(ct);
        return Ok(new { user = UserDto(target) });
    }

    [HttpPost("users/{id:int}/suspend")]
    public Task<IActionResult> SuspendUser(int id, CancellationToken ct) =>
        SetUserActiveAsync(id, active: false, ct);

    [HttpPost("users/{id:int}/activate")]
    public Task<IActionResult> ActivateUser(int id, CancellationToken ct) =>
        SetUserActiveAsync(id, active: true, ct);

    private async Task<IActionResult> SetUserActiveAsync(int id, bool active, CancellationToken ct)
    {
        var (actor, error) = await RequireAsync(Permissions.UsersManage,
            "Bạn chưa có quyền quản lý người dùng (users.manage).", ct);
        if (error is not null) return error;
        var (target, loadError) = await LoadManageableUserAsync(actor!, id, ct);
        if (loadError is not null) return loadError;
        if (!active)
        {
            if (actor!.Id == target!.Id)
                return Forbidden("Bạn không thể tự tạm khoá tài khoản của chính mình.");
            if (await IsLastActiveTenantAdminAsync(target, ct))
                return Conflict(new
                {
                    error = "Đây là quản trị (Admin) cuối cùng của shop — hãy cấp Admin cho người khác trước khi tạm khoá."
                });
            if (target.IsHostAdmin &&
                !await db.Users.AnyAsync(u => u.IsHostAdmin && u.Id != target.Id && u.IsActive, ct))
                return Conflict(new
                {
                    error = "Đây là quản trị hệ thống cuối cùng — không thể tạm khoá."
                });
        }
        target!.IsActive = active;
        Audit(actor!, active ? "user.activate" : "user.suspend", "User",
            target.Id.ToString(), target.TenantId,
            active ? $"Mở lại tài khoản {target.Email}." : $"Tạm khoá tài khoản {target.Email}.");
        await db.SaveChangesAsync(ct);
        return Ok(new { user = UserDto(target) });
    }

    /// <summary>Reset a user's password (users.manage). Without a password a
    /// temporary one is generated and returned once.</summary>
    [HttpPost("users/{id:int}/reset-password")]
    public async Task<IActionResult> ResetPassword(int id, CancellationToken ct)
    {
        // Body is optional: {} or no body at all generates a temporary password.
        ResetPasswordRequest? request = null;
        using (var reader = new StreamReader(Request.Body))
        {
            string raw = await reader.ReadToEndAsync(ct);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { request = JsonSerializer.Deserialize<ResetPasswordRequest>(
                    raw, SeedData.JsonOptions); }
                catch (JsonException)
                {
                    return BadRequest(new { error = "Dữ liệu gửi lên chưa đúng định dạng JSON." });
                }
            }
        }
        var (actor, error) = await RequireAsync(Permissions.UsersManage,
            "Bạn chưa có quyền quản lý người dùng (users.manage).", ct);
        if (error is not null) return error;
        var (target, loadError) = await LoadManageableUserAsync(actor!, id, ct);
        if (loadError is not null) return loadError;
        if (request?.Password is { Length: > 0 and < 8 })
            return BadRequest(new { error = "Mật khẩu cần ít nhất 8 ký tự." });
        string? temporaryPassword = string.IsNullOrEmpty(request?.Password)
            ? TemporaryPassword.Generate() : null;
        target!.PasswordHash = PasswordHasher.Hash(temporaryPassword ?? request!.Password!);
        // Revoke every session issued before the reset (P4-A sv claim).
        target.SessionVersion++;
        Audit(actor!, "user.reset-password", "User", target.Id.ToString(), target.TenantId,
            $"Đặt lại mật khẩu cho {target.Email}.");
        await db.SaveChangesAsync(ct);
        return Ok(new { user = UserDto(target), temporaryPassword });
    }

    /// <summary>Audit trail: host sees everything (optional ?tenantId= filter),
    /// tenant admin only own tenant.</summary>
    [HttpGet("audit")]
    public async Task<IActionResult> AuditTrail(
        [FromQuery] string? tenantId, [FromQuery][Range(1, 200)] int take = 50,
        [FromQuery] string? q = null, CancellationToken ct = default)
    {
        var (actor, error) = await RequireAsync(Permissions.UsersManage,
            "Bạn chưa có quyền xem nhật ký quản trị (users.manage).", ct);
        if (error is not null) return error;
        string? scope = actor!.IsHostAdmin
            ? (string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim())
            : actor.TenantId;
        var query = db.AuditLogs.AsNoTracking().OrderByDescending(a => a.Id).AsQueryable();
        if (scope is not null) query = query.Where(a => a.TenantId == scope);
        if (!string.IsNullOrWhiteSpace(q))
        {
            string needle = q.Trim();
            string[] labelActions = AuditService.ActionsMatchingLabel(needle);
            query = query.Where(a => a.Action.Contains(needle) ||
                a.Details.Contains(needle) || a.ActorEmail.Contains(needle) ||
                labelActions.Contains(a.Action));
        }
        var items = await query.Take(Math.Clamp(take, 1, 200)).ToListAsync(ct);
        return Ok(items.Select(a => new
        {
            id = a.Id, actorUserId = a.ActorUserId, actorEmail = a.ActorEmail,
            action = a.Action, actionLabelVi = AuditService.LabelVi(a.Action),
            targetType = a.TargetType, targetId = a.TargetId,
            tenantId = a.TenantId,
            details = AuditService.SanitizeDetails(a.Details),
            createdAt = a.CreatedAt
        }));
    }

    // ── Impersonation ───────────────────────────────────────────────────────

    public sealed record ImpersonateRequest(string? TenantId, int? UserId);

    /// <summary>Host admin only: sign in as a tenant admin (banner + audit).
    /// Never impersonate another host admin or a suspended account/tenant.
    /// The issued token carries impBy/impEmail claims; ResolveFreshAsync
    /// kills it if the impersonator loses host-admin status.</summary>
    [HttpPost("impersonate")]
    public async Task<IActionResult> Impersonate(
        [FromBody] ImpersonateRequest request, CancellationToken ct)
    {
        var (actor, error) = await RequireAsync(Permissions.TenantsManage,
            "Chỉ quản trị hệ thống (host admin) mới đăng nhập thay mặt được.", ct);
        if (error is not null) return error;
        if (actor!.IsImpersonating)
            return BadRequest(new
            {
                error = "Bạn đang ở trong phiên đăng nhập thay mặt. Hãy thoát phiên này trước."
            });
        AppUser? target = null;
        if (request.UserId is { } userId)
        {
            target = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        }
        else if (!string.IsNullOrWhiteSpace(request.TenantId))
        {
            string tenantId = request.TenantId.Trim();
            target = await db.Users
                .Where(u => u.TenantId == tenantId && !u.IsHostAdmin && u.IsActive)
                .OrderByDescending(u => u.Role == Permissions.RoleAdmin)
                .ThenBy(u => u.Id)
                .FirstOrDefaultAsync(ct);
        }
        if (target is null)
            return NotFound(new
            {
                error = "Không tìm thấy quản trị của shop này để đăng nhập thay mặt."
            });
        if (target.IsHostAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Không thể đăng nhập thay mặt quản trị hệ thống khác."
            });
        if (!target.IsActive)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Tài khoản đích đang bị tạm khoá nên không đăng nhập thay mặt được."
            });
        Shop? shop = await db.Shops.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == target.TenantId, ct);
        if (shop is { IsActive: false })
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Shop đích đang bị tạm ngưng nên không đăng nhập thay mặt được."
            });
        AppUser host = await db.Users.FirstAsync(u => u.Id == actor.Id, ct);
        Audit(actor, "impersonation.start", "User", target.Id.ToString(),
            target.TenantId,
            $"Host {actor.Email} bắt đầu đăng nhập thay mặt {target.Email} " +
            $"(shop {target.TenantId}).");
        await db.SaveChangesAsync(ct);
        UserAuthService.IssuedSession session = auth.Issue(target, host);
        auth.SetSessionCookie(HttpContext, session);
        string[] orgGrants = await UserAuthService.OrgGrantsAsync(db, target, ct);
        return Ok(new
        {
            token = session.Token, tokenType = "Bearer",
            expiresAt = session.ExpiresAt,
            user = new
            {
                id = target.Id, email = target.Email,
                displayName = target.DisplayName, tenantId = target.TenantId,
                role = target.Role, isHostAdmin = false,
                permissions = UserAuthService.FromUser(target, orgGrants).PermissionsList,
                isGuest = target.IsGuest, orgUnitId = target.OrgUnitId,
                isDemoSession = shop?.IsDemoSession ?? false,
                demoExpiresAt = shop?.DemoExpiresAt,
                impersonatedBy = new
                {
                    id = host.Id, email = host.Email, displayName = host.DisplayName
                }
            }
        });
    }

    /// <summary>Exit impersonation: re-issue the host admin's own session.</summary>
    [HttpPost("impersonate/stop")]
    public async Task<IActionResult> StopImpersonation(CancellationToken ct)
    {
        UserAuthService.FreshSession fresh =
            await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return StatusCode(fresh.Status, new { error = fresh.Error });
        UserAuthService.SessionUser current = fresh.User!;
        if (!current.IsImpersonating)
            return BadRequest(new { error = "Bạn không ở trong phiên đăng nhập thay mặt." });
        AppUser host = await db.Users
            .FirstAsync(u => u.Id == current.ImpersonatedById!.Value, ct);
        Audit(current, "impersonation.stop", "User", current.Id.ToString(),
            current.TenantId,
            $"Host {host.Email} kết thúc đăng nhập thay mặt {current.Email} " +
            $"(shop {current.TenantId}).");
        await db.SaveChangesAsync(ct);
        UserAuthService.IssuedSession session = auth.Issue(host);
        auth.SetSessionCookie(HttpContext, session);
        return Ok(new
        {
            token = session.Token, tokenType = "Bearer",
            expiresAt = session.ExpiresAt,
            user = new
            {
                id = host.Id, email = host.Email, displayName = host.DisplayName,
                tenantId = host.TenantId, role = host.Role, isHostAdmin = true,
                permissions = UserAuthService.FromUser(host).PermissionsList,
                isGuest = false, impersonatedBy = (object?)null
            }
        });
    }

    /// <summary>Host admin only: reset the public demo to clean seed
    /// (wipes accumulated data + guest/extra tenants, keeps host account,
    /// license and env). Audited.</summary>
    [HttpPost("demo/reset")]
    public async Task<IActionResult> ResetDemo(CancellationToken ct)
    {
        var (actor, error) = await RequireAsync(Permissions.TenantsManage,
            "Chỉ quản trị hệ thống (host admin) mới đặt lại dữ liệu demo được.", ct);
        if (error is not null) return error;
        object result = await demoSessions.ResetDemoDataAsync(ct);
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actor!.Id, ActorEmail = actor.Email,
            Action = "demo.reset", TargetType = "Tenant", TargetId = "default",
            TenantId = "default",
            Details = $"Host {actor.Email} đặt lại dữ liệu demo về seed sạch."
        });
        await db.SaveChangesAsync(ct);
        return Ok(result);
    }

    // ── Dashboard ───────────────────────────────────────────────────────────

    /// <summary>Tenant-scoped dashboard counts for the Studio home/admin page.</summary>
    [HttpGet("dashboard")]
    public async Task<IActionResult> Dashboard(CancellationToken ct)
    {
        var (user, error) = await RequireAsync(Permissions.DashboardView,
            "Bạn chưa có quyền xem tổng quan (dashboard.view).", ct);
        if (error is not null) return error;
        string tenant = user!.TenantId;
        bool allTenants = user.IsHostAdmin;
        DateTime weekAgo = DateTime.UtcNow.AddDays(-7);
        Shop? shop = await db.Shops.FirstOrDefaultAsync(s => s.TenantId == tenant, ct);
        // Plan/edition is the subscription plan ONLY (guest trial = Free).
        // It must never fall back to the server license tier (Enterprise),
        // which contradicted the Free billing plan; the license tier is
        // reported separately below with its own label.
        // Workflow status counts by LATEST version per (tenant, name) —
        // the same rule the "Quy trình của tôi" list badges use. Counting
        // distinct names across all versions (and across tenants for the
        // host) made Tổng quan disagree with the list (blind round 6:
        // "4 đã xuất bản" while every row read Nháp). A draft whose older
        // published version still runs is counted separately.
        var workflowRows = await db.Workflows.AsNoTracking()
            .Where(w => allTenants || w.TenantId == tenant)
            .Select(w => new { w.TenantId, w.Name, w.Version, w.Status })
            .ToListAsync(ct);
        var latestWorkflows = workflowRows
            .GroupBy(w => (w.TenantId, w.Name))
            .Select(g => new
            {
                Latest = g.OrderByDescending(w => w.Version).First(),
                HasPublished = g.Any(w => w.Status == "published")
            }).ToList();
        string edition = BillingService.PlanFor(shop?.Edition).Key;
        bool isTrial = BillingService.IsTrial(
            shop?.SubscriptionStatus, shop?.IsDemoSession ?? false);
        return Ok(new
        {
            tenantId = tenant,
            shopName = shop?.ShopName,
            edition,
            plan = edition,
            planLabelVi = BillingService.PlanLabelVi(
                edition, shop?.SubscriptionStatus, shop?.IsDemoSession ?? false),
            isTrial,
            isDemoSession = shop?.IsDemoSession ?? false,
            currency = shop?.Currency,
            subscriptionStatus = shop?.SubscriptionStatus,
            isActive = shop?.IsActive ?? true,
            licenseTier = license.TrustedTier.ToString(),
            licenseTierLabelVi = $"Giấy phép máy chủ: {license.TrustedTier}",
            licenseValid = license.IsValid,
            role = user.Role,
            isHostAdmin = user.IsHostAdmin,
            permissions = user.PermissionsList,
            counts = new
            {
                workflows = latestWorkflows.Count,
                workflowsPublished = latestWorkflows.Count(
                    w => w.Latest.Status == "published"),
                workflowsDraft = latestWorkflows.Count(
                    w => w.Latest.Status != "published"),
                workflowsDraftWithPublishedVersion = latestWorkflows.Count(
                    w => w.Latest.Status != "published" && w.HasPublished),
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

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,62}$")]
    private static partial Regex SlugRegex();
}
