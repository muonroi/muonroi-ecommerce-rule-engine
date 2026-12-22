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
        string featureVi, CancellationToken ct, string? permission = null)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return (null, StatusCode(fresh.Status, new { error = fresh.Error }));
        UserAuthService.SessionUser user = fresh.User!;
        if (permission is not null && !user.Has(permission))
            return (null, StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Tài khoản của bạn chưa được cấp quyền dùng tính năng này. " +
                        "Hãy nhờ quản trị shop cấp quyền trong mục Người dùng & phân quyền."
            }));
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
        CancellationToken ct, string? permission = null)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return (null, StatusCode(fresh.Status, new { error = fresh.Error }));
        if (permission is not null && !fresh.User!.Has(permission))
            return (null, StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Tài khoản của bạn chưa được cấp quyền dùng tính năng này. " +
                        "Hãy nhờ quản trị shop cấp quyền trong mục Người dùng & phân quyền."
            }));
        return (fresh.User, null);
    }

    // ── Tenant API keys ────────────────────────────────────────────────────
    // Chính sách hạ gói (P3-A): khoá Pro tạo khi shop còn Pro/Enterprise
    // KHÔNG bị xoá khi hạ về Miễn phí — chuyển sang "tạm ngưng" (suspended):
    // vẫn xem + thu hồi được, không tạo thêm và không dùng được cho tới khi
    // nâng lại Pro (tự hoạt động lại, không cần tạo khoá mới). Banner và
    // danh sách cùng đọc status này nên không mâu thuẫn nhau.
    private static string KeyStatus(TenantApiKey key, bool isFree) =>
        key.RevokedAt is not null ? "revoked" : isFree ? "suspended" : "active";

    [HttpGet("api/api-keys")]
    public async Task<IActionResult> ListApiKeys(CancellationToken ct)
    {
        var (user, error) = await RequireUserAsync(ct, Permissions.CredentialsManage);
        if (error is not null) return error;
        string plan = (await billing.CurrentPlanAsync(user!.TenantId, ct)).Key;
        bool isFree = !BillingService.IsProOrAbove(plan);
        var rows = await db.TenantApiKeys.AsNoTracking()
            .Where(k => k.TenantId == user!.TenantId)
            .OrderByDescending(k => k.Id).ToListAsync(ct);
        var keys = rows.Select(k => new
        {
            id = k.Id, name = k.Name, prefix = k.Prefix,
            createdByEmail = k.CreatedByEmail, createdAt = k.CreatedAt,
            revokedAt = k.RevokedAt, status = KeyStatus(k, isFree)
        });
        return Ok(new { keys, plan });
    }

    [HttpPost("api/api-keys")]
    public async Task<IActionResult> CreateApiKey(
        [FromBody] CreateApiKeyRequest request, CancellationToken ct)
    {
        var (user, error) = await GateAsync("Khoá API / khoá kết nối", ct, Permissions.CredentialsManage);
        if (error is not null) return error;
        string name = string.IsNullOrWhiteSpace(request.Name) ? "Khoá API" : request.Name.Trim();
        // Chống bấm đúp/thử lại: giao diện gửi Idempotency-Key cho mỗi ý
        // định tạo; cùng một key chỉ tạo đúng một khoá (unique index +
        // tra cứu trước khi tạo). Replay trả lại đúng khoá đã tạo nhưng
        // không kèm khoá gốc — máy chủ chỉ giữ hash, khoá đầy đủ hiện một
        // lần ở phản hồi đầu tiên.
        string? idempotencyKey = Request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim();
        if (idempotencyKey is { Length: > 128 })
            return BadRequest(new { error = "Idempotency-Key quá dài (tối đa 128 ký tự)." });
        if (string.IsNullOrEmpty(idempotencyKey)) idempotencyKey = null;
        if (idempotencyKey is not null)
        {
            TenantApiKey? existing = await db.TenantApiKeys.AsNoTracking()
                .FirstOrDefaultAsync(k => k.TenantId == user!.TenantId &&
                    k.IdempotencyKey == idempotencyKey, ct);
            if (existing is not null) return ReplayResult(existing);
        }
        string rawKey = "muonroi_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24))
            .ToLowerInvariant();
        var key = new TenantApiKey
        {
            TenantId = user!.TenantId, Name = name, Prefix = rawKey[..16],
            KeyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey))),
            CreatedByEmail = user.Email, IdempotencyKey = idempotencyKey
        };
        db.TenantApiKeys.Add(key);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (idempotencyKey is not null)
        {
            // Hai yêu cầu song song cùng key: unique index chặn bản thứ
            // hai — trả lại khoá của yêu cầu thắng thay vì lỗi 500.
            db.Entry(key).State = EntityState.Detached;
            TenantApiKey? winner = await db.TenantApiKeys.AsNoTracking()
                .FirstOrDefaultAsync(k => k.TenantId == user!.TenantId &&
                    k.IdempotencyKey == idempotencyKey, ct);
            if (winner is not null) return ReplayResult(winner);
            throw;
        }
        await audit.RecordAsync(user.TenantId, user.Email, "apikey.create",
            $"Tạo khoá API “{name}” ({key.Prefix}…).", actorUserId: user.Id, ct: ct);
        return Created($"/api/api-keys/{key.Id}", new
        {
            id = key.Id, name = key.Name, prefix = key.Prefix, createdAt = key.CreatedAt,
            status = "active", replayed = false,
            // Shown exactly once; the server stores only the hash.
            apiKey = rawKey,
            note = "Hãy sao chép khoá ngay — vì lý do an toàn, khoá đầy đủ chỉ hiện một lần này."
        });
    }

    private IActionResult ReplayResult(TenantApiKey existing) => Ok(new
    {
        id = existing.Id, name = existing.Name, prefix = existing.Prefix,
        createdAt = existing.CreatedAt, replayed = true,
        status = existing.RevokedAt is not null ? "revoked" : "active",
        apiKey = (string?)null,
        note = "Yêu cầu này đã được xử lý trước đó (chống bấm đúp) nên không tạo thêm khoá mới. " +
               "Khoá đầy đủ chỉ hiện một lần ở lần tạo đầu tiên; nếu đã mất, hãy thu hồi khoá này và tạo khoá khác."
    });

    [HttpDelete("api/api-keys/{id:int}")]
    public async Task<IActionResult> RevokeApiKey(int id, CancellationToken ct)
    {
        var (user, error) = await RequireUserAsync(ct, Permissions.CredentialsManage);
        if (error is not null) return error;
        TenantApiKey? key = await db.TenantApiKeys.FirstOrDefaultAsync(
            k => k.Id == id && k.TenantId == user!.TenantId, ct);
        if (key is null) return NotFound(new { error = "Không tìm thấy khoá API này trong shop của bạn." });
        // Thu hồi vẫn được khi shop đã hạ về Miễn phí (khoá tạm ngưng).
        // Bấm thu hồi lần hai không ghi thêm dòng kiểm toán trùng.
        bool firstRevoke = key.RevokedAt is null;
        key.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (firstRevoke)
            await audit.RecordAsync(user!.TenantId, user.Email, "apikey.revoke",
                $"Thu hồi khoá API “{key.Name}” ({key.Prefix}…).", actorUserId: user.Id, ct: ct);
        return Ok(new { ok = true, id = key.Id, revokedAt = key.RevokedAt, status = "revoked" });
    }

    // ── Org units (shop-facing, Pro-gated) ─────────────────────────────────
    [HttpGet("api/org-units")]
    public async Task<IActionResult> ListOrgUnits(CancellationToken ct)
    {
        var (user, error) = await RequireUserAsync(ct, Permissions.UsersManage);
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
        var (user, error) = await GateAsync("Phòng ban & phân quyền", ct, Permissions.UsersManage);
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
        var (user, error) = await RequireUserAsync(ct, Permissions.UsersManage);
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
