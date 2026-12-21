using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.Caching.Abstractions.Distributed;
using Muonroi.RuleEngine.DecisionTable.Models;
using Muonroi.RuleEngine.DecisionTable.Stores;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// <see cref="IDecisionTableStore"/> over the demo DB, replacing the package's
/// in-memory store. This is the seam that unifies three surfaces on one set of
/// tables (docs/RULE-ENGINE-DEPTH-PLAN.md §4):
///  - Studio decisionTable nodes (demo engine),
///  - Runtime DecisionTableRuleAdapter (flow-graph dispatch),
///  - licensed DecisionTable.Web controllers (api/v1/decision-tables).
/// Tenant resolution: ambient TenantContext first, then "default" fallback —
/// same rule the Studio engine uses. Reads are cached through IMCacheService
/// (Redis when enabled, in-memory otherwise) and invalidated on writes.
/// Version history/audit are single-version (the demo table keeps only the
/// current JSON); the snapshot returned is the current version.
/// </summary>
public sealed class DbDecisionTableStore(AppDbContext db, IMCacheService? cache = null)
    : IDecisionTableStore
{
    public static string CacheKey(string tenantId, string tableId) =>
        $"decision-table:{tenantId}:{tableId}";

    private static string AmbientTenant() =>
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId ?? "default";

    private static DecisionTable? Deserialize(DecisionTableRecord? record) =>
        record is null
            ? null
            : JsonSerializer.Deserialize<DecisionTable>(record.TableJson, SeedData.JsonOptions);

    public async Task<DecisionTable?> GetByIdAsync(
        string id, CancellationToken cancellationToken = default)
    {
        string tenantId = AmbientTenant();
        if (cache is not null)
        {
            string? cachedJson = await cache.GetAsync<string>(
                CacheKey(tenantId, id), cancellationToken);
            if (!string.IsNullOrWhiteSpace(cachedJson))
                return JsonSerializer.Deserialize<DecisionTable>(
                    cachedJson, SeedData.JsonOptions);
        }
        DecisionTableRecord? record =
            await db.DecisionTables.AsNoTracking().FirstOrDefaultAsync(
                t => t.TenantId == tenantId && t.TableId == id, cancellationToken)
            ?? await db.DecisionTables.AsNoTracking().FirstOrDefaultAsync(
                t => t.TenantId == "default" && t.TableId == id, cancellationToken);
        if (record is not null && cache is not null)
        {
            await cache.SetAsync(CacheKey(tenantId, id), record.TableJson,
                new CacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
                    TenantScoped = false
                }, cancellationToken);
        }
        return Deserialize(record);
    }

    public async Task<IReadOnlyList<DecisionTable>> GetAllAsync(
        int page = 1, int pageSize = 20, CancellationToken cancellationToken = default)
    {
        string tenantId = AmbientTenant();
        var records = await db.DecisionTables.AsNoTracking()
            .Where(t => t.TenantId == tenantId || t.TenantId == "default")
            .OrderBy(t => t.TableId)
            .ToListAsync(cancellationToken);
        // Tenant table wins over the default-tenant table with the same id.
        var tables = records
            .GroupBy(t => t.TableId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(t => t.TenantId == tenantId) ?? g.First())
            .Select(Deserialize)
            .Where(t => t is not null)
            .Cast<DecisionTable>()
            .OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Skip(Math.Max(0, page - 1) * pageSize)
            .Take(pageSize)
            .ToList();
        return tables;
    }

    public async Task<DecisionTablePageResult> QueryAsync(
        DecisionTableQuery query, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DecisionTable> all = await GetAllAsync(1, int.MaxValue, cancellationToken);
        IEnumerable<DecisionTable> filtered = all;
        if (!string.IsNullOrWhiteSpace(query.Search))
            filtered = filtered.Where(t =>
                t.Id.Contains(query.Search, StringComparison.OrdinalIgnoreCase) ||
                t.Name.Contains(query.Search, StringComparison.OrdinalIgnoreCase));
        if (query.HitPolicy is { } policy)
            filtered = filtered.Where(t => t.HitPolicy == policy);
        var list = filtered.ToList();
        return new DecisionTablePageResult
        {
            Items = list.Skip(Math.Max(0, query.Page - 1) * query.PageSize)
                .Take(query.PageSize).ToList(),
            Page = query.Page,
            PageSize = query.PageSize,
            Total = list.Count
        };
    }

    public async Task SaveAsync(DecisionTable table, string? actor = null,
        string? reason = null, CancellationToken cancellationToken = default)
    {
        string tenantId = string.IsNullOrWhiteSpace(table.TenantId)
            ? AmbientTenant() : table.TenantId!;
        DecisionTableRecord? existing = await db.DecisionTables.FirstOrDefaultAsync(
            t => t.TenantId == tenantId && t.TableId == table.Id, cancellationToken);
        table.Version = (existing?.Version ?? 0) + 1;
        table.ModifiedAt = DateTimeOffset.UtcNow;
        string json = JsonSerializer.Serialize(table, SeedData.JsonOptions);
        if (existing is null)
        {
            db.DecisionTables.Add(new DecisionTableRecord
            {
                TenantId = tenantId,
                TableId = table.Id,
                Name = table.Name,
                TableJson = json,
                Version = table.Version,
                UpdatedAt = DateTime.UtcNow
            });
        }
        else
        {
            existing.Name = table.Name;
            existing.TableJson = json;
            existing.Version = table.Version;
            existing.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(cancellationToken);
        if (cache is not null)
        {
            await cache.RemoveAsync(CacheKey(tenantId, table.Id), cancellationToken);
            await cache.RemoveAsync(CacheKey("default", table.Id), cancellationToken);
        }
    }

    public async Task<DecisionTableBulkResult> BulkUpsertAsync(
        IReadOnlyList<DecisionTable> tables, string? actor = null,
        string? reason = null, CancellationToken cancellationToken = default)
    {
        foreach (DecisionTable table in tables)
            await SaveAsync(table, actor, reason, cancellationToken);
        return new DecisionTableBulkResult
        {
            ProcessedCount = tables.Count,
            Ids = tables.Select(t => t.Id).ToList()
        };
    }

    public async Task<DecisionTableBulkResult> BulkDeleteAsync(
        IReadOnlyList<string> ids, string? actor = null, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        foreach (string id in ids) await DeleteAsync(id, cancellationToken);
        return new DecisionTableBulkResult { ProcessedCount = ids.Count, Ids = ids };
    }

    public async Task<bool> ReorderRowsAsync(string id,
        IReadOnlyList<string> orderedRowIds, string? actor = null,
        string? reason = null, CancellationToken cancellationToken = default)
    {
        DecisionTable? table = await GetByIdAsync(id, cancellationToken);
        if (table is null) return false;
        for (int i = 0; i < orderedRowIds.Count; i++)
        {
            DecisionTableRow? row = table.Rows.FirstOrDefault(r => r.Id == orderedRowIds[i]);
            if (row is not null) row.Order = i + 1;
        }
        await SaveAsync(table, actor, reason, cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<DecisionTableVersionSnapshot>> GetVersionHistoryAsync(
        string id, int page = 1, int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        DecisionTableVersionSnapshot? current = await GetVersionAsync(id, 0, cancellationToken);
        return current is null ? [] : [current];
    }

    public async Task<DecisionTableVersionSnapshot?> GetVersionAsync(
        string id, int version, CancellationToken cancellationToken = default)
    {
        DecisionTable? table = await GetByIdAsync(id, cancellationToken);
        if (table is null) return null;
        if (version > 0 && version != table.Version) return null;
        return new DecisionTableVersionSnapshot
        {
            TableId = table.Id,
            Version = table.Version,
            ChangeType = "current",
            Timestamp = table.ModifiedAt,
            Table = table
        };
    }

    public Task<IReadOnlyList<DecisionTableAuditEntry>> GetAuditTrailAsync(
        string? id = null, int page = 1, int pageSize = 50,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DecisionTableAuditEntry>>([]);

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        string tenantId = AmbientTenant();
        DecisionTableRecord? existing = await db.DecisionTables.FirstOrDefaultAsync(
            t => t.TenantId == tenantId && t.TableId == id, cancellationToken);
        if (existing is null) return;
        db.DecisionTables.Remove(existing);
        await db.SaveChangesAsync(cancellationToken);
        if (cache is not null)
            await cache.RemoveAsync(CacheKey(tenantId, id), cancellationToken);
    }
}
