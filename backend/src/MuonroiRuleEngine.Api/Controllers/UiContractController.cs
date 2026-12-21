using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.DecisionTable.Models;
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
    AppDbContext db, TenantScope tenantScope) : ControllerBase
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
        // Fresh DB check so role/permission changes and suspensions apply
        // immediately; the token embeds current permissions, not stale claims.
        UserAuthService.FreshSession fresh = await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return StatusCode(fresh.Status, new
            {
                error = fresh.Status == StatusCodes.Status401Unauthorized
                    ? "Bạn cần đăng nhập trước khi kích hoạt giao diện. " +
                      "Hãy đăng nhập ở Muonroi Studio (có sẵn tài khoản demo để thử ngay)."
                    : fresh.Error
            });
        UserAuthService.SessionUser user = fresh.User!;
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
            plan = Permissions.NormalizeEdition(edition) ?? "Free",
            tier = result.Tier,
            licenseTier = result.Tier,
            licenseTierLabelVi = $"Giấy phép máy chủ: {result.Tier}",
            features = result.Features,
            scope = result.Scope,
            limited = result.Limited
        });
    }

    /// <summary>Dynamic dropdown options for config fields with an
    /// optionsSource in the contract (decisionTables / pdfTemplates /
    /// httpCredentials / smtpCredentials / slackCredentials /
    /// telegramCredentials / zaloCredentials), plus editions
    /// and the permission catalog. Tables/templates are public read, names
    /// only; credential options (name + last4) are included only for a
    /// signed-in user and scoped to that user's tenant (host admin: the
    /// requested tenant), never for anonymous callers.</summary>
    [HttpGet("options")]
    public async Task<IActionResult> Options(
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        var tableRecords = await db.DecisionTables.AsNoTracking()
            .Where(t => t.TenantId == tenantId || t.TenantId == "default")
            .OrderBy(t => t.TableId).ToListAsync(ct);
        var decisionTables = tableRecords
            .GroupBy(t => t.TableId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(t => t.TenantId == tenantId) ?? g.First())
            .Select(r =>
            {
                DecisionTable? table = null;
                try
                {
                    table = JsonSerializer.Deserialize<DecisionTable>(
                        r.TableJson, SeedData.JsonOptions);
                }
                catch (JsonException) { /* name-only fallback below */ }
                return new
                {
                    value = r.TableId,
                    label = r.Name,
                    inputs = (table?.InputColumns ?? []).Select(c => new
                    {
                        name = c.Name,
                        label = string.IsNullOrWhiteSpace(c.Label) ? c.Name : c.Label
                    }),
                    outputs = (table?.OutputColumns ?? []).Select(c => new
                    {
                        name = c.Name,
                        label = string.IsNullOrWhiteSpace(c.Label) ? c.Name : c.Label
                    })
                };
            }).ToList();

        var templateRecords = await db.PdfTemplates.AsNoTracking()
            .Where(t => t.TenantId == tenantId || t.TenantId == "default")
            .OrderByDescending(t => t.Version).ToListAsync(ct);
        var pdfTemplates = templateRecords
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(t => t.TenantId == tenantId) ?? g.First())
            .OrderBy(t => t.Name)
            .Select(t => new
            {
                value = t.Id.ToString(),
                label = $"{t.Name} (v{t.Version})",
                documentType = t.DocumentType
            }).ToList();

        // Vault credential dropdowns: signed-in users only, own tenant
        // (host admin may target the requested tenant). Anonymous = empty.
        var credentialOptions = new List<(string Value, string Label, string Type)>();
        UserAuthService.SessionUser? session = auth.Resolve(HttpContext);
        if (session is not null)
        {
            string credentialTenant = session.IsHostAdmin ? tenantId : session.TenantId;
            var credentials = await db.TenantCredentials.AsNoTracking()
                .Where(c => c.TenantId == credentialTenant)
                .OrderBy(c => c.Name).ToListAsync(ct);
            string? edition = await db.Shops.AsNoTracking()
                .Where(s => s.TenantId == credentialTenant)
                .Select(s => s.Edition).FirstOrDefaultAsync(ct);
            bool suspended = edition is not null && !BillingService.IsProOrAbove(edition);
            credentialOptions = credentials
                .Select(c => (c.Id.ToString(),
                    $"{c.Name} (••••{c.Last4})" +
                    (suspended ? " — tạm ngưng (gói Miễn phí)" : ""), c.Type))
                .ToList();
        }
        // Published sub-workflow choices: signed-in users only, own tenant
        // (host admin may target the requested tenant), latest version per name.
        var publishedWorkflows = new List<object>();
        if (session is not null)
        {
            string workflowTenant = session.IsHostAdmin ? tenantId : session.TenantId;
            var workflowRecords = await db.Workflows.AsNoTracking()
                .Where(w => w.TenantId == workflowTenant && w.Status == "published")
                .OrderByDescending(w => w.Version).ToListAsync(ct);
            publishedWorkflows = workflowRecords
                .GroupBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(w => w.Name)
                .Select(w => (object)new
                {
                    value = w.Id.ToString(),
                    label = $"{w.Name} (bản {w.Version})",
                    name = w.Name,
                    version = w.Version
                }).ToList();
        }

        object[] OfType(string type) => credentialOptions
            .Where(o => o.Type == type)
            .Select(o => (object)new { value = o.Value, label = o.Label, type = o.Type })
            .ToArray();

        return Ok(new
        {
            decisionTables,
            pdfTemplates,
            httpCredentials = OfType(CredentialVaultService.TypeHttpHeader),
            smtpCredentials = OfType(CredentialVaultService.TypeSmtp),
            slackCredentials = OfType(CredentialVaultService.TypeSlackWebhook),
            telegramCredentials = OfType(CredentialVaultService.TypeTelegramBot),
            zaloCredentials = OfType(CredentialVaultService.TypeZaloOa),
            publishedWorkflows,
            editions = Permissions.Editions,
            permissions = Permissions.Catalog.Select(c => new
            {
                key = c.Key, labelVi = c.LabelVi
            })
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
