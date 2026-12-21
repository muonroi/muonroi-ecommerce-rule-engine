using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Pro-plan features from the public pricing page ("Khoá kết nối",
/// "Phòng ban &amp; phân quyền"): tenant API keys + org units at the
/// shop-facing routes. A Free shop is blocked with a Vietnamese 403 and a
/// plan.gate_blocked audit entry — pricing page and system agree.
/// (The host/tenant-admin tree CRUD stays at /api/admin/org-units.)
/// </summary>
[ApiController]
public sealed class PlanFeaturesController(
    AppDbContext db, UserAuthService auth, BillingService billing, AuditService audit)
    : ControllerBase
{
    public sealed record CreateApiKeyRequest(string? Name);
    public sealed class CreateOrgUnitRequest
    {
        [Required][StringLength(200)] public string? Name { get; set; }
        public string? Description { get; set; }
    }

    private async Task<(UserAuthService.SessionUser? User, IActionResult? Error)> GateAsync(
        string featureVi, CancellationToken ct)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return (null, StatusCode(fresh.Status, new { error = fresh.Error }));
        UserAuthService.SessionUser user = fresh.User!;
        if (user.IsHostAdmin)
            return (null, BadRequest(new
            {
                error = "Quản trị hệ thống (host) không thuộc shop nào; tính năng theo gói thuộc về từng shop."
            }));
        string? gate = await billing.ProGateMessageAsync(user.TenantId, featureVi, ct);
        if (gate is not null)
        {
            await audit.RecordAsync(user.TenantId, user.Email, "plan.gate_blocked",
                $"Bị chặn tính năng gói Pro: {featureVi} (shop đang ở gói Miễn phí).",
                actorUserId: user.Id, ct: ct);
            return (null, StatusCode(StatusCodes.Status403Forbidden,
                new { error = gate, code = "plan_gate_pro" }));
        }
        return (user, null);
    }

    private async Task<(UserAuthService.SessionUser? User, IActionResult? Error)> RequireUserAsync(
        CancellationToken ct)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        return fresh.Ok
            ? (fresh.User, null)
            : (null, StatusCode(fresh.Status, new { error = fresh.Error }));
    }

    // ── Tenant API keys ────────────────────────────────────────────────────
    [HttpGet("api/api-keys")]
    public async Task<IActionResult> ListApiKeys(CancellationToken ct)
    {
        var (user, error) = await RequireUserAsync(ct);
        if (error is not null) return error;
        var keys = await db.TenantApiKeys.AsNoTracking()
            .Where(k => k.TenantId == user!.TenantId)
            .OrderByDescending(k => k.Id)
            .Select(k => new
            {
                id = k.Id, name = k.Name, prefix = k.Prefix,
                createdByEmail = k.CreatedByEmail, createdAt = k.CreatedAt,
                revokedAt = k.RevokedAt
            }).ToListAsync(ct);
        return Ok(new { keys, plan = (await billing.CurrentPlanAsync(user!.TenantId, ct)).Key });
    }

    [HttpPost("api/api-keys")]
    public async Task<IActionResult> CreateApiKey(
        [FromBody] CreateApiKeyRequest request, CancellationToken ct)
    {
        var (user, error) = await GateAsync("Khoá API / khoá kết nối", ct);
        if (error is not null) return error;
        string name = string.IsNullOrWhiteSpace(request.Name) ? "Khoá API" : request.Name.Trim();
        string rawKey = "muonroi_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24))
            .ToLowerInvariant();
        var key = new TenantApiKey
        {
            TenantId = user!.TenantId, Name = name, Prefix = rawKey[..16],
            KeyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey))),
            CreatedByEmail = user.Email
        };
        db.TenantApiKeys.Add(key);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(user.TenantId, user.Email, "apikey.create",
            $"Tạo khoá API “{name}” ({key.Prefix}…).", actorUserId: user.Id, ct: ct);
        return Created($"/api/api-keys/{key.Id}", new
        {
            id = key.Id, name = key.Name, prefix = key.Prefix, createdAt = key.CreatedAt,
            // Shown exactly once; the server stores only the hash.
            apiKey = rawKey,
            note = "Hãy sao chép khoá ngay — vì lý do an toàn, khoá đầy đủ chỉ hiện một lần này."
        });
    }

    [HttpDelete("api/api-keys/{id:int}")]
    public async Task<IActionResult> RevokeApiKey(int id, CancellationToken ct)
    {
        var (user, error) = await RequireUserAsync(ct);
        if (error is not null) return error;
        TenantApiKey? key = await db.TenantApiKeys.FirstOrDefaultAsync(
            k => k.Id == id && k.TenantId == user!.TenantId, ct);
        if (key is null) return NotFound(new { error = "Không tìm thấy khoá API này trong shop của bạn." });
        key.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(user!.TenantId, user.Email, "apikey.revoke",
            $"Thu hồi khoá API “{key.Name}” ({key.Prefix}…).", actorUserId: user.Id, ct: ct);
        return Ok(new { ok = true, id = key.Id, revokedAt = key.RevokedAt });
    }

    // ── Org units (shop-facing, Pro-gated) ─────────────────────────────────
    [HttpGet("api/org-units")]
    public async Task<IActionResult> ListOrgUnits(CancellationToken ct)
    {
        var (user, error) = await RequireUserAsync(ct);
        if (error is not null) return error;
        var units = await db.OrgUnits.AsNoTracking()
            .Where(o => o.TenantId == user!.TenantId).OrderBy(o => o.Name)
            .Select(o => new { id = o.Id, name = o.Name, createdAt = o.CreatedAt })
            .ToListAsync(ct);
        return Ok(new
        {
            orgUnits = units,
            plan = (await billing.CurrentPlanAsync(user!.TenantId, ct)).Key
        });
    }

    [HttpPost("api/org-units")]
    public async Task<IActionResult> CreateOrgUnit(
        [FromBody] CreateOrgUnitRequest request, CancellationToken ct)
    {
        var (user, error) = await GateAsync("Phòng ban & phân quyền", ct);
        if (error is not null) return error;
        string name = (request.Name ?? "").Trim();
        if (name.Length == 0)
            return BadRequest(new { error = "Hãy nhập tên phòng ban." });
        if (await db.OrgUnits.AnyAsync(o => o.TenantId == user!.TenantId && o.Name == name, ct))
            return Conflict(new { error = $"Shop đã có phòng ban “{name}”." });
        var unit = new OrgUnit { TenantId = user!.TenantId, Name = name };
        db.OrgUnits.Add(unit);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(user.TenantId, user.Email, "orgunit.create",
            $"Tạo phòng ban “{name}”.", actorUserId: user.Id, ct: ct);
        return Created($"/api/org-units/{unit.Id}", new
        {
            id = unit.Id, name = unit.Name, createdAt = unit.CreatedAt
        });
    }

    [HttpDelete("api/org-units/{id:int}")]
    public async Task<IActionResult> DeleteOrgUnit(int id, CancellationToken ct)
    {
        var (user, error) = await RequireUserAsync(ct);
        if (error is not null) return error;
        OrgUnit? unit = await db.OrgUnits.FirstOrDefaultAsync(
            o => o.Id == id && o.TenantId == user!.TenantId, ct);
        if (unit is null) return NotFound(new { error = "Không tìm thấy phòng ban này trong shop của bạn." });
        foreach (OrgUnit child in await db.OrgUnits
                     .Where(o => o.TenantId == user!.TenantId && o.ParentId == id).ToListAsync(ct))
            child.ParentId = unit.ParentId;
        foreach (AppUser member in await db.Users
                     .Where(u => u.TenantId == user!.TenantId && u.OrgUnitId == id).ToListAsync(ct))
            member.OrgUnitId = null;
        db.OrgUnits.Remove(unit);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(user!.TenantId, user.Email, "orgunit.delete",
            $"Xoá phòng ban “{unit.Name}”.", actorUserId: user.Id, ct: ct);
        return Ok(new { ok = true, id });
    }
}
