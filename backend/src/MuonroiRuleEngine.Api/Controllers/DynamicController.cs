using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.DecisionTable;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Dynamic CRUD sandbox API. Records are generic JSON per entity; published
/// CRUD workflows (templateType=crud) actually run on every mutation:
/// Before rules can reject (400 + message) or transform fields, After rules
/// log approvals/notifications to the outbox. Every response carries the
/// step-by-step trace so end users see exactly what the rules did.
///
/// P5: creating a record also fires published automation workflows whose
/// trigger source includes new data ("Khi có đơn mới trong Dữ liệu" /
/// "Cả hai") via DataTriggerService. Update/delete never fire them, so
/// editing an old order cannot re-notify the ops team.
/// </summary>
[ApiController]
[Route("api/dynamic")]
public sealed class DynamicController(AppDbContext db, DynamicWorkflowEngine engine,
    WorkflowRunService runService, TenantScope tenantScope,
    Muonroi.Logging.Abstractions.IMLog<DynamicController> log,
    AuditService? audit = null, UserAuthService? userAuth = null,
    DataTriggerService? dataTrigger = null,
    IRuleIdempotencyStore? idempotency = null,
    IDecisionTableExecutor? tableExecutor = null) : ControllerBase
{
    [HttpGet("schemas")]
    public IActionResult Schemas() => Ok(DynamicSchemas.All.Select(e => new
    {
        entity = e.Entity,
        label = e.Label,
        fields = e.Fields.Select(f => new { name = f.Name, label = f.Label, type = f.Type, options = f.Options })
    }));

    [HttpGet("{entity}")]
    public async Task<IActionResult> List(
        string entity, [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        if (DynamicSchemas.Find(entity) is null) return UnknownEntity(entity);
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        var records = await db.DynamicRecords.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.Entity == entity.ToLowerInvariant())
            .OrderBy(r => r.Id).ToListAsync(ct);
        return Ok(records.Select(RecordDto));
    }

    [HttpPost("{entity}")]
    public async Task<IActionResult> Create(
        string entity, [FromBody] Dictionary<string, JsonElement> input,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        if (DynamicSchemas.Find(entity) is null) return UnknownEntity(entity);
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;

        // Chống chạy trùng khi áp đơn: a retried create (double-click,
        // network retry) with the same Idempotency-Key replays the first
        // result — no second order, no second promotion application, no
        // second data-trigger run (core IRuleIdempotencyStore).
        string? idempotencyKey;
        try { idempotencyKey = IdempotentResponses.KeyFrom(HttpContext); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        if (idempotencyKey is null || idempotency is null)
        {
            (int status, object payload, string? location) =
                await CreateCoreAsync(entity, input, tenantId, ct);
            return IdempotentResponses.ToResult(this,
                IdempotentResponses.From(status, payload, location),
                replayed: false);
        }
        (IdempotentResponses.Stored stored, bool replayed) =
            await IdempotentResponses.ExecuteOnceAsync(
                idempotency,
                $"dynamic-create:{tenantId}:{entity.ToLowerInvariant()}:{idempotencyKey}",
                token => CreateCoreAsync(entity, input, tenantId, token), ct);
        return IdempotentResponses.ToResult(this, stored, replayed);
    }

    private async Task<(int Status, object Payload, string? Location)> CreateCoreAsync(
        string entity, Dictionary<string, JsonElement> input,
        string tenantId, CancellationToken ct)
    {
        // Demo-session storage cap (plan quota covers workflows/users/runs).
        Shop? shop = await db.Shops.AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (shop is { IsDemoSession: true } &&
            await db.DynamicRecords.CountAsync(r => r.TenantId == tenantId, ct)
                >= DemoSessionService.MaxDynamicRecords)
            return (StatusCodes.Status403Forbidden, new
            {
                error = $"Phiên dùng thử đã đạt giới hạn {DemoSessionService.MaxDynamicRecords} " +
                        "bản ghi dữ liệu. Hãy xoá bớt bản ghi cũ, hoặc đăng ký tài khoản thật để lưu lâu dài."
            }, null);
        var record = DynamicWorkflowEngine.NormalizeRecord(input);
        var (rejected, trace, actions, finalRecord) =
            await RunBeforeAsync(tenantId, entity, "Create", record, ct);
        if (rejected is not null)
            return (StatusCodes.Status400BadRequest, rejected, null);

        var entityRecord = new DynamicRecord
        {
            TenantId = tenantId, Entity = entity.ToLowerInvariant(),
            DataJson = JsonSerializer.Serialize(finalRecord, SeedData.JsonOptions)
        };
        db.DynamicRecords.Add(entityRecord);
        await db.SaveChangesAsync(ct);

        (trace, actions, finalRecord) = await RunAfterAsync(
            tenantId, entity, "Create", finalRecord, trace, actions, ct);
        await ApplyAutoPromotionAsync(tenantId, entity, finalRecord, previous: null, ct);
        entityRecord.DataJson = JsonSerializer.Serialize(finalRecord, SeedData.JsonOptions);
        entityRecord.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        // P5 data trigger: published automation workflows listening for
        // new data run once for this record (quota-checked, history
        // source "data-create"). CRUD After rules already ran above.
        DataTriggerService.Outcome outcome = DataTriggerService.Outcome.Empty;
        if (dataTrigger is not null)
        {
            outcome = await dataTrigger.RunForCreatedRecordsAsync(
                tenantId, entity.ToLowerInvariant(),
                [new DataTriggerService.CreatedRecord(entityRecord.Id,
                    new Dictionary<string, object?>(finalRecord, StringComparer.OrdinalIgnoreCase))],
                DataTriggerService.SourceCreate, includeCrudAfter: false, ct);
            trace.AddRange(outcome.Trace);
            actions.AddRange(outcome.Actions);
        }
        return (StatusCodes.Status201Created, new
        {
            record = RecordDto(entityRecord), trace, actions,
            workflowsTriggered = outcome.Ran,
            workflowsBlockedByQuota = outcome.BlockedByQuota
        }, $"/api/dynamic/{entity}/{entityRecord.Id}");
    }

    [HttpPut("{entity}/{id:int}")]
    public async Task<IActionResult> Update(
        string entity, int id, [FromBody] Dictionary<string, JsonElement> input,
        [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        if (DynamicSchemas.Find(entity) is null) return UnknownEntity(entity);
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        DynamicRecord? existing = await db.DynamicRecords
            .FirstOrDefaultAsync(r => r.Id == id && r.TenantId == tenantId &&
                                      r.Entity == entity.ToLowerInvariant(), ct);
        if (existing is null) return NotFound(new { error = "Không tìm thấy bản ghi." });
        var previous = DynamicWorkflowEngine.ParseRecordJson(existing.DataJson);
        var record = DynamicWorkflowEngine.NormalizeRecord(input);
        var (rejected, trace, actions, finalRecord) =
            await RunBeforeAsync(tenantId, entity, "Update", record, ct);
        if (rejected is not null) return BadRequest(rejected);

        existing.DataJson = JsonSerializer.Serialize(finalRecord, SeedData.JsonOptions);
        existing.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        (trace, actions, finalRecord) = await RunAfterAsync(
            tenantId, entity, "Update", finalRecord, trace, actions, ct);
        await ApplyAutoPromotionAsync(tenantId, entity, finalRecord, previous, ct);
        existing.DataJson = JsonSerializer.Serialize(finalRecord, SeedData.JsonOptions);
        existing.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(new { record = RecordDto(existing), trace, actions });
    }

    [HttpDelete("{entity}/{id:int}")]
    public async Task<IActionResult> Delete(
        string entity, int id, [FromQuery] string tenantId = "default", CancellationToken ct = default)
    {
        if (DynamicSchemas.Find(entity) is null) return UnknownEntity(entity);
        TenantScope.Result scope = await tenantScope.ResolveAsync(db, HttpContext, tenantId, ct);
        if (!scope.Ok) return scope.Error!;
        tenantId = scope.TenantId!;
        DynamicRecord? existing = await db.DynamicRecords
            .FirstOrDefaultAsync(r => r.Id == id && r.TenantId == tenantId &&
                                      r.Entity == entity.ToLowerInvariant(), ct);
        if (existing is null) return NotFound(new { error = "Không tìm thấy bản ghi." });
        var record = DynamicWorkflowEngine.ParseRecordJson(existing.DataJson);
        var (rejected, trace, actions, _) =
            await RunBeforeAsync(tenantId, entity, "Delete", record, ct);
        if (rejected is not null) return BadRequest(rejected);

        db.DynamicRecords.Remove(existing);
        await db.SaveChangesAsync(ct);
        (trace, actions, _) = await RunAfterAsync(
            tenantId, entity, "Delete", record, trace, actions, ct);
        return Ok(new { deleted = true, id, trace, actions });
    }

    private async Task<(object? Rejected, List<WorkflowStepTrace> Trace,
        List<string> Actions, Dictionary<string, object?> Record)> RunBeforeAsync(
        string tenantId, string entity, string operation,
        Dictionary<string, object?> record, CancellationToken ct)
    {
        var trace = new List<WorkflowStepTrace>();
        var actions = new List<string>();
        foreach ((WorkflowDefinition def, WorkflowGraph graph) in
                 await engine.PublishedCrudWorkflowsAsync(tenantId, entity, operation, "Before", ct))
        {
            GenericRunResult run = await engine.RunGraphAsync(graph, record,
                new DynamicWorkflowEngine.Context
                {
                    TenantId = tenantId, Entity = entity.ToLowerInvariant(),
                    Operation = operation, DryRun = false
                }, ct);
            trace.AddRange(run.Trace);
            actions.AddRange(run.Actions);
            record = run.Record;
            await runService.RecordCompletedAsync(def, tenantId, def.Name, "crud", run,
                run.Record, ct);
            if (run.Rejected)
            {
                log.Warn("CRUD rule rejected {Operation} on {Entity} by workflow {WorkflowName}: {RejectMessage}",
                    operation, entity, def.Name, run.RejectMessage);
                return (new
                {
                    error = run.RejectMessage,
                    workflow = def.Name,
                    trace,
                    actions
                }, trace, actions, record);
            }
        }
        return (null, trace, actions, record);
    }

    private async Task<(List<WorkflowStepTrace> Trace, List<string> Actions,
        Dictionary<string, object?> Record)> RunAfterAsync(
        string tenantId, string entity, string operation, Dictionary<string, object?> record,
        List<WorkflowStepTrace> trace, List<string> actions, CancellationToken ct)
    {
        foreach ((WorkflowDefinition def, WorkflowGraph graph) in
                 await engine.PublishedCrudWorkflowsAsync(tenantId, entity, operation, "After", ct))
        {
            GenericRunResult run = await engine.RunGraphAsync(graph, record,
                new DynamicWorkflowEngine.Context
                {
                    TenantId = tenantId, Entity = entity.ToLowerInvariant(),
                    Operation = operation, DryRun = false
                }, ct);
            trace.AddRange(run.Trace);
            actions.AddRange(run.Actions);
            record = run.Record;
            await runService.RecordCompletedAsync(def, tenantId, def.Name, "crud", run,
                run.Record, ct);
        }
        return (trace, actions, record);
    }

    /// <summary>P5-A: a real order created/edited in Dữ liệu gets every
    /// enabled no-code promotion by itself (total becomes the payable
    /// amount, originalTotal/promotionDiscount/promotionNote explain
    /// it). Applying leaves a Nhật ký entry.</summary>
    private async Task ApplyAutoPromotionAsync(
        string tenantId, string entity, Dictionary<string, object?> record,
        IReadOnlyDictionary<string, object?>? previous, CancellationToken ct)
    {
        if (!string.Equals(entity, "orders", StringComparison.OrdinalIgnoreCase))
            return;
        decimal discount = await AutoPromotionService.ApplyToOrderRecordAsync(
            db, tenantId, record, previous, ct, executor: tableExecutor);
        if (audit is null || discount <= 0) return;
        UserAuthService.SessionUser? actor = userAuth?.Resolve(HttpContext);
        string code = record.TryGetValue("code", out object? c) &&
                      !string.IsNullOrWhiteSpace(c?.ToString())
            ? $"đơn {c}" : "đơn hàng mới";
        await audit.RecordAsync(tenantId, actor?.Email ?? "",
            "promotion.auto.applied",
            $"Khuyến mãi tự động (không mã) đã giảm {VndMoney.Format(discount)} cho {code} " +
            $"của khách {record.GetValueOrDefault("customerName")}: " +
            $"{record.GetValueOrDefault("promotionNote")}",
            actorUserId: actor?.Id ?? 0, targetType: "Promotion", ct: ct);
    }

    private IActionResult UnknownEntity(string entity) =>
        BadRequest(new { error = $"Loại dữ liệu '{entity}' không tồn tại. Chọn: products, customers, orders, promotions." });

    private static object RecordDto(DynamicRecord r) => new
    {
        r.Id, r.TenantId, r.Entity, r.CreatedAt, r.UpdatedAt,
        Data = JsonDocument.Parse(r.DataJson).RootElement
    };
}
