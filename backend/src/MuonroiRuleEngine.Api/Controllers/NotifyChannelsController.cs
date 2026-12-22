using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Email/Gmail, Slack, Telegram, Zalo OA channels: vault credential CRUD (secret write-only,
/// masked hint on read), test send, and the honest delivery log. Saving a
/// credential or sending requires credentials.manage (same vault permission
/// as Kết nối & khoá, tenant Admin by default);
/// reading status only needs a signed-in tenant user.
/// </summary>
[ApiController]
[Route("api/notify-channels")]
public sealed class NotifyChannelsController(
    NotifyChannelService notify, AppDbContext db, UserAuthService auth,
    IConfiguration config, BillingService billing, AuditService audit) : ControllerBase
{
    public sealed record SaveCredentialRequest(string? Secret, string? TargetId,
        string? RefreshToken = null, string? AppId = null, string? AppSecret = null);
    public sealed record SendRequest(string? Message, string? TargetId);

    [HttpGet]
    public async Task<IActionResult> Status(
        [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (string? tenant, IActionResult? error) = await TenantAccess.ResolveAsync(this, db, auth, config, tenantId, Permissions.DashboardView, ct);
        if (error is not null) return error;
        IReadOnlyList<NotifyChannelService.ChannelStatus> channels =
            await notify.StatusAsync(tenant!, ct);
        return Ok(new { tenantId = tenant, channels });
    }

    [HttpPut("{channel}")]
    public async Task<IActionResult> Save(string channel, [FromBody] SaveCredentialRequest input,
        [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (string? tenant, IActionResult? error) = await TenantAccess.ResolveAsync(
            this, db, auth, config, tenantId, Permissions.CredentialsManage, ct);
        if (error is not null) return error;
        // Connection keys are a Pro-plan feature (public pricing page).
        string? gate = await billing.ProGateMessageAsync(
            tenant!, "Khoá kết nối email/Slack/Telegram/Zalo", ct);
        if (gate is not null)
        {
            UserAuthService.SessionUser? actor = auth.Resolve(HttpContext);
            await audit.RecordAsync(tenant!, actor?.Email ?? "", "plan.gate_blocked",
                $"Bị chặn tính năng gói Pro: khoá kết nối kênh {channel} (shop đang ở gói Miễn phí).",
                actorUserId: actor?.Id ?? 0, ct: ct);
            return StatusCode(StatusCodes.Status403Forbidden,
                new { error = gate, code = "plan_gate_pro" });
        }
        try
        {
            UserAuthService.SessionUser? actor = auth.Resolve(HttpContext);
            NotifyChannelService.ChannelStatus status = await notify.SaveCredentialAsync(
                tenant!, channel, input.Secret ?? "", input.TargetId ?? "", ct,
                input.RefreshToken, input.AppId, input.AppSecret,
                actor?.Email ?? "", actor?.Id ?? 0);
            return Ok(new
            {
                status.Channel, status.Configured, status.SecretHint, status.TargetId,
                status.UpdatedAt, status.HasRefreshToken, status.RefreshHint,
                status.AppId, status.AccessTokenExpiresAt,
                message = "Đã lưu khoá vào két của shop (mã hoá, không hiển thị lại). " +
                          "Bấm Gửi thử để kiểm tra."
            });
        }
        catch (FormatException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpDelete("{channel}")]
    public async Task<IActionResult> Delete(string channel,
        [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (string? tenant, IActionResult? error) = await TenantAccess.ResolveAsync(
            this, db, auth, config, tenantId, Permissions.CredentialsManage, ct);
        if (error is not null) return error;
        try
        {
            UserAuthService.SessionUser? actor = auth.Resolve(HttpContext);
            bool removed = await notify.DeleteCredentialAsync(tenant!, channel, ct,
                actor?.Email ?? "", actor?.Id ?? 0);
            return Ok(new
            {
                removed,
                message = removed
                    ? "Đã xoá khoá. Thông báo qua kênh này sẽ chỉ ghi vào hộp thư đi."
                    : "Kênh này chưa có khoá nào để xoá."
            });
        }
        catch (FormatException ex) { return BadRequest(new { error = ex.Message }); }
    }

    /// <summary>Send now (test or ad-hoc). No credential → outbox, said plainly.</summary>
    [HttpPost("{channel}/send")]
    public async Task<IActionResult> Send(string channel, [FromBody] SendRequest input,
        [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (string? tenant, IActionResult? error) = await TenantAccess.ResolveAsync(
            this, db, auth, config, tenantId, Permissions.CredentialsManage, ct);
        if (error is not null) return error;
        try
        {
            UserAuthService.SessionUser? actor = auth.Resolve(HttpContext);
            NotifyChannelService.SendResult result = await notify.SendAsync(
                tenant!, channel, input.Message ?? "", input.TargetId, ct,
                actor?.Email ?? "", actor?.Id ?? 0);
            return Ok(new { result.Channel, result.Status, result.Message, result.Detail });
        }
        catch (FormatException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [HttpGet("deliveries")]
    public async Task<IActionResult> Deliveries(
        [FromQuery] string? tenantId = null, [FromQuery, Range(1, 100)] int take = 30,
        CancellationToken ct = default)
    {
        (string? tenant, IActionResult? error) = await TenantAccess.ResolveAsync(this, db, auth, config, tenantId, Permissions.DashboardView, ct);
        if (error is not null) return error;
        var deliveries = await notify.RecentDeliveriesAsync(tenant!, take, ct);
        return Ok(deliveries.Select(d => new
        {
            d.Id, d.Channel, d.Status, d.TargetId, d.Message, d.Detail, d.CreatedAt
        }));
    }
}
