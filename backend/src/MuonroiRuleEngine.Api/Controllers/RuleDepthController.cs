using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Rule-engine depth API (docs/RULE-ENGINE-DEPTH-PLAN.md): dynamic ruleset
/// control plane (publish/approve/canary/rollback/execute/shadow), CEP abuse
/// patterns, deterministic Proliferation scenarios, AuthZ shadow evaluation.
/// Mutations need a signed-in user with workflows.manage (settings.manage for
/// approval decisions) or the ApiKey; reads are tenant-scoped.
/// </summary>
[ApiController]
[Route("api/rule-depth")]
public sealed class RuleDepthController(
    AppDbContext db,
    UserAuthService auth,
    TenantScope tenantScope,
    RuleDepthService depth,
    CepAbuseService cep,
    AuthzShadowService authz,
    AuditService audit,
    IConfiguration configuration) : ControllerBase
{
    public sealed record PublishRequest(
        string? WorkflowName, WorkflowGraph? Graph, string? RulesetJson,
        bool RequireApproval = false);
    public sealed record ExecuteRequest(Dictionary<string, JsonElement>? Facts);
    public sealed record ShadowRequest(
        string? WorkflowName, WorkflowGraph Graph,
        Dictionary<string, JsonElement>? Facts);
    public sealed record DecideRequest(bool Approve, string? Reason);
    public sealed record CanaryRequest(string? CanaryTenantId, int? CanaryPercent);
    public sealed record CepEventRequest(
        string Kind, string CustomerId, string? CouponCode, decimal? Amount,
        DateTime? TimestampUtc);

    private bool ApiKeyOk()
    {
        string? apiKey = configuration["ApiKey"];
        return !string.IsNullOrWhiteSpace(apiKey) &&
               string.Equals(Request.Headers["X-Api-Key"], apiKey, StringComparison.Ordinal);
    }

    /// <summary>Resolve (tenantId, actor) for a mutation: ApiKey acts on the
    /// requested tenant; a session user acts on their own tenant (host admin
    /// may target any) and must hold the permission.</summary>
    private async Task<(string? TenantId, string Actor, IActionResult? Error)>
        RequireMutationAsync(string? requestedTenant, string permission,
            CancellationToken ct)
    {
        string requested = string.IsNullOrWhiteSpace(requestedTenant)
            ? "default" : requestedTenant.Trim();
        if (ApiKeyOk()) return (requested, "api-key", null);
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return (null, "", StatusCode(fresh.Status, new
            {
                error = "Bạn cần đăng nhập để thực hiện thao tác này. " +
                        "Hãy đăng nhập ở Muonroi Studio — có sẵn tài khoản demo để thử ngay."
            }));
        UserAuthService.SessionUser user = fresh.User!;
        if (!user.Has(permission))
            return (null, "", StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = $"Tài khoản của bạn chưa có quyền {permission}. " +
                        "Hãy nhờ quản trị shop (Admin) thực hiện hoặc cấp quyền."
            }));
        return (user.IsHostAdmin ? requested : user.TenantId, user.Email, null);
    }

    private static Dictionary<string, object?> NormalizeFacts(
        Dictionary<string, JsonElement>? facts)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, JsonElement value) in facts ?? [])
            result[key] = DynamicWorkflowEngine.NormalizeFactValue(value);
        return result;
    }

    private async Task<IActionResult> RunAsync(Func<Task<object>> action)
    {
        try { return Ok(await action()); }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Muonroi.Core.Abstractions.Exceptions.MException ex)
        {
            // The new core validates tenant/workflow segments and versions
            // itself and throws MInternalException/MArgumentException for
            // bad caller input (invalid characters, version <= 0, unknown
            // ruleset). That is a 400 for the shop owner, not a 500.
            return BadRequest(new { error = FriendlyCoreError(ex) });
        }
    }

    private static string FriendlyCoreError(Exception ex)
    {
        string message = ex.Message;
        if (message.Contains("invalid characters", StringComparison.OrdinalIgnoreCase))
            return "Mã shop hoặc tên bộ quy tắc chứa ký tự không hợp lệ. " +
                   "Hãy kiểm tra lại mã shop/tên bộ quy tắc rồi thử lại.";
        if (message.Contains("Version must be greater than zero", StringComparison.OrdinalIgnoreCase))
            return "Số phiên bản phải lớn hơn 0. Hãy chọn một phiên bản hợp lệ trong danh sách.";
        if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return "Không tìm thấy bộ quy tắc/phiên bản này trong shop của bạn. " +
                   "Hãy tải lại danh sách rồi thử lại.";
        return "Yêu cầu chưa hợp lệ nên hệ thống chưa thực hiện được. " +
               $"Chi tiết từ engine: {message}";
    }

    // ── Control plane ────────────────────────────────────────────────────

    [HttpGet("rulesets")]
    public async Task<IActionResult> ListRulesets(
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        return await RunAsync(async () =>
        {
            IReadOnlyList<string> names = await depth.ListRulesetsAsync(scope.TenantId!, ct);
            return new { tenantId = scope.TenantId, rulesets = names };
        });
    }

    [HttpPost("rulesets/publish")]
    public async Task<IActionResult> Publish(
        [FromBody] PublishRequest request,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.WorkflowsManage, ct);
        if (error is not null) return error;
        string name = request.WorkflowName ?? request.Graph?.Workflow ?? "ruleset";
        return await RunAsync(async () =>
        {
            RuleDepthService.PublishResult result = request.Graph is not null
                ? await depth.PublishGraphAsync(tenant!, name, request.Graph, actor,
                    request.RequireApproval, ct)
                : await depth.PublishJsonAsync(tenant!, name,
                    request.RulesetJson ?? throw new InvalidOperationException(
                        "Hãy gửi graph (quy trình Studio) hoặc rulesetJson (flow-graph)."),
                    actor, request.RequireApproval, compiled: null, ct);
            // Ruleset publish is a publish like any other: Nhật ký must
            // show it (searchable by ruleset/workflow name), P5-C.
            await audit.RecordAsync(tenant!, actor.Contains('@') ? actor : "",
                "ruleset.publish",
                $"Xuất bản bộ quy tắc (ruleset) “{name}”" +
                (request.RequireApproval ? " (chờ duyệt)." : "."),
                targetType: "Ruleset", targetId: name, ct: ct);
            return result;
        });
    }

    [HttpGet("rulesets/{workflowName}/versions")]
    public async Task<IActionResult> Versions(
        string workflowName, [FromQuery] string tenantId = "default",
        CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        return await RunAsync(async () =>
            await depth.VersionsAsync(scope.TenantId!, workflowName, ct));
    }

    [HttpPost("rulesets/{workflowName}/versions/{version:int}/decide")]
    public async Task<IActionResult> Decide(
        string workflowName, int version, [FromBody] DecideRequest request,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.SettingsManage, ct);
        if (error is not null) return error;
        return await RunAsync(() => depth.DecideAsync(
            tenant!, workflowName, version, request.Approve, actor, request.Reason, ct));
    }

    [HttpPost("rulesets/{workflowName}/versions/{version:int}/activate")]
    public async Task<IActionResult> Activate(
        string workflowName, int version,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.SettingsManage, ct);
        if (error is not null) return error;
        return await RunAsync(() => depth.ActivateAsync(
            tenant!, workflowName, version, actor, ct));
    }

    [HttpPost("rulesets/{workflowName}/versions/{version:int}/canary")]
    public async Task<IActionResult> StartCanary(
        string workflowName, int version, [FromBody] CanaryRequest request,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.SettingsManage, ct);
        if (error is not null) return error;
        return await RunAsync(() => depth.StartCanaryAsync(
            tenant!, workflowName, version, request.CanaryTenantId,
            request.CanaryPercent, actor, ct));
    }

    [HttpPost("rulesets/{workflowName}/versions/{version:int}/canary/promote")]
    public async Task<IActionResult> PromoteCanary(
        string workflowName, int version,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.SettingsManage, ct);
        if (error is not null) return error;
        return await RunAsync(() => depth.StopCanaryAsync(
            tenant!, workflowName, version, promote: true, actor, ct));
    }

    [HttpPost("rulesets/{workflowName}/versions/{version:int}/canary/rollback")]
    public async Task<IActionResult> RollbackCanary(
        string workflowName, int version,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.SettingsManage, ct);
        if (error is not null) return error;
        return await RunAsync(() => depth.StopCanaryAsync(
            tenant!, workflowName, version, promote: false, actor, ct));
    }

    [HttpPost("rulesets/{workflowName}/execute")]
    public async Task<IActionResult> Execute(
        string workflowName, [FromBody] ExecuteRequest request,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.WorkflowsManage, ct);
        if (error is not null) return error;
        return await RunAsync(() => depth.ExecuteAsync(
            tenant!, workflowName, NormalizeFacts(request.Facts), actor, ct));
    }

    [HttpPost("shadow-run")]
    public async Task<IActionResult> ShadowRun(
        [FromBody] ShadowRequest request,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.WorkflowsManage, ct);
        if (error is not null) return error;
        string name = request.WorkflowName ?? request.Graph.Workflow;
        return await RunAsync(() => depth.ShadowRunAsync(
            tenant!, name, request.Graph, NormalizeFacts(request.Facts), actor, ct));
    }

    [HttpPost("rulesets/{workflowName}/proliferate")]
    public async Task<IActionResult> Proliferate(
        string workflowName, [FromQuery] string tenantId = "default",
        CancellationToken ct = default)
    {
        var (tenant, actor, error) = await RequireMutationAsync(
            tenantId, Permissions.WorkflowsManage, ct);
        if (error is not null) return error;
        return await RunAsync(() => depth.ProliferateAsync(
            tenant!, workflowName, actor, ct));
    }

    // ── CEP ──────────────────────────────────────────────────────────────

    [HttpGet("cep/status")]
    public IActionResult CepStatus() => Ok(cep.Status());

    [HttpPost("cep/events")]
    public async Task<IActionResult> CepEvent(
        [FromBody] CepEventRequest request,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        var (tenant, _, error) = await RequireMutationAsync(
            tenantId, Permissions.WorkflowsManage, ct);
        if (error is not null) return error;
        try
        {
            CepAbuseService.Verdict verdict = cep.Record(
                tenant!, request.Kind, request.CustomerId,
                request.CouponCode, request.Amount, request.TimestampUtc);
            return Ok(new
            {
                verdict.Kind, verdict.CustomerId, verdict.CountInWindow,
                verdict.Threshold, verdict.WindowMinutes, verdict.Flagged,
                messageVi = verdict.MessageVi
            });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    // ── AuthZ shadow ─────────────────────────────────────────────────────

    [HttpPost("authz/evaluate")]
    public async Task<IActionResult> AuthzEvaluate(CancellationToken ct = default)
    {
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return StatusCode(fresh.Status, new
            {
                error = "Bạn cần đăng nhập để đối chiếu phân quyền AuthZ."
            });
        return Ok(await authz.EvaluateAllAsync(fresh.User!, ct));
    }

    // ── Capabilities summary ─────────────────────────────────────────────

    [HttpGet("capabilities")]
    public IActionResult Capabilities(
        [FromServices] Muonroi.Caching.Abstractions.Distributed.IMCacheService cache) =>
        Ok(new
        {
            runtime = "Muonroi.RuleEngine.Runtime 3.0.0 (signed file store, hot-reload)",
            adapters = new[] { "JavaScript (Jint)", "FEEL", "Liquid/Scriban",
                               "DecisionTable", "SubFlow", "Connector" },
            hitPolicies = Enum.GetNames<Muonroi.RuleEngine.DecisionTable.Models.HitPolicy>()
                .Select(p => new
                {
                    policy = p,
                    labelVi = HitPolicyExecutor.LabelVi(
                        Enum.Parse<Muonroi.RuleEngine.DecisionTable.Models.HitPolicy>(p))
                }).ToArray(),
            cep = cep.Status(),
            cache = cache.GetType().FullName,
            licensedWebEnabled = string.Equals(
                Environment.GetEnvironmentVariable("MUONROI_ENABLE_LICENSED_WEB"),
                "true", StringComparison.OrdinalIgnoreCase),
            docs = "docs/RULE-ENGINE-DEPTH-PLAN.md"
        });
}
