using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace RMS.Application.Caching;

public sealed class InMemoryCacheService : IInMemoryCacheService
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(20);
    // Lock wait (10s) + factory timeout (95s) = 105s worst case < nginx proxy_read_timeout (120s),
    // leaving a 15s safety margin for serialization and compression.
    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FactoryTimeout = TimeSpan.FromSeconds(95);

    private readonly IMemoryCache _cache;
    private readonly ILogger<InMemoryCacheService>? _logger;
    private readonly ConcurrentDictionary<string, byte> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentBag<Action> _clearHooks = new();

    private long _hits;
    private long _misses;
    private long _bypasses;

    public bool IsEnabled { get; }

    public InMemoryCacheService(
        IMemoryCache cache,
        IConfiguration? configuration = null,
        ILogger<InMemoryCacheService>? logger = null)
    {
        _cache = cache;
        _logger = logger;
        var raw = configuration?["CACHE_ENABLED"]
            ?? Environment.GetEnvironmentVariable("CACHE_ENABLED")
            ?? configuration?["InMemoryCache:Enabled"];
        IsEnabled = ParseEnabled(raw, defaultValue: true);
    }

    private static bool ParseEnabled(string? raw, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return defaultValue;

        return raw.Trim().ToLowerInvariant() is not ("false" or "0" or "off" or "no");
    }

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
        {
            Interlocked.Increment(ref _bypasses);
            using var bypassCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bypassCts.CancelAfter(FactoryTimeout);
            return await factory(bypassCts.Token);
        }

        if (_cache.TryGetValue(key, out T? cached) && cached is not null)
        {
            Interlocked.Increment(ref _hits);
            return cached;
        }

        var keyLock = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        var acquired = await keyLock.WaitAsync(LockWaitTimeout, ct);
        try
        {
            if (_cache.TryGetValue(key, out cached) && cached is not null)
            {
                Interlocked.Increment(ref _hits);
                return cached;
            }

            if (!acquired)
            {
                // Deliberate fallback: if the lock holder is stuck (e.g. slow/stalled DB call),
                // proceed unguarded instead of blocking/failing subsequent callers with 504.
                // Stampede risk is bounded by CommandTimeout (90s), FactoryTimeout (95s), and MaxPoolSize (100).
                _logger?.LogWarning(
                    "InMemoryCache lock wait timed out after {TimeoutSeconds}s for key {CacheKey}; executing unguarded fallback.",
                    LockWaitTimeout.TotalSeconds,
                    key);
            }

            Interlocked.Increment(ref _misses);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(FactoryTimeout);
            var value = await factory(timeoutCts.Token);

            var options = new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = ttl ?? DefaultTtl,
                Size = 1
            };

            options.RegisterPostEvictionCallback((evictedKey, _, _, _) =>
            {
                if (evictedKey is string k)
                    _keys.TryRemove(k, out _);
            });

            _cache.Set(key, value, options);
            _keys.TryAdd(key, 0);
            return value;
        }
        finally
        {
            if (acquired)
                keyLock.Release();
        }
    }

    public void Remove(string key)
    {
        _cache.Remove(key);
        _keys.TryRemove(key, out _);
    }

    public void RegisterClearHook(Action hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        _clearHooks.Add(hook);
    }

    public void Clear()
    {
        foreach (var key in _keys.Keys.ToList())
        {
            _cache.Remove(key);
            _keys.TryRemove(key, out _);
        }

        foreach (var hook in _clearHooks)
        {
            hook();
        }
    }

    public InMemoryCacheStats GetStats()
        => new(
            _keys.Count,
            Interlocked.Read(ref _hits),
            Interlocked.Read(ref _misses),
            Interlocked.Read(ref _bypasses),
            IsEnabled);
}
