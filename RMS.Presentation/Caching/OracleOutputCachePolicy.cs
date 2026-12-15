using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Primitives;

namespace RMS.Presentation.Caching;

/// <summary>
/// Full in-memory OutputCache policy for all Oracle analytical endpoints.
/// Intentionally caches requests carrying Authorization headers (shared BI data)
/// while excluding Auth, System CRUD, Cache management, and Swagger routes.
/// Honors CACHE_ENABLED / InMemoryCache:Enabled kill switch.
/// </summary>
public sealed class OracleOutputCachePolicy : IOutputCachePolicy
{
    public const string AllOracleTag = "oracle-analytics";
    private const string TtlSecondsItemKey = "OracleCacheTtlSeconds";

    private static readonly string[] OraclePrefixes =
    [
        "/api/AcquiringDevice",
        "/api/AzMap",
        "/api/CardActivity",
        "/api/CardDashboard",
        "/api/cards",
        "/api/devices",
        "/api/General",
        "/api/MarketBenchmark",
        "/api/NewCard",
        "/api/SectorSpend",
        "/api/SummaryTransaction",
        "/api/TransactionDetailed",
        "/api/WorldMap"
    ];

    private static readonly string[] LookupSegments =
    [
        "/filter-options",
        "/filters",
        "/latest-month",
        "/first-month",
        "/GetBanks",
        "/GetMccGroups",
        "/banks",
        "/devices",
        "/cities",
        "/regions"
    ];

    private readonly bool _enabled;
    private readonly TimeSpan _defaultTtl;
    private readonly TimeSpan _lookupTtl;
    private readonly CacheStatsTracker _stats;

    public OracleOutputCachePolicy(InMemoryCacheOptions options, CacheStatsTracker stats)
    {
        _enabled = options.Enabled;
        _defaultTtl = TimeSpan.FromMinutes(Math.Max(1, options.DefaultExpirationMinutes));
        _lookupTtl = TimeSpan.FromMinutes(Math.Max(1, options.LookupExpirationMinutes));
        _stats = stats;
    }

    public static bool IsOracleAnalyticsPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
            return false;

        foreach (var prefix in OraclePrefixes)
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        var request = context.HttpContext.Request;

        if ((!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) ||
            !IsOracleAnalyticsPath(request.Path))
        {
            return ValueTask.CompletedTask;
        }

        if (!_enabled)
        {
            context.EnableOutputCaching = false;
            context.AllowCacheLookup = false;
            context.AllowCacheStorage = false;
            _stats.RecordBypass();

            context.HttpContext.Response.OnStarting(() =>
            {
                var headers = context.HttpContext.Response.Headers;
                headers["X-Cache"] = "BYPASS";
                headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                headers["Pragma"] = "no-cache";
                return Task.CompletedTask;
            });

            return ValueTask.CompletedTask;
        }

        var pathValue = request.Path.Value ?? string.Empty;
        var isLookup = LookupSegments.Any(s => pathValue.EndsWith(s, StringComparison.OrdinalIgnoreCase));
        var ttl = isLookup ? _lookupTtl : _defaultTtl;
        var ttlSeconds = (int)ttl.TotalSeconds;

        context.EnableOutputCaching = true;
        context.AllowCacheLookup = true;
        context.AllowCacheStorage = true;
        // Disabled OutputCacheMiddleware locking: ASP.NET OutputCache locking has no wait timeout
        // and held URLs blocked for hours/days when a single request stalled on a dead socket.
        // Bounded stampede protection (10s lock wait) is handled in InMemoryCacheService instead.
        context.AllowLocking = false;
        context.CacheVaryByRules.QueryKeys = "*";
        context.CacheVaryByRules.VaryByHost = false;
        context.ResponseExpirationTimeSpan = ttl;
        context.HttpContext.Items[TtlSecondsItemKey] = ttlSeconds;

        context.HttpContext.Response.OnStarting(() =>
        {
            var headers = context.HttpContext.Response.Headers;
            if (context.HttpContext.Response.StatusCode == StatusCodes.Status200OK &&
                StringValues.IsNullOrEmpty(headers.SetCookie))
            {
                headers["Cache-Control"] = $"public, max-age={ttlSeconds}";
                if (!headers.ContainsKey("X-Cache"))
                {
                    headers["X-Cache"] = "MISS";
                }
            }
            return Task.CompletedTask;
        });

        context.Tags.Add(AllOracleTag);

        return ValueTask.CompletedTask;
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        _stats.RecordHit();
        var headers = context.HttpContext.Response.Headers;
        headers["X-Cache"] = "HIT";
        if (context.HttpContext.Items.TryGetValue(TtlSecondsItemKey, out var ttlObj) && ttlObj is int ttlSec)
        {
            headers["Cache-Control"] = $"public, max-age={ttlSec}";
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        if (!_enabled)
            return ValueTask.CompletedTask;

        var response = context.HttpContext.Response;

        if (response.StatusCode != StatusCodes.Status200OK ||
            !StringValues.IsNullOrEmpty(response.Headers.SetCookie))
        {
            context.AllowCacheStorage = false;
            return ValueTask.CompletedTask;
        }

        _stats.RecordMiss();
        return ValueTask.CompletedTask;
    }
}
