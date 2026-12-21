using System.Collections.Concurrent;
using Muonroi.Caching.Abstractions.Distributed;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// In-memory <see cref="IMCacheService"/> adapter.
///
/// Upstream gap (see docs/RULE-ENGINE-DEPTH-PLAN.md): the only IMCacheService
/// implementation in the building block is RedisCacheService
/// (Muonroi.Caching.Redis), yet Muonroi.AuthZ's policy evaluator requires
/// IMCacheService. Without Redis this adapter keeps the contract working;
/// when RedisConfigs:Enable=true the Redis implementation replaces it.
/// Values are stored by reference (no serialization), which also makes
/// non-JSON-round-trippable values (e.g. AuthZ AuthorizationResult with
/// private init setters) safe here — they would break over Redis.
/// </summary>
public sealed class InMemoryMCacheService : IMCacheService
{
    private sealed record Entry(object? Value, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, Entry> _entries =
        new(StringComparer.OrdinalIgnoreCase);

    private static string FullKey(string key, CacheEntryOptions? options) =>
        string.IsNullOrWhiteSpace(options?.KeyNamespace)
            ? key
            : $"{options.KeyNamespace}:{key}";

    public Task<T?> GetAsync<T>(string key, CancellationToken token = default)
    {
        // The interface has no options on reads; entries written with a
        // namespace are also mirrored under the bare key (see SetAsync) so
        // read/write key shapes used by building-block callers both hit.
        if (_entries.TryGetValue(key, out Entry? entry))
        {
            if (entry.ExpiresAt > DateTimeOffset.UtcNow)
                return Task.FromResult(entry.Value is T typed ? typed : default);
            _entries.TryRemove(key, out _);
        }
        return Task.FromResult<T?>(default);
    }

    public Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null,
        CancellationToken token = default)
    {
        TimeSpan ttl = options?.AbsoluteExpirationRelativeToNow ?? TimeSpan.FromMinutes(1440);
        var entry = new Entry(value, DateTimeOffset.UtcNow + ttl);
        _entries[FullKey(key, options)] = entry;
        _entries[key] = entry;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key, CancellationToken token = default)
    {
        _entries.TryRemove(key, out _);
        foreach (string namespaced in _entries.Keys
                     .Where(k => k.EndsWith(":" + key, StringComparison.OrdinalIgnoreCase))
                     .ToList())
            _entries.TryRemove(namespaced, out _);
        return Task.CompletedTask;
    }

    public Task RefreshAsync(string key, CancellationToken token = default) =>
        Task.CompletedTask;

    public async Task<T?> GetOrSetAsync<T>(string key, Func<Task<T?>> factory,
        CacheEntryOptions? options = null, CancellationToken token = default)
        where T : class
    {
        T? cached = await GetAsync<T>(key, token);
        if (cached is not null) return cached;
        T? created = await factory();
        if (created is not null) await SetAsync(key, created, options, token);
        return created;
    }
}
