using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.Abstractions.Execution;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// "Tạo khuyến mãi" wizard API (P3 nhánh B): preview a percent/fixed
/// promotion on 600.000đ + 400.000đ sample orders (full breakdown +
/// stacking warning) and save it as a real short pricing workflow —
/// plus a real PromotionRule: Kind="coupon" when the owner chose a code
/// (applies only when entered), Kind="auto" when they did not (P5-A:
/// applies by itself to real orders, toggleable below).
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
    UserAuthService userAuth,
    IRuleIdempotencyStore idempotency,
    RuleStaticAnalysisService ruleAnalysis) : ControllerBase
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

        // Chống chạy trùng khi xuất bản: a double-click / retried POST with
        // the same Idempotency-Key returns the first publish result instead
        // of creating another PromotionRule + workflow version (core
        // IRuleIdempotencyStore). No key = previous behaviour.
        string? idempotencyKey;
        try { idempotencyKey = IdempotentResponses.KeyFrom(HttpContext); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        if (idempotencyKey is null)
        {
            (int status, object payload, string? location) =
                await SaveCoreAsync(input, promo, scope, tenantId, ct);
            return IdempotentResponses.ToResult(this,
                IdempotentResponses.From(status, payload, location),
                replayed: false);
        }
        (IdempotentResponses.Stored stored, bool replayed) =
            await IdempotentResponses.ExecuteOnceAsync(
                idempotency, $"promo-wizard-save:{tenantId}:{idempotencyKey}",
                token => SaveCoreAsync(input, promo, scope, tenantId, token), ct);
        return IdempotentResponses.ToResult(this, stored, replayed);
    }

    private async Task<(int Status, object Payload, string? Location)> SaveCoreAsync(
        PromotionWizardService.Input input, PromotionWizardService.Normalized promo,
        TenantScope.Result scope, string tenantId, CancellationToken ct)
    {
        // Static analysis vs the shop's active auto promotions (branch
        // A): duplicate/stacking findings are warnings the owner sees
        // before publishing and may accept; only a severe conflict
        // blocks a publish. Drafts are never blocked.
        RuleStaticAnalysisService.Report staticAnalysis =
            await ruleAnalysis.AnalyzePromotionAsync(tenantId, promo, ct);
        if (input.Status == "published" && staticAnalysis.HasBlockingConflicts)
            return (StatusCodes.Status400BadRequest, new
            {
                error = staticAnalysis.SummaryVi,
                code = "static-analysis-conflict",
                staticAnalysis
            }, null);

        WorkflowGraph graph = PromotionWizardService.BuildGraph(promo);
        var graphErrors = WorkflowValidator.Validate(graph).Errors;
        if (graphErrors.Count > 0)
            return (StatusCodes.Status400BadRequest,
                new { error = graphErrors[0].Message, errors = graphErrors }, null);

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
                return (StatusCodes.Status403Forbidden,
                    new { error = quota.ErrorVi }, null);
            }
        }

        // The discount is a real, versioned PromotionRule either way:
        // coupon mode applies when (and only when) a customer enters the
        // code; no-code mode (Kind="auto", P5-A) applies by itself to
        // real orders. A draft wizard save keeps the rule inactive.
        PromotionRule? couponRule = null;
        PromotionRule? autoRule = null;
        string ruleCode = promo.CouponCode
            ?? AutoPromotionService.CodeForName(promo.Name);
        int nextVersion = (await db.Promotions
            .Where(p => p.TenantId == tenantId && p.Code == ruleCode)
            .MaxAsync(p => (int?)p.Version, ct) ?? 0) + 1;
        var rule = new PromotionRule
        {
            TenantId = tenantId, Code = ruleCode,
            Kind = promo.CouponCode is not null
                ? AutoPromotionService.KindCoupon : AutoPromotionService.KindAuto,
            Name = promo.CouponCode is not null ? null : promo.Name,
            Description = "Khuyến mãi " + promo.Summary,
            DiscountType = promo.Mode == "fixed" ? "Fixed" : "Percent",
            Value = promo.Mode == "fixed" ? promo.Value : promo.Value / 100m,
            MinSubtotal = promo.MinSubtotal,
            RequiredTier = promo.RequiredTier,
            IsActive = input.Status == "published",
            Version = nextVersion
        };
        db.Promotions.Add(rule);
        await db.SaveChangesAsync(ct);
        if (promo.CouponCode is not null) couponRule = rule; else autoRule = rule;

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
            (input.Status == "published"
                ? $"Xuất bản khuyến mãi “{promo.Name}” ({promo.Summary}), " +
                  $"phiên bản {def.Version}."
                : $"Lưu nháp khuyến mãi “{promo.Name}” ({promo.Summary}), " +
                  $"phiên bản {def.Version}.") +
            (autoRule is null ? ""
                : autoRule.IsActive
                    ? " Khuyến mãi tự động (không mã) đang bật: đơn thật đủ điều kiện sẽ tự được giảm."
                    : " Khuyến mãi tự động (không mã) chưa bật nên đơn thật chưa giảm."),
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
                ? $"Đã xuất bản và đang bật: đơn thật {promo.Summary} sẽ tự được giảm, " +
                  "khách không cần nhập mã. Tạo đơn trong “Dữ liệu”, nhập Excel/CSV " +
                  "hoặc tính giá đều thấy khoản giảm này, cộng dồn với giảm theo hạng " +
                  "và mã coupon (nếu khách có nhập). Muốn dừng, tắt khuyến mãi trong " +
                  "danh sách “Khuyến mãi tự động của shop” ngay trong wizard này."
                : "Đã lưu nháp — khuyến mãi tự động chưa bật nên đơn thật chưa được " +
                  "giảm. Bấm Xuất bản khuyến mãi, hoặc bật trong danh sách “Khuyến mãi " +
                  "tự động của shop” trong wizard này khi sẵn sàng.";
        return (StatusCodes.Status201Created, new
        {
            workflow = StudioController.WorkflowDto(def),
            coupon = couponRule is null ? null : new
            {
                code = couponRule.Code, active = couponRule.IsActive,
                version = couponRule.Version
            },
            autoPromotion = autoRule is null ? null : AutoDto(autoRule),
            summary = promo.Summary,
            howToUse,
            staticAnalysis
        }, $"/api/studio/workflows/{def.Id}");
    }

    private static object AutoDto(PromotionRule rule) => new
    {
        id = rule.Id,
        name = rule.Name ?? rule.Description,
        summary = PromotionWizardService.Describe(
            rule.DiscountType == "Fixed" ? "fixed" : "percent",
            rule.DiscountType == "Fixed" ? rule.Value : rule.Value * 100m,
            rule.MinSubtotal, coupon: null, rule.RequiredTier),
        active = rule.IsActive,
        version = rule.Version,
        minSubtotal = rule.MinSubtotal,
        requiredTier = rule.RequiredTier
    };

    /// <summary>The shop's no-code auto promotions (latest version each),
    /// so the owner can see what is on and switch it off.</summary>
    [HttpGet("auto-promotions")]
    public async Task<IActionResult> AutoPromotions(
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        IReadOnlyList<PromotionRule> rules =
            await AutoPromotionService.LatestAsync(db, scope.TenantId!, ct);
        return Ok(rules.Select(AutoDto));
    }

    public sealed record ToggleInput(string? TenantId, bool Active);

    /// <summary>Bật/tắt một khuyến mãi tự động. Toggling writes a new
    /// version (audit-friendly, like coupon deactivation) and records a
    /// Nhật ký entry; orders created afterwards follow the new state,
    /// orders already created keep the discount they were given.</summary>
    [HttpPost("auto-promotions/{id:int}/toggle")]
    public async Task<IActionResult> ToggleAutoPromotion(
        int id, [FromBody] ToggleInput input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId ?? "default", ct);
        if (!scope.Ok) return scope.Error!;
        string tenantId = scope.TenantId!;
        PromotionRule? any = await db.Promotions.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id && p.TenantId == tenantId &&
                                      p.Kind == AutoPromotionService.KindAuto, ct);
        if (any is null)
            return NotFound(new { error = "Không tìm thấy khuyến mãi tự động này trong shop của bạn." });
        PromotionRule latest = await db.Promotions.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.Code == any.Code)
            .OrderByDescending(p => p.Version).FirstAsync(ct);
        if (latest.IsActive == input.Active)
            return Ok(new
            {
                autoPromotion = AutoDto(latest),
                message = input.Active
                    ? $"Khuyến mãi “{latest.Name}” đã đang bật rồi."
                    : $"Khuyến mãi “{latest.Name}” đã đang tắt rồi."
            });
        var next = new PromotionRule
        {
            TenantId = latest.TenantId, Code = latest.Code, Kind = latest.Kind,
            Name = latest.Name, Description = latest.Description,
            DiscountType = latest.DiscountType, Value = latest.Value,
            MaxDiscountAmount = latest.MaxDiscountAmount,
            MinSubtotal = latest.MinSubtotal, RequiredTier = latest.RequiredTier,
            Category = latest.Category, StartsAt = latest.StartsAt,
            EndsAt = latest.EndsAt, IsActive = input.Active,
            Version = latest.Version + 1
        };
        db.Promotions.Add(next);
        await db.SaveChangesAsync(ct);
        UserAuthService.SessionUser? actor = userAuth.Resolve(HttpContext);
        await audit.RecordAsync(tenantId, actor?.Email ?? "",
            input.Active ? "promotion.auto.enable" : "promotion.auto.disable",
            input.Active
                ? $"Đã bật khuyến mãi tự động “{next.Name}” ({next.Description}): " +
                  "đơn thật đủ điều kiện từ nay sẽ tự được giảm, không cần mã."
                : $"Đã tắt khuyến mãi tự động “{next.Name}” ({next.Description}): " +
                  "đơn tạo từ nay không còn tự giảm theo khuyến mãi này " +
                  "(đơn đã tạo trước đó giữ nguyên).",
            actorUserId: actor?.Id ?? 0, targetType: "Promotion",
            targetId: next.Id.ToString(), ct: ct);
        return Ok(new
        {
            autoPromotion = AutoDto(next),
            message = input.Active
                ? $"Đã bật “{next.Name}”: đơn thật đủ điều kiện sẽ tự được giảm, không cần mã."
                : $"Đã tắt “{next.Name}”: đơn tạo từ nay không còn tự giảm theo khuyến mãi này."
        });
    }
}
