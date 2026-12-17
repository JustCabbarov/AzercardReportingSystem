using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace RMS.Application.Caching;

public sealed class InMemoryCacheService : IInMemoryCacheService
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(20);
    private static readonly TimeSpan FactoryTimeout = TimeSpan.FromSeconds(95);

    private abstract class InFlightEntryBase
    {
        public readonly CancellationTokenSource FactoryCts = new(FactoryTimeout);
        public int ActiveWaiters;
        public int CtsUsers = 1;
        public bool IsFinished;
    }

    private sealed class InFlightEntry<T> : InFlightEntryBase
    {
        public readonly TaskCompletionSource<T> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly IMemoryCache _cache;
    private readonly ConcurrentDictionary<string, byte> _keys = new(StringComparer.Ordinal);
    private readonly object _inFlightGate = new();
    private readonly Dictionary<string, InFlightEntryBase> _inFlight = new(StringComparer.Ordinal);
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

    public bool TryGet<T>(string key, out T? value)
    {
        if (!IsEnabled)
        {
            value = default;
            return false;
        }

        if (_cache.TryGetValue(key, out T? cached) && cached is not null)
        {
            Interlocked.Increment(ref _hits);
            value = cached;
            return true;
        }

        value = default;
        return false;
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

        ct.ThrowIfCancellationRequested();

        InFlightEntry<T> entry;
        var isLeader = false;

        lock (_inFlightGate)
        {
            if (_cache.TryGetValue(key, out cached) && cached is not null)
            {
                Interlocked.Increment(ref _hits);
                return cached;
            }

            if (_inFlight.TryGetValue(key, out var existing) && existing is InFlightEntry<T> existingEntry)
            {
                entry = existingEntry;
                entry.ActiveWaiters++;
            }
            else
            {
                entry = new InFlightEntry<T> { ActiveWaiters = 1 };
                _inFlight[key] = entry;
                isLeader = true;
            }
        }

        if (isLeader)
            _ = RunInFlightAsync(key, entry, factory, ttl);

        try
        {
            var result = await entry.Tcs.Task.WaitAsync(ct);
            if (!isLeader)
                Interlocked.Increment(ref _hits);
            return result;
        }
        finally
        {
            ReleaseWaiter(key, entry);
        }
    }

    private async Task RunInFlightAsync<T>(
        string key,
        InFlightEntry<T> entry,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl)
    {
        Interlocked.Increment(ref _misses);
        try
        {
            var value = await factory(entry.FactoryCts.Token);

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

            FinishEntry(key, entry);
            entry.Tcs.TrySetResult(value);
        }
        catch (OperationCanceledException oce)
        {
            FinishEntry(key, entry);
            if (oce.CancellationToken.IsCancellationRequested)
                entry.Tcs.TrySetCanceled(oce.CancellationToken);
            else
                entry.Tcs.TrySetCanceled();
        }
        catch (Exception ex)
        {
            FinishEntry(key, entry);
            entry.Tcs.TrySetException(ex);
            _ = entry.Tcs.Task.Exception;
        }
        finally
        {
            FinishEntry(key, entry);
            ReleaseCts(entry);
        }
    }

    private void FinishEntry(string key, InFlightEntryBase entry)
    {
        lock (_inFlightGate)
        {
            if (entry.IsFinished)
                return;

            entry.IsFinished = true;
            if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                _inFlight.Remove(key);
        }
    }

    private void ReleaseWaiter(string key, InFlightEntryBase entry)
    {
        var shouldCancel = false;
        lock (_inFlightGate)
        {
            entry.ActiveWaiters--;
            if (!entry.IsFinished && entry.ActiveWaiters <= 0)
            {
                entry.IsFinished = true;
                if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                    _inFlight.Remove(key);

                if (entry.CtsUsers > 0)
                {
                    entry.CtsUsers++;
                    shouldCancel = true;
                }
            }
        }

        if (shouldCancel)
        {
            try
            {
                entry.FactoryCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                ReleaseCts(entry);
            }
        }
    }

    private void ReleaseCts(InFlightEntryBase entry)
    {
        var shouldDispose = false;
        lock (_inFlightGate)
        {
            entry.CtsUsers--;
            if (entry.CtsUsers <= 0)
                shouldDispose = true;
        }

        if (shouldDispose)
            entry.FactoryCts.Dispose();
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
