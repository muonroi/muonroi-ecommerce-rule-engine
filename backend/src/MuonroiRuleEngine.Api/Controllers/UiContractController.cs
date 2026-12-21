using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// UI contract + activation surface (Phase 0/3 of
/// docs/UI-ENGINE-UPGRADE-PLAN.md). The contract + activation status are
/// public node/license metadata; minting an activation token requires a
/// signed-in user (401 when anonymous) and embeds that user's tenant plus
/// the server-verified license tier — see UiActivationTokenService for the
/// soft-downgrade rule.
/// </summary>
[ApiController]
[Route("api/ui")]
public sealed class UiContractController(
    UiContractService contract,
    UiActivationTokenService activation,
    UserAuthService auth,
    AppDbContext db) : ControllerBase
{
    /// <summary>Shared node/graph/error contract, generated from NodeCatalog.
    /// ETag + Cache-Control: private, max-age=60; If-None-Match -> 304.</summary>
    [HttpGet("contract")]
    public IActionResult Contract()
    {
        (byte[] payload, string etag) = contract.GetContract();
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "private, max-age=60";

        string ifNoneMatch = Request.Headers.IfNoneMatch.ToString();
        bool matches = ifNoneMatch.Split(',')
            .Select(v => v.Trim().TrimStart('W', '/').Trim())
            .Any(v => v == "*" || string.Equals(v, etag, StringComparison.Ordinal));
        if (matches)
            return StatusCode(StatusCodes.Status304NotModified);

        return Content(Encoding.UTF8.GetString(payload), "application/json; charset=utf-8");
    }

    /// <summary>Mint a 30-minute HS256 activation JWT for UI components.
    /// Requires login (Bearer session token or session cookie); anonymous
    /// callers get 401. Free/invalid license still gets a limited ui-oss
    /// token (soft downgrade) once signed in.</summary>
    [HttpPost("activation-token")]
    public async Task<IActionResult> ActivationToken(CancellationToken ct)
    {
        UserAuthService.SessionUser? user = auth.Resolve(HttpContext);
        if (user is null)
            return Unauthorized(new
            {
                error = "Bạn cần đăng nhập trước khi kích hoạt giao diện. " +
                        "Hãy đăng nhập ở Muonroi Studio (có sẵn tài khoản demo để thử ngay)."
            });
        string? edition = await db.Shops
            .Where(s => s.TenantId == user.TenantId)
            .Select(s => s.Edition).FirstOrDefaultAsync(ct);
        UiActivationTokenService.ActivationResult result = activation.Issue(
            user.TenantId, user.Email, user.Role, user.PermissionsList, edition);
        return Ok(new
        {
            tenant = user.TenantId,
            role = user.Role,
            permissions = user.PermissionsList,
            token = result.Token,
            tokenType = "Bearer",
            expiresAt = result.ExpiresAt,
            tier = result.Tier,
            features = result.Features,
            scope = result.Scope,
            limited = result.Limited
        });
    }

    /// <summary>Activation posture without minting a token (badge/status UI).</summary>
    [HttpGet("activation-status")]
    public IActionResult ActivationStatus()
    {
        UiActivationTokenService.ActivationStatus status = activation.Status();
        return Ok(new
        {
            tier = status.Tier,
            valid = status.Valid,
            scope = status.Scope,
            expiresInMinutes = UiActivationTokenService.LifetimeMinutes,
            signingKeyConfigured = status.SigningKeyConfigured
        });
    }
}
