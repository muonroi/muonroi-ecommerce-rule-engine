using System.Text;
using Microsoft.AspNetCore.Mvc;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// UI contract + activation surface (Phase 0/3 of
/// docs/UI-ENGINE-UPGRADE-PLAN.md). No API key required: the contract is
/// public node metadata (same data the Agent manifest publishes behind its
/// key), and the activation token only asserts the server-verified license
/// tier/scope for frontend components — see UiActivationTokenService for
/// the soft-downgrade rule and the production auth caveat.
/// </summary>
[ApiController]
[Route("api/ui")]
public sealed class UiContractController(
    UiContractService contract,
    UiActivationTokenService activation) : ControllerBase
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
    /// Free/invalid license still gets a limited ui-oss token (soft downgrade).</summary>
    [HttpPost("activation-token")]
    public IActionResult ActivationToken()
    {
        UiActivationTokenService.ActivationResult result = activation.Issue();
        return Ok(new
        {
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
