using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// "Tạo khuyến mãi" wizard API (P3 nhánh B): preview a percent/fixed
/// promotion on 600.000đ + 400.000đ sample orders (full breakdown +
/// stacking warning) and save it as a real short pricing workflow —
/// plus a real PromotionRule when the owner chose a coupon code.
/// Tenant scope, quota and audit follow the Studio save path exactly.
/// </summary>
[ApiController]
[Route("api/studio/promotion-wizard")]
public sealed class PromotionWizardController(
    AppDbContext db,
    PromotionWizardService wizard,
    WorkflowSaveService saveService,
    TenantScope tenantScope,
    BillingService billing,
    AuditService audit,
    UserAuthService userAuth) : ControllerBase
{
    [HttpPost("preview")]
    public async Task<IActionResult> Preview(
        [FromBody] PromotionWizardService.Input input, CancellationToken ct)
    {
        (PromotionWizardService.Normalized? promo, IReadOnlyList<string> errors) =
            PromotionWizardService.Normalize(input);
        if (promo is null)
            return BadRequest(new { error = errors[0], errors });
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        try
        {
            return Ok(await wizard.PreviewAsync(scope.TenantId!, promo, ct));
        }
        catch (UnknownTenantException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("save")]
    public async Task<IActionResult> Save(
        [FromBody] PromotionWizardService.Input input, CancellationToken ct)
    {
        if (input.Status is not ("draft" or "published"))
            return BadRequest(new
            {
                error = "Trạng thái phải là draft (nháp) hoặc published (đã xuất bản)."
            });
        (PromotionWizardService.Normalized? promo, IReadOnlyList<string> errors) =
            PromotionWizardService.Normalize(input);
        if (promo is null)
            return BadRequest(new { error = errors[0], errors });
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        string tenantId = scope.TenantId!;
        WorkflowGraph graph = PromotionWizardService.BuildGraph(promo);
        var graphErrors = WorkflowValidator.Validate(graph).Errors;
        if (graphErrors.Count > 0)
            return BadRequest(new { error = graphErrors[0].Message, errors = graphErrors });

        using IDisposable quotaLock = await QuotaGate.AcquireAsync(ct);
        bool isNewName = !await db.Workflows.AnyAsync(
            w => w.TenantId == tenantId && w.Name == promo.Name, ct);
        if (isNewName)
        {
            BillingService.QuotaCheck quota =
                await billing.CheckAsync(tenantId, "workflow", ct);
            if (!quota.Allowed)
            {
                // Same audit trail as the Studio save/duplicate paths.
                UserAuthService.SessionUser? quotaActor = userAuth.Resolve(HttpContext);
                await audit.RecordAsync(tenantId, quotaActor?.Email ?? "",
                    "quota.blocked",
                    (quota.ErrorVi ?? "Vượt hạn mức quy trình.") +
                    $" (wizard khuyến mãi “{promo.Name}”)",
                    actorUserId: quotaActor?.Id ?? 0, targetType: "Workflow", ct: ct);
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { error = quota.ErrorVi });
            }
        }

        // Coupon mode: the discount is a real, versioned PromotionRule so
        // the pricing API applies it when (and only when) a customer
        // enters the code. A draft wizard save keeps the code inactive.
        PromotionRule? couponRule = null;
        if (promo.CouponCode is not null)
        {
            int nextVersion = (await db.Promotions
                .Where(p => p.TenantId == tenantId && p.Code == promo.CouponCode)
                .MaxAsync(p => (int?)p.Version, ct) ?? 0) + 1;
            couponRule = new PromotionRule
            {
                TenantId = tenantId, Code = promo.CouponCode,
                Description = "Khuyến mãi " + promo.Summary,
                DiscountType = promo.Mode == "fixed" ? "Fixed" : "Percent",
                Value = promo.Mode == "fixed" ? promo.Value : promo.Value / 100m,
                MinSubtotal = promo.MinSubtotal,
                RequiredTier = promo.RequiredTier,
                IsActive = input.Status == "published",
                Version = nextVersion
            };
            db.Promotions.Add(couponRule);
            await db.SaveChangesAsync(ct);
        }

        WorkflowDefinition def = await saveService.SaveAsync(
            tenantId, promo.Name,
            "Tạo bằng wizard khuyến mãi: " + promo.Summary + ".",
            input.Status, graph, createdBy: "user", agentName: null, ct,
            savedByName: userAuth.Resolve(HttpContext)?.DisplayName);
        // Always audit (actor blank without a session), like the Studio
        // save path — a wizard draft must show in Nhật ký too (P5-C).
        UserAuthService.SessionUser? actor = scope.User ??
            userAuth.Resolve(HttpContext);
        await audit.RecordAsync(tenantId, actor?.Email ?? "",
            input.Status == "published"
                ? "promotion.wizard.publish" : "promotion.wizard.save",
            input.Status == "published"
                ? $"Xuất bản khuyến mãi “{promo.Name}” ({promo.Summary}), " +
                  $"phiên bản {def.Version}."
                : $"Lưu nháp khuyến mãi “{promo.Name}” ({promo.Summary}), " +
                  $"phiên bản {def.Version}.",
            actorUserId: actor?.Id ?? 0, targetType: "Workflow",
            targetId: def.Id.ToString(), ct: ct);

        string howToUse = promo.CouponCode is not null
            ? input.Status == "published"
                ? $"Đã xuất bản. Khách nhập mã {promo.CouponCode} khi đặt hàng thì được " +
                  "giảm; để trống ô mã thì không áp khoản này. Mở quy trình trong " +
                  "“Quy trình của tôi” để chạy thử hoặc sửa tiếp."
                : $"Đã lưu nháp — mã {promo.CouponCode} chưa hoạt động. Xuất bản quy trình " +
                  "này (hoặc lưu lại bằng wizard ở trạng thái xuất bản) để mã bắt đầu áp dụng."
            : input.Status == "published"
                ? "Đã xuất bản thành quy trình tính giá 3 bước để chạy thử/sửa tiếp " +
                  "trong “Quy trình của tôi”. Lưu ý: khuyến mãi không mã chưa tự trừ " +
                  "vào đơn thật — muốn khách được giảm thật, hãy tạo khuyến mãi có " +
                  "mã coupon và đưa mã cho khách nhập khi đặt hàng."
                : "Đã lưu nháp thành quy trình tính giá 3 bước. Mở quy trình trong " +
                  "“Quy trình của tôi”, chạy thử rồi bấm Xuất bản khi sẵn sàng.";
        return Created($"/api/studio/workflows/{def.Id}", new
        {
            workflow = StudioController.WorkflowDto(def),
            coupon = couponRule is null ? null : new
            {
                code = couponRule.Code, active = couponRule.IsActive,
                version = couponRule.Version
            },
            summary = promo.Summary,
            howToUse
        });
    }
}
