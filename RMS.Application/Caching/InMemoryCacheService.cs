using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace RMS.Application.Caching;

public sealed class InMemoryCacheService : IInMemoryCacheService
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(20);
    private static readonly TimeSpan FactoryTimeout = TimeSpan.FromSeconds(95);

    private sealed class RefCountedLock
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount;
    }

    private readonly IMemoryCache _cache;
    private readonly ConcurrentDictionary<string, byte> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _locksGate = new();
    private readonly Dictionary<string, RefCountedLock> _locks = new(StringComparer.OrdinalIgnoreCase);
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

        var lockEntry = RentLock(key);
        var acquired = false;
        try
        {
            await lockEntry.Semaphore.WaitAsync(ct);
            acquired = true;

            if (_cache.TryGetValue(key, out cached) && cached is not null)
            {
                Interlocked.Increment(ref _hits);
                return cached;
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
                lockEntry.Semaphore.Release();

            ReturnLock(key, lockEntry);
        }
    }

    private RefCountedLock RentLock(string key)
    {
        lock (_locksGate)
        {
            if (!_locks.TryGetValue(key, out var entry))
            {
                entry = new RefCountedLock();
                _locks[key] = entry;
            }

            entry.RefCount++;
            return entry;
        }
    }

    private void ReturnLock(string key, RefCountedLock entry)
    {
        var shouldDispose = false;
        lock (_locksGate)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0 &&
                _locks.TryGetValue(key, out var current) &&
                ReferenceEquals(current, entry))
            {
                _locks.Remove(key);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
            entry.Semaphore.Dispose();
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
