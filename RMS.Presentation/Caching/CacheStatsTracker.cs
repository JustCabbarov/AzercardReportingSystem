namespace RMS.Presentation.Caching;

public sealed class CacheStatsTracker
{
    private long _outputHits;
    private long _outputMisses;
    private long _outputBypasses;
    private long _lastWarmupDurationMs;
    private int _warmedEndpointsCount;
    private DateTimeOffset? _lastWarmupAt;
    private DateTimeOffset? _nextScheduledWarmupAt;

    public void RecordHit() => Interlocked.Increment(ref _outputHits);
    public void RecordMiss() => Interlocked.Increment(ref _outputMisses);
    public void RecordBypass() => Interlocked.Increment(ref _outputBypasses);

    public void RecordWarmup(int warmedCount, long durationMs)
    {
        Interlocked.Exchange(ref _warmedEndpointsCount, warmedCount);
        Interlocked.Exchange(ref _lastWarmupDurationMs, durationMs);
        _lastWarmupAt = DateTimeOffset.UtcNow;
    }

    public void SetNextScheduledWarmup(DateTimeOffset? nextRunUtc)
    {
        _nextScheduledWarmupAt = nextRunUtc;
    }

    public (long Hits, long Misses, long Bypasses, double HitRatioPct, DateTimeOffset? LastWarmupAt, long LastWarmupDurationMs, int WarmedEndpointsCount, DateTimeOffset? NextScheduledWarmupAt) Snapshot()
    {
        var hits = Interlocked.Read(ref _outputHits);
        var misses = Interlocked.Read(ref _outputMisses);
        var bypasses = Interlocked.Read(ref _outputBypasses);
        var total = hits + misses;
        var ratio = total > 0 ? Math.Round(hits * 100.0 / total, 2) : 0.0;

        return (
            hits,
            misses,
            bypasses,
            ratio,
            _lastWarmupAt,
            Interlocked.Read(ref _lastWarmupDurationMs),
            Volatile.Read(ref _warmedEndpointsCount),
            _nextScheduledWarmupAt);
    }
}
