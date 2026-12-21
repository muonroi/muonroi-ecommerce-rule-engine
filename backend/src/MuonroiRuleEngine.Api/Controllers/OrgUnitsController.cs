using System.Text.Json;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Org units (phòng ban/nhóm) inside a tenant: tree CRUD, member counts and
/// permission grants that inherit down the tree (a grant on a parent unit
/// applies to members of all descendant units; effective permissions are
/// resolved fresh on every request in UserAuthService).
/// Tenant admin manages own tenant; host admin may pass ?tenantId=.
/// </summary>
[ApiController]
[Route("api/admin/org-units")]
public sealed class OrgUnitsController(
    AppDbContext db, UserAuthService auth,
    Muonroi.Logging.Abstractions.IMLog<OrgUnitsController> log) : ControllerBase
{
    // Class (not record): validation metadata on a record property throws
    // InvalidOperationException at runtime, on the constructor parameter
    // it is invisible to the SecurityTesting anatomy scanner.
    public sealed class OrgUnitRequest
    {
        [Required][StringLength(200)] public string? Name { get; set; }
        public int? ParentId { get; set; }
        public string[]? Permissions { get; set; }
        public string? TenantId { get; set; }
    }

    private async Task<(UserAuthService.SessionUser? User, string TenantId, IActionResult? Error)>
        RequireAsync(string? requestedTenantId, CancellationToken ct)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return (null, "", StatusCode(fresh.Status, new { error = fresh.Error }));
        UserAuthService.SessionUser user = fresh.User!;
        if (!user.Has(Permissions.UsersManage))
            return (null, "", StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Bạn chưa có quyền quản lý phòng ban (cần quyền quản lý người dùng users.manage)."
            }));
        string tenantId = user.IsHostAdmin
            ? (string.IsNullOrWhiteSpace(requestedTenantId) ? "default" : requestedTenantId.Trim())
            : user.TenantId;
        return (user, tenantId, null);
    }

    private void Audit(UserAuthService.SessionUser actor, string action,
        string targetId, string tenantId, string details)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actor.Id, ActorEmail = actor.Email, Action = action,
            TargetType = "OrgUnit", TargetId = targetId, TenantId = tenantId,
            Details = details + (actor.IsImpersonating
                ? $" (đăng nhập thay mặt bởi {actor.ImpersonatedByEmail})" : "")
        });
        log.Audit(action, "OrgUnit", targetId, isSuccess: true,
            extraData: new { actor = actor.Email, tenantId, details });
    }

    private static string[]? ValidatePermissions(
        string[]? permissions, out string? error)
    {
        error = null;
        if (permissions is null) return null;
        string? unknown = permissions.FirstOrDefault(k => !Permissions.IsKnown(k));
        if (unknown is not null)
        {
            error = $"Quyền '{unknown}' không tồn tại.";
            return null;
        }
        if (permissions.Contains(Permissions.TenantsManage, StringComparer.OrdinalIgnoreCase))
        {
            error = "Quyền quản lý tenant (tenants.manage) chỉ dành cho quản trị hệ thống, " +
                    "không cấp qua phòng ban được.";
            return null;
        }
        return permissions.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<object> TreeDtoAsync(string tenantId, CancellationToken ct)
    {
        var units = await db.OrgUnits.AsNoTracking()
            .Where(o => o.TenantId == tenantId).OrderBy(o => o.Name).ToListAsync(ct);
        var memberCounts = await db.Users.Where(u => u.TenantId == tenantId)
            .GroupBy(u => u.OrgUnitId)
            .Select(g => new { OrgUnitId = g.Key, Count = g.Count() }).ToListAsync(ct);
        object Node(OrgUnit unit) => new
        {
            id = unit.Id, name = unit.Name, parentId = unit.ParentId,
            permissions = Permissions.ParseExplicit(unit.PermissionsJson) ?? [],
            memberCount = memberCounts
                .FirstOrDefault(c => c.OrgUnitId == unit.Id)?.Count ?? 0,
            children = units.Where(u => u.ParentId == unit.Id).Select(Node).ToList()
        };
        return new
        {
            tenantId,
            units = units.Select(u => new
            {
                id = u.Id, name = u.Name, parentId = u.ParentId,
                permissions = Permissions.ParseExplicit(u.PermissionsJson) ?? [],
                memberCount = memberCounts
                    .FirstOrDefault(c => c.OrgUnitId == u.Id)?.Count ?? 0
            }),
            tree = units.Where(u => u.ParentId is null ||
                units.All(p => p.Id != u.ParentId)).Select(Node)
        };
    }

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? tenantId, CancellationToken ct)
    {
        var (_, tenant, error) = await RequireAsync(tenantId, ct);
        if (error is not null) return error;
        return Ok(await TreeDtoAsync(tenant, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] OrgUnitRequest request, CancellationToken ct)
    {
        var (actor, tenant, error) = await RequireAsync(request.TenantId, ct);
        if (error is not null) return error;
        string name = (request.Name ?? "").Trim();
        if (name.Length == 0)
            return BadRequest(new { error = "Hãy nhập tên phòng ban/nhóm." });
        if (request.ParentId is { } parentId &&
            !await db.OrgUnits.AnyAsync(o => o.Id == parentId && o.TenantId == tenant, ct))
            return BadRequest(new { error = "Phòng ban cha không tồn tại trong shop này." });
        string[]? perms = ValidatePermissions(request.Permissions, out string? permError);
        if (permError is not null) return BadRequest(new { error = permError });
        var unit = new OrgUnit
        {
            TenantId = tenant, Name = name, ParentId = request.ParentId,
            PermissionsJson = Permissions.SerializeExplicit(perms)
        };
        db.OrgUnits.Add(unit);
        await db.SaveChangesAsync(ct);
        Audit(actor!, "orgunit.create", unit.Id.ToString(), tenant,
            $"Tạo phòng ban “{name}”" +
            (perms is { Length: > 0 } ? $" với quyền {string.Join(", ", perms)}." : "."));
        await db.SaveChangesAsync(ct);
        return StatusCode(StatusCodes.Status201Created, await TreeDtoAsync(tenant, ct));
    }

    [HttpPatch("{id:int}")]
    public async Task<IActionResult> Update(
        int id, [FromBody] JsonElement body, CancellationToken ct)
    {
        string? requestedTenant = body.TryGetProperty("tenantId", out JsonElement tEl) &&
            tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
        var (actor, tenant, error) = await RequireAsync(requestedTenant, ct);
        if (error is not null) return error;
        OrgUnit? unit = await db.OrgUnits
            .FirstOrDefaultAsync(o => o.Id == id && o.TenantId == tenant, ct);
        if (unit is null)
            return NotFound(new { error = "Không tìm thấy phòng ban này." });

        if (body.TryGetProperty("name", out JsonElement nameEl) &&
            nameEl.ValueKind == JsonValueKind.String)
        {
            string name = (nameEl.GetString() ?? "").Trim();
            if (name.Length == 0)
                return BadRequest(new { error = "Tên phòng ban không được để trống." });
            unit.Name = name;
        }
        if (body.TryGetProperty("parentId", out JsonElement parentEl))
        {
            int? parentId = parentEl.ValueKind == JsonValueKind.Number &&
                parentEl.TryGetInt32(out int pid) ? pid : null;
            if (parentId == unit.Id)
                return BadRequest(new { error = "Phòng ban không thể là cha của chính nó." });
            if (parentId is { } p)
            {
                // Cycle guard: walking up from the new parent must not hit unit.
                var units = await db.OrgUnits.AsNoTracking()
                    .Where(o => o.TenantId == tenant).ToListAsync(ct);
                var byId = units.ToDictionary(o => o.Id);
                if (!byId.ContainsKey(p))
                    return BadRequest(new { error = "Phòng ban cha không tồn tại trong shop này." });
                var seen = new HashSet<int>();
                int? cursor = p;
                while (cursor is { } c && seen.Add(c) && byId.TryGetValue(c, out OrgUnit? node))
                {
                    if (c == unit.Id)
                        return BadRequest(new
                        {
                            error = "Không thể đặt phòng ban con làm cha của phòng ban cha (vòng lặp cây)."
                        });
                    cursor = node.ParentId;
                }
            }
            unit.ParentId = parentId;
        }
        if (body.TryGetProperty("permissions", out JsonElement permEl))
        {
            if (permEl.ValueKind == JsonValueKind.Null)
            {
                unit.PermissionsJson = null;
            }
            else if (permEl.ValueKind == JsonValueKind.Array)
            {
                string[] list = permEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!.Trim()).ToArray();
                string[]? perms = ValidatePermissions(list, out string? permError);
                if (permError is not null) return BadRequest(new { error = permError });
                unit.PermissionsJson = Permissions.SerializeExplicit(perms);
            }
        }
        Audit(actor!, "orgunit.update", unit.Id.ToString(), tenant,
            $"Cập nhật phòng ban “{unit.Name}” (quyền: " +
            $"{string.Join(", ", Permissions.ParseExplicit(unit.PermissionsJson) ?? [])}).");
        await db.SaveChangesAsync(ct);
        return Ok(await TreeDtoAsync(tenant, ct));
    }

    /// <summary>Delete a unit: children move up to its parent, members become
    /// unassigned (nobody is deleted).</summary>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(
        int id, [FromQuery] string? tenantId, CancellationToken ct)
    {
        var (actor, tenant, error) = await RequireAsync(tenantId, ct);
        if (error is not null) return error;
        OrgUnit? unit = await db.OrgUnits
            .FirstOrDefaultAsync(o => o.Id == id && o.TenantId == tenant, ct);
        if (unit is null)
            return NotFound(new { error = "Không tìm thấy phòng ban này." });
        foreach (OrgUnit child in await db.OrgUnits
                     .Where(o => o.TenantId == tenant && o.ParentId == id).ToListAsync(ct))
            child.ParentId = unit.ParentId;
        foreach (AppUser member in await db.Users
                     .Where(u => u.TenantId == tenant && u.OrgUnitId == id).ToListAsync(ct))
            member.OrgUnitId = null;
        db.OrgUnits.Remove(unit);
        Audit(actor!, "orgunit.delete", id.ToString(), tenant,
            $"Xoá phòng ban “{unit.Name}” (nhóm con chuyển lên cấp cha, thành viên bỏ gán).");
        await db.SaveChangesAsync(ct);
        return Ok(await TreeDtoAsync(tenant, ct));
    }
}
