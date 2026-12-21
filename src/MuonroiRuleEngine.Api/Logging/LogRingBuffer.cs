using System.Collections.Concurrent;
using Muonroi.Logging.Masking;

namespace MuonroiRuleEngine.Api.Logging;

/// <summary>One captured structured log entry for the in-Studio log viewer.</summary>
public sealed record LogEntry(
    DateTime TimeUtc, string Level, string Category, string Message,
    IReadOnlyDictionary<string, string> Properties);

/// <summary>
/// In-memory ring buffer of the last ~500 log entries so the user can see
/// production log value inside Studio without the Render dashboard.
/// Resets on spin-down/redeploy (documented limitation); the ECS console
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

    public IReadOnlyList<LogEntry> Query(string? level, string? search, int take)
    {
        IEnumerable<LogEntry> query = _entries.Reverse();
        if (!string.IsNullOrWhiteSpace(level))
            query = query.Where(e => string.Equals(e.Level, level, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(e =>
                e.Message.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.Category.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.Properties.Values.Any(v => v.Contains(search, StringComparison.OrdinalIgnoreCase)));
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
            buffer.Add(new LogEntry(
                DateTime.UtcNow, logLevel.ToString(), category,
                masker.MaskText(message), properties));
        }
    }
}
