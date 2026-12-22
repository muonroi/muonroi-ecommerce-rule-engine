using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Logging;

/// <summary>
/// P7-B durable audit/log persistence. The Nhật ký page used to merge the
/// durable AuditLogs trail with a 500-entry in-memory ring buffer, so a
/// container restart wiped the system-log half (blind round 9). Now every
/// important log entry is queued here by <see cref="RingBufferLogProvider"/>
/// and batch-written to the SystemLogs table, tenant-tagged and
/// secret-scrubbed, so the page reads only the database and survives
/// restarts.
///
/// What is persisted: Information and above from app categories
/// (Muonroi* / Program) plus Warning and above from any other category
/// except EF Core (its SQL chatter would flood the table and recurse into
/// this writer). Debug/Trace stay console-only — documented in the UI.
/// Only CorrelationId/WorkflowRunId properties are stored (allowlist), so
/// no other structured property can smuggle a secret into the table.
///
/// Retention (config Audit:RetentionDays / Audit:AuditRetentionDays,
/// defaults 90 / 365 days): pruned at startup and at most hourly while
/// running. Guest/demo tenant data is still deleted wholesale with the
/// tenant (DemoSessionService), which includes its log/audit rows.
/// </summary>
public sealed class DurableLogWriter(
    IServiceScopeFactory scopeFactory, IConfiguration configuration)
    : IHostedService
{
    public const int DefaultSystemRetentionDays = 90;
    public const int DefaultAuditRetentionDays = 365;

    private readonly Channel<object> _queue = Channel.CreateBounded<object>(
        new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true
        });
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private DateTime _lastPruneUtc = DateTime.MinValue;
    private long _dropped;

    public int SystemRetentionDays => Math.Clamp(
        configuration.GetValue("Audit:RetentionDays", DefaultSystemRetentionDays),
        1, 3650);
    public int AuditRetentionDays => Math.Clamp(
        configuration.GetValue("Audit:AuditRetentionDays", DefaultAuditRetentionDays),
        1, 3650);
    public long DroppedCount => Interlocked.Read(ref _dropped);

    private sealed record FlushMarker(TaskCompletionSource Done);

    public static bool ShouldPersist(string level, string category)
    {
        if (category.StartsWith("Microsoft.EntityFrameworkCore",
                StringComparison.Ordinal))
            return false;
        if (category.Contains(nameof(DurableLogWriter), StringComparison.Ordinal))
            return false;
        bool warningPlus = level is "Warning" or "Error" or "Critical";
        if (warningPlus) return true;
        if (level != "Information") return false; // Debug/Trace: console only
        return category.StartsWith("Muonroi", StringComparison.Ordinal)
            || category == "Program";
    }

    /// <summary>Non-blocking enqueue from the logger; never throws into a
    /// request path. A full queue drops (counted) rather than stalling.</summary>
    public void Enqueue(LogEntry entry)
    {
        if (!ShouldPersist(entry.Level, entry.Category)) return;
        if (!_queue.Writer.TryWrite(entry))
            Interlocked.Increment(ref _dropped);
    }

    /// <summary>Barrier: completes when everything queued so far is in the
    /// database. The logs endpoint awaits this so a just-performed action
    /// is visible immediately, not after the next batch tick.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (_loop is null) return; // not started yet (early startup)
        var marker = new FlushMarker(
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_queue.Writer.TryWrite(marker)) return;
        await marker.Done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)
            .ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken ct)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _queue.Writer.TryComplete();
        if (_loop is not null)
        {
            // Drain what is already queued so a graceful restart loses
            // nothing that was logged before shutdown began.
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(10), ct); }
            catch (TimeoutException) { _stop?.Cancel(); }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var batch = new List<LogEntry>(200);
        var markers = new List<FlushMarker>();
        try
        {
            while (await _queue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                // Collect one batch: everything already queued (cap 200),
                // flush markers complete after their batch is written.
                while (batch.Count < 200 && _queue.Reader.TryRead(out object? item))
                {
                    if (item is LogEntry entry) batch.Add(entry);
                    else if (item is FlushMarker marker) markers.Add(marker);
                }
                if (batch.Count > 0)
                {
                    await WriteBatchAsync(batch).ConfigureAwait(false);
                    batch.Clear();
                }
                foreach (FlushMarker marker in markers) marker.Done.TrySetResult();
                markers.Clear();
                await MaybePruneAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        finally
        {
            // Final drain on channel completion (graceful stop).
            while (_queue.Reader.TryRead(out object? item))
            {
                if (item is LogEntry entry) batch.Add(entry);
                else if (item is FlushMarker marker) markers.Add(marker);
            }
            if (batch.Count > 0)
                await WriteBatchAsync(batch).ConfigureAwait(false);
            foreach (FlushMarker marker in markers) marker.Done.TrySetResult();
        }
    }

    private async Task WriteBatchAsync(List<LogEntry> batch)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            AppDbContext db = scope.ServiceProvider
                .GetRequiredService<AppDbContext>();
            foreach (LogEntry e in batch)
            {
                db.SystemLogs.Add(new SystemLogEntry
                {
                    TenantId = string.IsNullOrWhiteSpace(e.TenantId)
                        ? null : e.TenantId,
                    Level = e.Level,
                    Category = AuditService.SanitizeCategory(e.Category),
                    Message = AuditService.SanitizeDetails(e.Message, 2000),
                    CorrelationId = Prop(e, "CorrelationId"),
                    WorkflowRunId = Prop(e, "WorkflowRunId"),
                    CreatedAt = DateTime.SpecifyKind(e.TimeUtc, DateTimeKind.Utc)
                });
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Never log through ILogger here (recursion into this writer)
            // and never crash the host because the log table is briefly
            // unavailable (e.g. before SeedData created it). The batch is
            // dropped and counted; audit actions are written synchronously
            // by AuditService and are unaffected.
            Interlocked.Add(ref _dropped, batch.Count);
        }

        static string? Prop(LogEntry e, string key) =>
            e.Properties.TryGetValue(key, out string? value) &&
            !string.IsNullOrWhiteSpace(value)
                ? value[..Math.Min(value.Length, 128)]
                : null;
    }

    private async Task MaybePruneAsync()
    {
        if (DateTime.UtcNow - _lastPruneUtc < TimeSpan.FromHours(1)) return;
        _lastPruneUtc = DateTime.UtcNow;
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            AppDbContext db = scope.ServiceProvider
                .GetRequiredService<AppDbContext>();
            await PruneAsync(db, DateTime.UtcNow,
                SystemRetentionDays, AuditRetentionDays).ConfigureAwait(false);
        }
        catch (Exception) { /* table may not exist yet; retry next hour */ }
    }

    /// <summary>Retention prune, also called directly by tests. Returns
    /// (system rows deleted, audit rows deleted).</summary>
    public static async Task<(int System, int Audit)> PruneAsync(
        AppDbContext db, DateTime nowUtc, int systemRetentionDays,
        int auditRetentionDays, CancellationToken ct = default)
    {
        DateTime systemCutoff = nowUtc.AddDays(-Math.Max(1, systemRetentionDays));
        DateTime auditCutoff = nowUtc.AddDays(-Math.Max(1, auditRetentionDays));
        int system = await db.SystemLogs
            .Where(l => l.CreatedAt < systemCutoff)
            .ExecuteDeleteAsync(ct);
        int audit = await db.AuditLogs
            .Where(a => a.CreatedAt < auditCutoff)
            .ExecuteDeleteAsync(ct);
        return (system, audit);
    }
}
