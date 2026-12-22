using Microsoft.AspNetCore.Mvc;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// "Bộ đơn mẫu" (golden set) API: lưu mốc (baseline) kết quả tính giá của
/// các đơn mẫu, chạy lại sau khi đổi khuyến mãi/quy tắc, báo đơn nào đổi
/// và lệch bao nhiêu tiền. Capture/replay/diff là GoldenSetRunner của
/// core (Muonroi.RuleEngine.Testing); xem GoldenOrderService.
/// </summary>
[ApiController]
[Route("api/studio/golden-orders")]
public sealed class GoldenOrdersController(
    AppDbContext db,
    GoldenOrderService golden,
    TenantScope tenantScope,
    AuditService audit,
    UserAuthService userAuth) : ControllerBase
{
    public sealed record TenantInput(string? TenantId);

    public sealed record CompareInput(string? TenantId, WorkflowGraph? Graph);

    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        return Ok(await golden.GetBaselineAsync(scope.TenantId!, ct));
    }

    [HttpPost("capture")]
    public async Task<IActionResult> Capture(
        [FromBody] TenantInput input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId ?? "default", ct);
        if (!scope.Ok) return scope.Error!;
        // MSEC102 (wave15 licensed audit): capture overwrites the tenant
        // golden baseline, so a signed-in user needs workflows.manage as
        // declared — TenantScope alone let a zero-permission session
        // mutate it. ApiKey/public-seed callers (no session user) keep
        // the existing demo behaviour.
        if (scope.User is { } captureUser &&
            !captureUser.Has(Permissions.WorkflowsManage))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Tài khoản của bạn chưa có quyền quản lý quy trình " +
                        "(workflows.manage) nên không lưu được mốc bộ đơn mẫu. " +
                        "Hãy nhờ quản trị shop (Admin) thực hiện hoặc cấp quyền."
            });
        string tenantId = scope.TenantId!;
        try
        {
            GoldenOrderService.BaselineInfo info =
                await golden.CaptureAsync(tenantId, ct);
            UserAuthService.SessionUser? actor = scope.User ??
                userAuth.Resolve(HttpContext);
            await audit.RecordAsync(tenantId, actor?.Email ?? "",
                "golden.capture",
                $"Đã lưu mốc so sánh bộ đơn mẫu phiên bản {info.Version} " +
                $"({info.CaseNames.Count} đơn: {string.Join("; ", info.CaseNames)}).",
                actorUserId: actor?.Id ?? 0, targetType: "GoldenSet", ct: ct);
            return Ok(info);
        }
        catch (UnknownTenantException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>P6-B: so graph đang sửa (wizard/canvas) với bản ĐANG
    /// CHẠY thật trên bộ 5 đơn mẫu — PASS/ĐỔI + delta tiền từng case,
    /// không cần lưu mốc trước.</summary>
    [HttpPost("compare-published")]
    public async Task<IActionResult> ComparePublished(
        [FromBody] CompareInput input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId ?? "default", ct);
        if (!scope.Ok) return scope.Error!;
        try
        {
            return Ok(await golden.CompareWithPublishedAsync(
                scope.TenantId!, input.Graph, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (UnknownTenantException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("run")]
    public async Task<IActionResult> Run(
        [FromBody] TenantInput input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId ?? "default", ct);
        if (!scope.Ok) return scope.Error!;
        try
        {
            return Ok(await golden.RunAsync(scope.TenantId!, ct));
        }
        catch (UnknownTenantException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
