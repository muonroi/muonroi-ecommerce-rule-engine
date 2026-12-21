using System.Collections.Concurrent;
using Muonroi.Logging.Masking;

namespace MuonroiRuleEngine.Api.Logging;

/// <summary>One captured structured log entry for the in-Studio log viewer.</summary>
public sealed record LogEntry(
    DateTime TimeUtc, string Level, string Category, string Message,
    IReadOnlyDictionary<string, string> Properties, string? TenantId = null);

/// <summary>
/// In-memory ring buffer of the last ~500 log entries so the user can see
/// production log value inside Studio. Every entry is tagged with the
/// tenant that produced it (ambient ITenantContext / log scope) so the
/// viewer can isolate tenants; untagged system entries are host-only.
/// Resets on restart/redeploy (documented limitation); the ECS console
/// stream remains the durable-ish source on the host.
/// </summary>
public sealed class LogRingBuffer(int capacity = 500)
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private int _count;

    public void Add(LogEntry entry)
    {
        _entries.Enqueue(entry);
        if (Interlocked.Increment(ref _count) > capacity)
        {
            _entries.TryDequeue(out _);
            Interlocked.Decrement(ref _count);
        }
    }

    private static string CategoryShortName(string category) =>
        category.Split('.').LastOrDefault() ?? category;

    private static bool PropertyContains(LogEntry entry, string key, string needle) =>
        entry.Properties.TryGetValue(key, out string? value) &&
        value.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>Tenant-isolated query: unless <paramref name="allTenants"/>
    /// (host admin / ApiKey), only entries tagged with
    /// <paramref name="tenantId"/> are returned — untagged system entries
    /// and other tenants' entries never leak to a tenant session.</summary>
    public IReadOnlyList<LogEntry> Query(string? level, string? search, int take,
        string? tenantId = null, bool allTenants = false)
    {
        IEnumerable<LogEntry> query = _entries.Reverse();
        if (!allTenants)
            query = query.Where(e => tenantId is not null &&
                string.Equals(e.TenantId, tenantId, StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(level))
            query = query.Where(e => string.Equals(e.Level, level, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(search))
        {
            // Phạm vi tìm = đúng các trường giao diện hiển thị: nội dung,
            // mức, tên nguồn (phần cuối category), mã shop (tenantId),
            // mã truy vết và mã lượt chạy. Không khớp tên/giá trị property
            // ẩn khác — gõ "tenant" không còn kéo về mọi dòng có property
            // TenantId, và mã shop hiển thị thì tìm được thật.
            string needle = search.Trim();
            query = query.Where(e =>
                e.Message.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                e.Level.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                CategoryShortName(e.Category)
                    .Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                (e.TenantId?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false) ||
                PropertyContains(e, "CorrelationId", needle) ||
                PropertyContains(e, "WorkflowRunId", needle));
        }
        return query.Take(Math.Clamp(take, 1, capacity)).ToList();
    }
}

/// <summary>
/// ILoggerProvider feeding the ring buffer alongside Muonroi ECS console.
/// Messages/properties pass through Muonroi's MLogMasker again here so even
/// plain ILogger calls cannot leak api-key-like values into the viewer.
/// </summary>
public sealed class RingBufferLogProvider(LogRingBuffer buffer, MLogMasker masker)
    : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public ILogger CreateLogger(string categoryName) => new RingBufferLogger(categoryName, buffer, masker, () => _scopes);

    public void Dispose() { }

    private sealed class RingBufferLogger(
        string category, LogRingBuffer buffer, MLogMasker masker,
        Func<IExternalScopeProvider?> scopes) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            scopes()?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                foreach ((string key, object? value) in pairs)
                    if (key != "{OriginalFormat}" && value is not null)
                        properties[key] = masker.MaskValue(key, value)?.ToString() ?? "";
            scopes()?.ForEachScope((scope, props) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> scopePairs)
                    foreach ((string key, object? value) in scopePairs)
                        if (value is not null && !props.ContainsKey(key))
                            props[key] = masker.MaskValue(key, value)?.ToString() ?? "";
            }, properties);

            string message = formatter(state, exception);
            if (exception is not null)
                message += $" | {exception.GetType().Name}: {exception.Message}";
            // Tag the tenant at write time: explicit log scope/property
            // wins, else the ambient tenant the session middleware
            // published (Muonroi.Tenancy.Core). Host/system work has no
            // tenant and stays host-only in the viewer.
            string? tenantId =
                properties.TryGetValue("TenantId", out string? scoped) &&
                !string.IsNullOrWhiteSpace(scoped)
                    ? scoped
                    : Muonroi.Tenancy.Core.TenantContext.CurrentTenantId;
            buffer.Add(new LogEntry(
                DateTime.UtcNow, logLevel.ToString(), category,
                masker.MaskText(message), properties, tenantId));
        }
    }
}
