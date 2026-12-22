using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Credentials vault API (per tenant): http-header / smtp / slack-webhook
/// credentials encrypted at rest (AES-256-GCM, see VaultCrypto). Responses
/// expose name/type/last4/created only — secret values are write-only.
/// Every endpoint requires a signed-in user with credentials.manage
/// (tenant Admin by default; host admin may target a tenant via ?tenantId=).
/// Create/delete/test are audit-logged with name/type/last4, never values.
/// </summary>
[ApiController]
[Route("api/studio/credentials")]
public sealed class CredentialsController(
    AppDbContext db,
    UserAuthService auth,
    CredentialVaultService vault,
    INotificationSender sender,
    BillingService billing,
    AuditService audit,
    NotifyChannelService notify,
    Muonroi.Logging.Abstractions.IMLog<CredentialsController> log) : ControllerBase
{
    public sealed record CreateCredentialRequest(
        string? Name, string? Type, Dictionary<string, string?>? Values, string? TenantId);

    private IActionResult Forbidden(string message) =>
        StatusCode(StatusCodes.Status403Forbidden, new { error = message });

    /// <summary>Resolve caller + target tenant. Tenant users are pinned to
    /// their own tenant; host admin may pass ?tenantId= (default: "default"
    /// shop, since the host pseudo-tenant owns no workflows).</summary>
    private async Task<(UserAuthService.SessionUser? User, string TenantId, IActionResult? Error)>
        RequireAsync(string? requestedTenantId, CancellationToken ct)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return (null, "", StatusCode(fresh.Status, new
            {
                error = fresh.Status == StatusCodes.Status401Unauthorized
                    ? "Bạn cần đăng nhập để quản lý khoá kết nối. Hãy đăng nhập ở Muonroi Studio."
                    : fresh.Error
            }));
        UserAuthService.SessionUser user = fresh.User!;
        if (!user.Has(Permissions.CredentialsManage))
            return (null, "", Forbidden(
                "Tài khoản của bạn chưa có quyền quản lý khoá kết nối (credentials.manage). " +
                "Hãy nhờ quản trị shop (Admin) thực hiện hoặc cấp quyền."));
        string tenantId = user.IsHostAdmin
            ? (string.IsNullOrWhiteSpace(requestedTenantId) ? "default" : requestedTenantId.Trim())
            : user.TenantId;
        return (user, tenantId, null);
    }

    private static object Dto(TenantCredential c, bool suspended = false) => new
    {
        id = c.Id,
        tenantId = c.TenantId,
        name = c.Name,
        type = c.Type,
        typeLabel = CredentialVaultService.TypeLabelVi(c.Type),
        last4 = c.Last4,
        createdAt = c.CreatedAt,
        createdByEmail = c.CreatedByEmail,
        // Hạ về Miễn phí: khoá kết nối cũ tạm ngưng dùng (không tạo/kiểm
        // tra thêm), vẫn xem + xoá được; nâng lại Pro tự dùng lại.
        status = suspended ? "suspended" : "active"
    };

    /// <summary>Khoá kết nối thuộc gói Pro theo bảng giá: shop Miễn phí bị
    /// chặn tạo/kiểm tra bằng 403 tiếng Việt + audit plan.gate_blocked
    /// (khớp khoá API/phòng ban ở PlanFeaturesController). Xem + xoá vẫn
    /// được để shop tự dọn khoá cũ sau khi hạ gói.</summary>
    private async Task<IActionResult?> ProGateAsync(
        UserAuthService.SessionUser user, string tenant, CancellationToken ct)
    {
        string? gate = await billing.ProGateMessageAsync(tenant, "Khoá kết nối", ct);
        if (gate is null) return null;
        await audit.RecordAsync(tenant, user.Email, "plan.gate_blocked",
            "Bị chặn tính năng gói Pro: Khoá kết nối (shop đang ở gói Miễn phí).",
            actorUserId: user.Id, ct: ct);
        return StatusCode(StatusCodes.Status403Forbidden,
            new { error = gate, code = "plan_gate_pro" });
    }

    private void Audit(UserAuthService.SessionUser actor, string action,
        TenantCredential credential, string details)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actor.Id, ActorEmail = actor.Email, Action = action,
            TargetType = "Credential", TargetId = credential.Id.ToString(),
            TenantId = credential.TenantId, Details = details
        });
        log.Audit(action, "Credential", credential.Id.ToString(), isSuccess: true,
            extraData: new
            {
                actor = actor.Email, tenantId = credential.TenantId,
                name = credential.Name, type = credential.Type, last4 = credential.Last4
            });
    }

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (UserAuthService.SessionUser? _, string tenant, IActionResult? error) =
            await RequireAsync(tenantId, ct);
        if (error is not null) return error;
        List<TenantCredential> items = await vault.ListAsync(tenant, ct);
        string plan = (await billing.CurrentPlanAsync(tenant, ct)).Key;
        bool suspended = !BillingService.IsProOrAbove(plan);
        return Ok(new
        {
            tenantId = tenant,
            vaultKeyConfigured = vault.KeyConfigured,
            plan,
            items = items.Select(c => Dto(c, suspended))
        });
    }

    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreateCredentialRequest request, CancellationToken ct)
    {
        (UserAuthService.SessionUser? user, string tenant, IActionResult? error) =
            await RequireAsync(request.TenantId, ct);
        if (error is not null) return error;
        if (await ProGateAsync(user!, tenant, ct) is { } gateError) return gateError;

        string name = (request.Name ?? "").Trim();
        if (name.Length is 0 or > 80)
            return BadRequest(new { error = "Hãy đặt tên cho khoá kết nối (tối đa 80 ký tự), ví dụ “Slack đội vận hành”." });
        string type = (request.Type ?? "").Trim().ToLowerInvariant();
        if (!CredentialVaultService.Types.Contains(type))
            return BadRequest(new { error = "Hãy chọn loại khoá: khoá API (header HTTP), Gmail (SMTP), Slack webhook, Telegram bot hoặc Zalo OA." });
        string? validation = CredentialVaultService.ValidateValues(
            type, request.Values ?? [], out Dictionary<string, string> values);
        if (validation is not null)
            return BadRequest(new { error = validation });
        // Telegram/Zalo: the workflow step always uses the shop's one
        // channel key, so saving again replaces it instead of piling up
        // rows that would never be picked. Gmail (SMTP)/Slack/API keep
        // named multiples (the workflow step selects by name).
        bool singleChannelKey = type is CredentialVaultService.TypeTelegramBot
            or CredentialVaultService.TypeZaloOa;
        TenantCredential? existingChannel = singleChannelKey
            ? await vault.FirstOfTypeAsync(tenant, type, ct) : null;
        if (await db.TenantCredentials.AnyAsync(
                c => c.TenantId == tenant && c.Name == name &&
                     (existingChannel == null || c.Id != existingChannel.Id), ct))
            return Conflict(new
            {
                error = $"Đã có khoá kết nối tên “{name}” trong shop này. Hãy đặt tên khác, " +
                        "hoặc xoá khoá cũ trước nếu muốn thay khoá mới."
            });

        TenantCredential credential = singleChannelKey
            ? await vault.UpsertByTypeAsync(tenant, name, type, values, user!.Email, ct)
            : await vault.CreateAsync(tenant, name, type, values, user!.Email, ct);
        if (type == CredentialVaultService.TypeZaloOa &&
            !values.ContainsKey("accessToken"))
        {
            // Trio-only save: renew right away so the shop knows it works
            // (best effort — a failure is retried and reported on send).
            await notify.RefreshZaloAccessTokenAsync(tenant, ct);
            credential = await vault.FirstOfTypeAsync(tenant, type, ct) ?? credential;
        }
        Audit(user, existingChannel is null ? "credential.create" : "credential.save",
            credential,
            $"{(existingChannel is null ? "Tạo" : "Lưu")} khoá " +
            $"{CredentialVaultService.TypeLabelVi(type)} “{name}” (••••{credential.Last4})");
        await db.SaveChangesAsync(ct);
        return Created($"/api/studio/credentials/{credential.Id}", Dto(credential));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(
        int id, [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (UserAuthService.SessionUser? user, string tenant, IActionResult? error) =
            await RequireAsync(tenantId, ct);
        if (error is not null) return error;
        TenantCredential? credential = await vault.FindAsync(tenant, id, ct);
        if (credential is null)
            return NotFound(new { error = "Không tìm thấy khoá kết nối này trong shop của bạn." });
        await vault.DeleteAsync(tenant, id, ct);
        Audit(user!, "credential.delete", credential,
            $"Xoá khoá {CredentialVaultService.TypeLabelVi(credential.Type)} “{credential.Name}” (••••{credential.Last4})");
        await db.SaveChangesAsync(ct);
        return Ok(new { deleted = true, id, name = credential.Name });
    }

    /// <summary>Test a credential: SMTP really connects, Slack really
    /// receives a test message, http-header only validates
    /// decryptability/format (nothing is called, so a wrong key still
    /// passes). The response says which kind of check ran
    /// (checkKind/verified) so the UI never presents a format check as a
    /// verified connection. The result never contains secret values.</summary>
    [HttpPost("{id:int}/test")]
    public async Task<IActionResult> Test(
        int id, [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (UserAuthService.SessionUser? user, string tenant, IActionResult? error) =
            await RequireAsync(tenantId, ct);
        if (error is not null) return error;
        TenantCredential? credential = await vault.FindAsync(tenant, id, ct);
        if (credential is null)
            return NotFound(new { error = "Không tìm thấy khoá kết nối này trong shop của bạn." });
        // Khoá tạm ngưng (shop Miễn phí) không kiểm tra/gửi thử được.
        if (await ProGateAsync(user!, tenant, ct) is { } gateError) return gateError;
        Dictionary<string, string>? values = vault.TryGetValues(credential);
        NotificationSendResult result = values is null
            ? NotificationSendResult.Fail(
                "Không giải mã được khoá này (khoá mã hoá Vault__Key của máy chủ có thể đã thay đổi). " +
                "Hãy xoá và tạo lại khoá kết nối.")
            : await sender.TestAsync(tenant, credential, values, ct);
        Audit(user!, "credential.test", credential,
            $"Kiểm tra khoá {CredentialVaultService.TypeLabelVi(credential.Type)} " +
            $"“{credential.Name}” (••••{credential.Last4}): " +
            (result.Success
                ? result.Verified
                    ? "thành công (đã kết nối/gửi thử thật)."
                    : "qua kiểm tra định dạng (chưa chứng thực với hệ thống đích)."
                : $"thất bại. {AuditService.SanitizeDetails(result.Error)}"));
        await db.SaveChangesAsync(ct);
        string message = result.Success
            ? credential.Type switch
            {
                CredentialVaultService.TypeSmtp =>
                    $"Đã kết nối thật tới máy chủ SMTP của “{credential.Name}”. Bước thông báo/campaign sẽ gửi email thật qua khoá này.",
                CredentialVaultService.TypeSlackWebhook =>
                    $"Đã gửi tin nhắn kiểm tra thật tới Slack qua “{credential.Name}”. Hãy mở kênh Slack để xem.",
                CredentialVaultService.TypeTelegramBot or CredentialVaultService.TypeZaloOa =>
                    $"Khoá “{credential.Name}” chỉ mới qua kiểm tra định dạng — chưa gửi thử nên chưa chứng thực " +
                    "được khoá đúng hay sai. Bấm Gửi thử ngay ở mục Kết nối & khoá này để kiểm tra thật.",
                _ => $"Khoá “{credential.Name}” chỉ mới qua kiểm tra định dạng (giải mã được, đúng dạng header) — " +
                     "chưa gọi thử tới API đích nên chưa chứng thực được khoá đúng hay sai. " +
                     "Khoá chỉ được chứng thực khi bước “Gọi API bên ngoài (HTTP)” chạy thật."
            }
            : result.Error ?? "Kiểm tra kết nối thất bại.";
        return Ok(new
        {
            ok = result.Success,
            // verified = a live system accepted the credential just now.
            // http-header format checks are ok-but-not-verified.
            verified = result.Verified,
            checkKind = result.CheckKind,
            message, id = credential.Id, name = credential.Name
        });
    }
}
