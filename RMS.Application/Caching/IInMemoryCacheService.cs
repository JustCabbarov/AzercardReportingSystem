namespace RMS.Application.Caching;

public interface IInMemoryCacheService
{
    bool IsEnabled { get; }

    bool TryGet<T>(string key, out T? value);

    Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null,
        CancellationToken ct = default);

    void Remove(string key);
    void Clear();
    void RegisterClearHook(Action hook);
    InMemoryCacheStats GetStats();
}

public sealed record InMemoryCacheStats(
    int ActiveKeys,
    long Hits,
    long Misses,
    long Bypasses,
    bool Enabled);
