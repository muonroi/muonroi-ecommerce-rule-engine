using System.Text.Json;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.DecisionTable;
using Muonroi.RuleEngine.DecisionTable.Models;
using Muonroi.RuleEngine.DecisionTable.Validators;
using Muonroi.RuleEngine.Abstractions;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>Dynamic promotion rules, decision tables and execution history (admin/audit).</summary>
[ApiController]
[Route("api")]
public sealed class AdminController(AppDbContext db, TenantScope tenantScope) : ControllerBase
{

    /// <summary>Catalog of compiled + source-generated rules.</summary>
    [HttpGet("rules/catalog")]
    public ActionResult<IReadOnlyList<RuleCatalogEntry>> Catalog(
        [FromServices] IEnumerable<IRule<OrderContext>> rules) =>
        Ok(rules.OrderBy(r => r.Order).ThenBy(r => r.Code)
            .Select(r => new RuleCatalogEntry(r.Code, r.Name, r.Order, r.DependsOn, r.Type.ToString(), r.HookPoint.ToString()))
            .ToList());

    // ── Execution history ────────────────────────────────────────────────
    [HttpGet("executions")]
    public async Task<IActionResult> Executions(
        [FromQuery] string? tenantId, [FromQuery] string? customerId,
        [FromQuery][Range(1, 10000)] int page = 1, [FromQuery][Range(1, 100)] int pageSize = 20, CancellationToken ct = default)
    {
        page = Math.Clamp(page, 1, 10000);
        pageSize = Math.Clamp(pageSize, 1, 100);
        TenantScope.Result scope = await tenantScope.ResolveAsync(
            db, HttpContext, tenantId ?? "default", ct);
        if (!scope.Ok) return scope.Error!;
        var query = db.Executions.AsNoTracking().OrderByDescending(e => e.CreatedAt)
            .Where(e => e.TenantId == scope.TenantId).AsQueryable();
        if (!string.IsNullOrEmpty(customerId)) query = query.Where(e => e.CustomerId == customerId);
        int total = await query.CountAsync(ct);
        var rows = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var items = rows.Select(e => new
        {
            e.Id, e.Kind, e.TenantId, e.CustomerId, e.Decision,
            GrandTotal = VndMoney.Round(e.GrandTotal), e.DurationMs, e.CreatedAt
        }).ToList();
        return Ok(new { total, page, pageSize, items });
    }

    [HttpGet("executions/{id:guid}")]
    public async Task<IActionResult> Execution(Guid id, CancellationToken ct)
    {
        ExecutionRecord? e = await db.Executions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e is null) return NotFound(new { error = "Execution not found." });
        IActionResult? rowError = await tenantScope.CheckRowAsync(db, HttpContext, e.TenantId, ct);
        if (rowError is not null) return rowError;
        return Ok(new
            {
                e.Id, e.Kind, e.TenantId, e.CustomerId, e.Decision, GrandTotal = VndMoney.Round(e.GrandTotal), e.CreatedAt,
                Request = JsonDocument.Parse(e.RequestJson).RootElement,
                Response = JsonDocument.Parse(e.ResponseJson).RootElement
            });
    }

    // ── Dynamic promotion / coupon rules (versioned) ─────────────────────
    public sealed record PromotionInput(
        string TenantId, string Code, string Description, string DiscountType, decimal Value,
        decimal? MaxDiscountAmount, decimal MinSubtotal, string? RequiredTier, string? Category,
        DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, bool IsActive = true);

    [HttpGet("rule-definitions")]
    public async Task<IActionResult> Promotions([FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        // Latest version per code. Group in memory: the server-side
        // GroupBy+First projection throws EmptyProjectionMember on the
        // EF Core version the new Muonroi packages bring in, and a shop's
        // promotion list is small.
        var all = await db.Promotions.AsNoTracking()
            .Where(p => p.TenantId == scope.TenantId)
            .OrderByDescending(p => p.Version)
            .ToListAsync(ct);
        return Ok(all.GroupBy(p => p.Code)
            .Select(g => g.First())
            .OrderBy(p => p.Code).ToList());
    }

    [HttpGet("rule-definitions/{code}/versions")]
    public async Task<IActionResult> PromotionVersions(
        string code, [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        return Ok(await db.Promotions.AsNoTracking()
            .Where(p => p.TenantId == scope.TenantId && p.Code == code.ToUpperInvariant())
            .OrderByDescending(p => p.Version).ToListAsync(ct));
    }

    /// <summary>Create a promotion, or a new version of an existing code (hot-applied, no redeploy).</summary>
    [HttpPost("rule-definitions")]
    public async Task<IActionResult> UpsertPromotion([FromBody] PromotionInput input, CancellationToken ct)
    {
        if (input.DiscountType is not ("Percent" or "Fixed" or "FreeShipping"))
            return BadRequest(new { error = "DiscountType must be Percent | Fixed | FreeShipping." });
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, input.TenantId, ct);
        if (!scope.Ok) return scope.Error!;
        input = input with { TenantId = scope.TenantId! };
        string code = input.Code.Trim().ToUpperInvariant();
        // "@AUTO@…" codes are internal keys of no-code auto promotions
        // (P5-A), never a coupon a customer could enter.
        if (code.Contains('@'))
            return BadRequest(new { error = "Mã coupon không được chứa ký tự @." });
        int nextVersion = (await db.Promotions
            .Where(p => p.TenantId == input.TenantId && p.Code == code)
            .MaxAsync(p => (int?)p.Version, ct) ?? 0) + 1;
        var promo = new PromotionRule
        {
            TenantId = input.TenantId, Code = code, Description = input.Description,
            DiscountType = input.DiscountType, Value = input.Value,
            MaxDiscountAmount = input.MaxDiscountAmount, MinSubtotal = input.MinSubtotal,
            RequiredTier = input.RequiredTier, Category = input.Category,
            StartsAt = input.StartsAt, EndsAt = input.EndsAt, IsActive = input.IsActive,
            Version = nextVersion
        };
        db.Promotions.Add(promo);
        await db.SaveChangesAsync(ct);
        return Created($"/api/rule-definitions/{code}/versions", promo);
    }

    [HttpDelete("rule-definitions/{code}")]
    public async Task<IActionResult> DeactivatePromotion(
        string code, [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        PromotionRule? latest = await db.Promotions
            .Where(p => p.TenantId == tenantId && p.Code == code.ToUpperInvariant())
            .OrderByDescending(p => p.Version).FirstOrDefaultAsync(ct);
        if (latest is null) return NotFound(new { error = "Promotion not found." });
        // Deactivation is itself a new version (audit-friendly).
        db.Promotions.Add(new PromotionRule
        {
            TenantId = latest.TenantId, Code = latest.Code, Kind = latest.Kind,
            Name = latest.Name, Description = latest.Description,
            DiscountType = latest.DiscountType, Value = latest.Value,
            MaxDiscountAmount = latest.MaxDiscountAmount, MinSubtotal = latest.MinSubtotal,
            RequiredTier = latest.RequiredTier, Category = latest.Category,
            StartsAt = latest.StartsAt, EndsAt = latest.EndsAt,
            IsActive = false, Version = latest.Version + 1
        });
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    // ── Decision tables ──────────────────────────────────────────────────
    [HttpGet("decision-tables")]
    public async Task<IActionResult> DecisionTables([FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        var records = await db.DecisionTables.AsNoTracking()
            .Where(t => t.TenantId == tenantId).OrderBy(t => t.TableId).ToListAsync(ct);
        return Ok(records.Select(r => new
        {
            r.TableId, r.Name, r.TenantId, r.Version, r.UpdatedAt,
            Table = JsonDocument.Parse(r.TableJson).RootElement
        }));
    }

    /// <summary>Create/replace a decision table (version increments). Validated by DecisionTableValidator.</summary>
    [HttpPut("decision-tables/{tableId}")]
    public async Task<IActionResult> UpsertDecisionTable(
        string tableId, [FromBody] DecisionTable table,
        [FromServices] DecisionTableValidator validator,
        [FromServices] Muonroi.Caching.Abstractions.Distributed.IMCacheService cache,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        table.Id = tableId;
        table.TenantId = tenantId;
        var validation = validator.Validate(table);
        if (!validation.IsValid)
            return BadRequest(new { error = "Invalid decision table.", details = validation.Errors });

        DecisionTableRecord? existing = await db.DecisionTables
            .FirstOrDefaultAsync(t => t.TenantId == tenantId && t.TableId == tableId, ct);
        if (existing is null)
        {
            existing = new DecisionTableRecord { TenantId = tenantId, TableId = tableId, Version = 0 };
            db.DecisionTables.Add(existing);
        }
        existing.Name = table.Name;
        existing.Version += 1;
        table.Version = existing.Version;
        existing.TableJson = JsonSerializer.Serialize(table, SeedData.JsonOptions);
        existing.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await cache.RemoveAsync(DbDecisionTableStore.CacheKey(tenantId, tableId), ct);
        await cache.RemoveAsync(DbDecisionTableStore.CacheKey("default", tableId), ct);
        return Ok(new { existing.TableId, existing.TenantId, existing.Version });
    }

    public sealed record ExecuteTableInput(
        Dictionary<string, object?> Inputs, string? HitPolicy = null);

    [HttpPost("decision-tables/{tableId}/execute")]
    public async Task<IActionResult> ExecuteDecisionTable(
        string tableId, [FromBody] ExecuteTableInput input,
        [FromServices] IDecisionTableExecutor executor,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        DecisionTableRecord? record =
            await db.DecisionTables.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == tenantId && t.TableId == tableId, ct)
            ?? await db.DecisionTables.AsNoTracking().FirstOrDefaultAsync(t => t.TenantId == "default" && t.TableId == tableId, ct);
        if (record is null) return NotFound(new { error = $"Decision table '{tableId}' not found." });

        DecisionTable table = JsonSerializer.Deserialize<DecisionTable>(record.TableJson, SeedData.JsonOptions)!;
        // JSON numbers arrive as JsonElement: normalize to decimal/string/bool for FEEL.
        var facts = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, object? value) in input.Inputs)
        {
            facts[key] = value is JsonElement je
                ? je.ValueKind switch
                {
                    JsonValueKind.Number => je.GetDecimal(),
                    JsonValueKind.String => je.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                }
                : value;
        }
        // HitPolicyExecutor is a thin wrapper: Collect sum/min/max/count
        // aggregation is core engine code now; the wrapper only adds the
        // Vietnamese label + friendly Unique/Any violation message.
        HitPolicy? policyOverride = Enum.TryParse<HitPolicy>(
            input.HitPolicy, ignoreCase: true, out HitPolicy parsed) ? parsed : null;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            Services.HitPolicyExecutor.Result result =
                await new Services.HitPolicyExecutor(executor)
                    .ExecuteAsync(table, facts, policyOverride, ct);
            stopwatch.Stop();
            return Ok(new
            {
                tableId, record.Version, result.Matched, result.MatchedRowIds,
                HitPolicy = result.Policy.ToString(),
                HitPolicyLabelVi = Services.HitPolicyExecutor.LabelVi(result.Policy),
                result.AggregatedByDemo,
                result.AggregatedByCore,
                Outputs = result.Rows,
                AggregatedOutputs = result.Outputs,
                EvaluationMs = stopwatch.Elapsed.TotalMilliseconds
            });
        }
        catch (Services.HitPolicyExecutor.HitPolicyViolationException ex)
        {
            return UnprocessableEntity(new { error = ex.Message });
        }
    }
}
