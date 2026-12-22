using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.DecisionTable.Analysis;
using Muonroi.RuleEngine.DecisionTable.Models;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Pre-publish static rule analysis (branch A): overlapping/conflicting
/// rules, rules that can never run, numeric threshold gaps and duplicate
/// rows, explained in plain Vietnamese. Read-only and tenant-scoped like
/// the simulate/preview endpoints; the Studio and the promotion wizard
/// call it before publishing. Only severe conflicts block publishing
/// (enforced again server-side on the save paths); warnings never do.
/// </summary>
[ApiController]
[Route("api/studio/rule-analysis")]
public sealed class RuleAnalysisController(
    AppDbContext db,
    RuleStaticAnalysisService analysis,
    TenantScope tenantScope) : ControllerBase
{
    public sealed class WorkflowInput
    {
        public string TenantId { get; set; } = "default";
        public WorkflowGraph Graph { get; set; } = new();
    }

    public sealed class DecisionTableInput
    {
        public string TenantId { get; set; } = "default";
        /// <summary>Saved table to analyze (tenant's own, else the shared default).</summary>
        public string? TableId { get; set; }
        /// <summary>Inline table; wins over TableId when both are sent.
        /// Raw JSON so hitPolicy may be a name ("First") or its number.</summary>
        public JsonElement? Table { get; set; }
        /// <summary>Expected numeric domain per input column, for gap checks
        /// below/above the covered range: { "subtotal": { "min": 0, "max": 10000000 } }.</summary>
        public Dictionary<string, NumericDomain>? NumericDomains { get; set; }
    }

    private static readonly JsonSerializerOptions InlineTableJson =
        new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };

    [HttpPost("workflow")]
    public async Task<IActionResult> Workflow(
        [FromBody] WorkflowInput input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        return Ok(await analysis.AnalyzeGraphAsync(scope.TenantId!, input.Graph, ct));
    }

    [HttpPost("decision-table")]
    public async Task<IActionResult> DecisionTable(
        [FromBody] DecisionTableInput input, CancellationToken ct)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;

        DecisionTable? table = input.Table is { } inline
            ? inline.Deserialize<DecisionTable>(InlineTableJson)
            : null;
        if (table is null)
        {
            if (string.IsNullOrWhiteSpace(input.TableId))
                return BadRequest(new
                {
                    error = "Hãy gửi bảng quyết định cần kiểm tra, hoặc mã bảng (tableId) đã lưu."
                });
            DecisionTableRecord? record =
                await db.DecisionTables.AsNoTracking()
                    .FirstOrDefaultAsync(
                        t => t.TenantId == scope.TenantId && t.TableId == input.TableId, ct)
                ?? await db.DecisionTables.AsNoTracking()
                    .FirstOrDefaultAsync(
                        t => t.TenantId == "default" && t.TableId == input.TableId, ct);
            if (record is null)
                return NotFound(new
                {
                    error = $"Không tìm thấy bảng quyết định “{input.TableId}” trong shop của bạn."
                });
            table = JsonSerializer.Deserialize<DecisionTable>(
                record.TableJson, SeedData.JsonOptions);
        }

        return Ok(analysis.AnalyzeDecisionTable(table!, input.NumericDomains));
    }

    [HttpPost("promotion-wizard")]
    public async Task<IActionResult> PromotionWizard(
        [FromBody] PromotionWizardService.Input input, CancellationToken ct)
    {
        (PromotionWizardService.Normalized? promo, IReadOnlyList<string> errors) =
            PromotionWizardService.Normalize(input);
        if (promo is null)
            return BadRequest(new { error = errors[0], errors });
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        return Ok(await analysis.AnalyzePromotionAsync(scope.TenantId!, promo, ct));
    }
}
