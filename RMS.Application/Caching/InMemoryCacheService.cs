using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace RMS.Application.Caching;

public sealed class InMemoryCacheService : IInMemoryCacheService
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(20);

    private readonly IMemoryCache _cache;
    private readonly ConcurrentDictionary<string, byte> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentBag<Action> _clearHooks = new();

    private long _hits;
    private long _misses;
    private long _bypasses;

    public bool IsEnabled { get; }

    public InMemoryCacheService(IMemoryCache cache, IConfiguration? configuration = null)
    {
        _cache = cache;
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
            bypassCts.CancelAfter(TimeSpan.FromSeconds(180));
            return await factory(bypassCts.Token);
        }

        if (_cache.TryGetValue(key, out T? cached) && cached is not null)
        {
            Interlocked.Increment(ref _hits);
            return cached;
        }

        var keyLock = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out cached) && cached is not null)
            {
                Interlocked.Increment(ref _hits);
                return cached;
            }

            Interlocked.Increment(ref _misses);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(180));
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
