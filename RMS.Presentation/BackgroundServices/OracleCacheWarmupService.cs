using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RMS.Application.Caching;
using RMS.Presentation.Caching;

namespace RMS.Presentation.BackgroundServices;

public sealed partial class OracleCacheWarmupService : BackgroundService
{
    private static readonly string[] Phase1LookupRoutes =
    [
        "/api/General/GetBanks",
        "/api/General/GetMccGroups",
        "/api/cards/filter-options",
        "/api/devices/filters",
        "/api/devices/latest-month",
        "/api/CardDashboard/filters",
        "/api/AcquiringDevice/filter-options",
        "/api/TransactionDetailed/banks",
        "/api/TransactionDetailed/devices",
        "/api/AzMap/cities",
        "/api/AzMap/regions",
        "/api/AzMap/banks",
        "/api/AzMap/filter-options",
        "/api/WorldMap/filter-options"
    ];

    // Presets 2y, 1y, 6m, 3m only (3y and "all" intentionally excluded).
    private static readonly int[] AcquiringPresetMonths = [24, 12, 6, 3];
    private static readonly string[] AcquiringCategories = ["Turnover", "Count", "Average"];
    private static readonly string[] AcquiringTrendGranularities = ["Month", "Quarter", "Year"];
    private static readonly string[] DefaultAcquiringDeviceTypes = ["POS", "ATM", "ECOM", "C2C", "UFX"];

    private readonly IServiceProvider _services;
    private readonly IOutputCacheStore _outputCacheStore;
    private readonly IInMemoryCacheService _memoryCache;
    private readonly InMemoryCacheOptions _options;
    private readonly CacheStatsTracker _stats;
    private readonly ILogger<OracleCacheWarmupService> _logger;
    private readonly int _delaySeconds;
    private readonly bool _runOnStartup;
    private readonly bool _dailyScheduleEnabled;
    private readonly int _dailyHour;
    private readonly int _dailyMinute;
    private readonly TimeZoneInfo _timeZone;
    private readonly string _timeZoneLabel;

    public bool DailyScheduleEnabled => _dailyScheduleEnabled;
    public string DailyScheduleDescription => $"{_dailyHour:D2}:{_dailyMinute:D2} {_timeZoneLabel}";

    public OracleCacheWarmupService(
        IServiceProvider services,
        IOutputCacheStore outputCacheStore,
        IInMemoryCacheService memoryCache,
        IOptions<InMemoryCacheOptions> options,
        CacheStatsTracker stats,
        ILogger<OracleCacheWarmupService> logger,
        IConfiguration? configuration = null)
    {
        _services = services;
        _outputCacheStore = outputCacheStore;
        _memoryCache = memoryCache;
        _options = options.Value;
        _stats = stats;
        _logger = logger;
        _delaySeconds = Math.Max(0, configuration?.GetValue<int?>("CacheWarmup:DelaySeconds") ?? 10);
        _runOnStartup = configuration?.GetValue<bool?>("CacheWarmup:RunOnStartup") ?? true;
        _dailyScheduleEnabled = configuration?.GetValue<bool?>("CacheWarmup:DailyScheduleEnabled") ?? true;
        _dailyHour = Math.Clamp(configuration?.GetValue<int?>("CacheWarmup:DailyHour") ?? 7, 0, 23);
        _dailyMinute = Math.Clamp(configuration?.GetValue<int?>("CacheWarmup:DailyMinute") ?? 0, 0, 59);
        var configuredTz = configuration?["CacheWarmup:TimeZoneId"];
        _timeZone = ResolveTimeZone(configuredTz);
        _timeZoneLabel = string.IsNullOrWhiteSpace(configuredTz) ? "Asia/Baku" : configuredTz.Trim();
    }

    public async Task ClearAllCachesAsync(CancellationToken ct = default)
    {
        await _outputCacheStore.EvictByTagAsync(OracleOutputCachePolicy.AllOracleTag, ct);
        _memoryCache.Clear();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Oracle cache warmup atlandı: CACHE_ENABLED=false.");
            return;
        }

        if (_options.WarmupOnStartup && _runOnStartup)
        {
            try
            {
                if (_delaySeconds > 0)
                    await Task.Delay(TimeSpan.FromSeconds(_delaySeconds), stoppingToken);

                await RunWarmupWithRetryAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Oracle başlanğıc cache warmup zamanı gözlənilməz xəta.");
            }
        }

        while (_dailyScheduleEnabled && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                var nextRunUtc = GetNextScheduledRunUtc(DateTime.UtcNow, out var targetLocal);
                _stats.SetNextScheduledWarmup(nextRunUtc);

                var delay = nextRunUtc - DateTimeOffset.UtcNow;
                _logger.LogInformation(
                    "Gündəlik cache yeniləmə planlaşdırıldı: {TargetLocal:yyyy-MM-dd HH:mm} ({TimeZone}, {DelayHours:F1} saat sonra).",
                    targetLocal, _timeZoneLabel, Math.Max(0, delay.TotalHours));

                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, stoppingToken);

                _logger.LogInformation(
                    "Planlaşdırılmış gündəlik cache təmizləmə və warmup başladılır ({Schedule}).",
                    DailyScheduleDescription);

                await ClearAllCachesAsync(stoppingToken);
                await RunWarmupWithRetryAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gündəlik cache yeniləmə dövründə gözlənilməz xəta.");
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
    }

    private async Task RunWarmupWithRetryAsync(CancellationToken ct)
    {
        var (warmed, total, _) = await WarmupAsync(ct);
        if (warmed < total && !ct.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Oracle cache warmup qismən tamamlandı ({Warmed}/{Total}), 15 san sonra təkrar yoxlanılır.",
                warmed, total);
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
            await WarmupAsync(ct);
        }
    }

    public async Task<(int WarmedCount, int TotalCount, long ElapsedMs)> WarmupAsync(CancellationToken ct = default)
    {
        var baseUrl = ResolveLocalBaseUrl();
        var sw = Stopwatch.StartNew();
        int warmed = 0;

        using var http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = TimeSpan.FromSeconds(180)
        };

        using var concurrency = new SemaphoreSlim(3, 3);

        // Phase 1: Lookups + dynamic max-date hints
        string? acqMaxDate = null;
        string[] acqDeviceTypes = DefaultAcquiringDeviceTypes;
        string? cardMaxMonth = null;
        string? devicesReportMonth = null;

        var phase1Tasks = Phase1LookupRoutes.Select(async route =>
        {
            await concurrency.WaitAsync(ct);
            try
            {
                var body = await GetRouteBodyAsync(http, route, ct);
                if (body is not null)
                {
                    Interlocked.Increment(ref warmed);

                    if (route.Equals("/api/AcquiringDevice/filter-options", StringComparison.OrdinalIgnoreCase))
                    {
                        acqMaxDate = TryExtractJsonStringProperty(body, "maxDate");
                        var extractedTypes = TryExtractJsonStringArrayProperty(body, "acquiringDeviceTypes");
                        if (extractedTypes.Length > 0)
                            acqDeviceTypes = extractedTypes;
                    }
                    else if (route.Equals("/api/cards/filter-options", StringComparison.OrdinalIgnoreCase))
                        cardMaxMonth = TryExtractJsonStringProperty(body, "maxMonth");
                    else if (route.Equals("/api/devices/latest-month", StringComparison.OrdinalIgnoreCase))
                        devicesReportMonth = TryExtractJsonStringProperty(body, "reportMonth");
                }
            }
            finally
            {
                concurrency.Release();
            }
        });

        await Task.WhenAll(phase1Tasks);

        // Phase 2: Frontend default opening queries (matching exact default query params)
        var todayBaku = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone).Date;
        var cal = BuildLast12CompletedMonthsRange(todayBaku);

        var acqPresetRanges = AcquiringPresetMonths
            .Select(m => BuildLastNCompletedMonthsRange(m, todayBaku, acqMaxDate))
            .Distinct()
            .ToArray();
        var acqRange = acqPresetRanges.FirstOrDefault(r => r.DateFrom == BuildLast12CompletedMonthsRange(todayBaku, acqMaxDate).DateFrom)
            ?? BuildLast12CompletedMonthsRange(todayBaku, acqMaxDate);
        var cardRange = !string.IsNullOrWhiteSpace(cardMaxMonth)
            ? BuildLast12CompletedMonthsRange(todayBaku, cardMaxMonth)
            : cal;

        var phase2Routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"/api/AzMap/filter?StartDate={cal.DateFrom}&EndDate={cal.DateTo}",
            $"/api/WorldMap/filter?StartDate={cal.DateFrom}&EndDate={cal.DateTo}",
            $"/api/CardDashboard/dashboard?DateFrom={cal.DateFrom}T00:00:00&DateTo={cal.DateTo}T00:00:00&RoundTo=0&DateGrouping=0",
            $"/api/SummaryTransaction/summary?DateFrom={cal.DateFrom}T00:00:00&DateTo={cal.DateTo}T00:00:00&Scale=1",
            $"/api/TransactionDetailed/summary?DateFrom={cal.DateFrom}T00:00:00&DateTo={cal.DateTo}T00:00:00",
            $"/api/MarketBenchmark/filter?StartDate={cal.DateFrom}&EndDate={cal.DateTo}",
            $"/api/SectorSpend/filter?startDate={cal.DateFrom}&endDate={cal.DateTo}"
        };

        var acqUnfilteredPhase2Ranges = new[] { cal }.Concat(acqPresetRanges).Distinct().ToArray();
        foreach (var r in acqUnfilteredPhase2Ranges)
        {
            phase2Routes.Add($"/api/AcquiringDevice/dashboard?FromDate={r.DateFrom}T00:00:00&ToDate={r.DateTo}T00:00:00&Category=Turnover&AmountUnit=Min");
            phase2Routes.Add($"/api/AcquiringDevice/trend?Dimension=total&Granularity=Month&FromDate={r.DateFrom}T00:00:00&ToDate={r.DateTo}T00:00:00&Category=Turnover&AmountUnit=Min");
        }

        var cardRanges = new[] { cal, cardRange }.Distinct().ToArray();
        foreach (var r in cardRanges)
        {
            phase2Routes.Add($"/api/cards/top-cards?FromMonth={r.StartMonthIso}&ToMonth={r.EndMonthIso}&dimension=payment_scheme");
            phase2Routes.Add($"/api/cards/xy-chart?XDimension=payment_scheme&YDimension=region_name&FromMonth={r.StartMonthIso}&ToMonth={r.EndMonthIso}");
        }

        if (TryExtractDatePrefix(devicesReportMonth, out var latestDay))
        {
            phase2Routes.Add($"/api/devices/share?dateFrom={latestDay}T00:00:00&dateTo={latestDay}T00:00:00&dimension=retail_category");
            phase2Routes.Add($"/api/devices/xy-analysis?dateFrom={latestDay}T00:00:00&dateTo={latestDay}T00:00:00&xDimension=retail_category&yDimension=region_name");
        }

        var cardPrevMonths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var devicePrevMonths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        var phase2Tasks = phase2Routes.Select(async route =>
        {
            await concurrency.WaitAsync(ct);
            try
            {
                var body = await GetRouteBodyAsync(http, route, ct);
                if (body is not null)
                {
                    Interlocked.Increment(ref warmed);

                    if (route.StartsWith("/api/cards/top-cards", StringComparison.OrdinalIgnoreCase))
                    {
                        var snapMonth = TryExtractFirstArrayElementStringProperty(body, "snapshotMonth");
                        if (TryShiftPreviousMonthIso(snapMonth, out var prevMonth))
                            cardPrevMonths.TryAdd(prevMonth, 0);
                    }
                    else if (route.StartsWith("/api/devices/share", StringComparison.OrdinalIgnoreCase))
                    {
                        var snapMonth = TryExtractFirstArrayElementStringProperty(body, "snapshotMonth");
                        if (TryShiftPreviousMonthIso(snapMonth, out var prevMonth))
                            devicePrevMonths.TryAdd(prevMonth, 0);
                    }
                }
            }
            finally
            {
                concurrency.Release();
            }
        });

        await Task.WhenAll(phase2Tasks);

        // Phase 3: Chained MoM previous-month queries
        var phase3Routes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prevMonth in cardPrevMonths.Keys)
            phase3Routes.Add($"/api/cards/top-cards?FromMonth={prevMonth}&ToMonth={prevMonth}&dimension=payment_scheme");

        foreach (var prevMonth in devicePrevMonths.Keys)
            phase3Routes.Add($"/api/devices/share?dateFrom={prevMonth}&dateTo={prevMonth}&dimension=retail_category");

        var phase3Tasks = phase3Routes.Select(async route =>
        {
            await concurrency.WaitAsync(ct);
            try
            {
                var body = await GetRouteBodyAsync(http, route, ct);
                if (body is not null)
                    Interlocked.Increment(ref warmed);
            }
            finally
            {
                concurrency.Release();
            }
        });

        await Task.WhenAll(phase3Tasks);

        // Phase 4A: Acquiring per-device base warmups (1 trend 2y + 4 preset dashboards per device, concurrency 3)
        // Warms each device's 25-month raw trend cache & per-range raw dashboard cache without stampede.
        var phase4ARoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var firstAcqPreset = acqPresetRanges.FirstOrDefault();
        foreach (var dev in acqDeviceTypes)
        {
            var devSuffix = $"&AcquiringDeviceTypes={Uri.EscapeDataString(dev)}";
            if (!string.IsNullOrEmpty(firstAcqPreset.DateFrom))
                phase4ARoutes.Add($"/api/AcquiringDevice/trend?Dimension=total&Granularity=Month&FromDate={firstAcqPreset.DateFrom}T00:00:00&ToDate={firstAcqPreset.DateTo}T00:00:00&Category=Turnover&AmountUnit=Min{devSuffix}");

            foreach (var r in acqPresetRanges)
                phase4ARoutes.Add($"/api/AcquiringDevice/dashboard?FromDate={r.DateFrom}T00:00:00&ToDate={r.DateTo}T00:00:00&Category=Turnover&AmountUnit=Min{devSuffix}");
        }

        var phase4ATasks = phase4ARoutes.Select(async route =>
        {
            await concurrency.WaitAsync(ct);
            try
            {
                var body = await GetRouteBodyAsync(http, route, ct);
                if (body is not null)
                    Interlocked.Increment(ref warmed);
            }
            finally
            {
                concurrency.Release();
            }
        });

        await Task.WhenAll(phase4ATasks);

        // Phase 4B: In-memory projections across Categories (Turnover/Count/Average) and Granularities (Month/Quarter/Year)
        // Hits raw caches populated in Phase 2 & Phase 4A (0 Oracle scans) and stores OutputCache entries.
        var phase4BRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deviceSuffixes = new[] { "" }
            .Concat(acqDeviceTypes.Select(d => $"&AcquiringDeviceTypes={Uri.EscapeDataString(d)}"))
            .ToArray();

        foreach (var devSuffix in deviceSuffixes)
        {
            foreach (var r in acqPresetRanges)
            {
                foreach (var cat in AcquiringCategories)
                {
                    var dashRoute = $"/api/AcquiringDevice/dashboard?FromDate={r.DateFrom}T00:00:00&ToDate={r.DateTo}T00:00:00&Category={cat}&AmountUnit=Min{devSuffix}";
                    if (!phase2Routes.Contains(dashRoute) && !phase4ARoutes.Contains(dashRoute))
                        phase4BRoutes.Add(dashRoute);

                    foreach (var gran in AcquiringTrendGranularities)
                    {
                        var trendRoute = $"/api/AcquiringDevice/trend?Dimension=total&Granularity={gran}&FromDate={r.DateFrom}T00:00:00&ToDate={r.DateTo}T00:00:00&Category={cat}&AmountUnit=Min{devSuffix}";
                        if (!phase2Routes.Contains(trendRoute) && !phase4ARoutes.Contains(trendRoute))
                            phase4BRoutes.Add(trendRoute);
                    }
                }
            }
        }

        using var projectionConcurrency = new SemaphoreSlim(6, 6);
        var phase4BTasks = phase4BRoutes.Select(async route =>
        {
            await projectionConcurrency.WaitAsync(ct);
            try
            {
                var body = await GetRouteBodyAsync(http, route, ct);
                if (body is not null)
                    Interlocked.Increment(ref warmed);
            }
            finally
            {
                projectionConcurrency.Release();
            }
        });

        await Task.WhenAll(phase4BTasks);

        sw.Stop();

        var totalRoutes = Phase1LookupRoutes.Length + phase2Routes.Count + phase3Routes.Count + phase4ARoutes.Count + phase4BRoutes.Count;
        _stats.RecordWarmup(warmed, sw.ElapsedMilliseconds);
        _logger.LogInformation(
            "In-memory cache warmup tamamlandı: {Warmed}/{Total} endpoint, {ElapsedMs} ms",
            warmed, totalRoutes, sw.ElapsedMilliseconds);

        return (warmed, totalRoutes, sw.ElapsedMilliseconds);
    }

    private async Task<string?> GetRouteBodyAsync(HttpClient http, string route, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync(route, ct);
            if (resp.IsSuccessStatusCode)
                return await resp.Content.ReadAsStringAsync(ct);

            _logger.LogWarning("Cache warmup {Route} HTTP {Status}", route, (int)resp.StatusCode);
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cache warmup xətası: {Route}", route);
            return null;
        }
    }

    private DateTimeOffset GetNextScheduledRunUtc(DateTime utcNow, out DateTime targetLocal)
    {
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(utcNow, _timeZone);
        targetLocal = new DateTime(nowLocal.Year, nowLocal.Month, nowLocal.Day, _dailyHour, _dailyMinute, 0, DateTimeKind.Unspecified);
        if (targetLocal <= nowLocal)
            targetLocal = targetLocal.AddDays(1);

        var targetUtc = TimeZoneInfo.ConvertTimeToUtc(targetLocal, _timeZone);
        return new DateTimeOffset(targetUtc, TimeSpan.Zero);
    }

    private static TimeZoneInfo ResolveTimeZone(string? configuredId)
    {
        string?[] candidates = [configuredId, "Asia/Baku", "Azerbaijan Standard Time"];
        foreach (var id in candidates)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
            }
            catch
            {
                // Try next timezone ID
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("Asia/Baku", TimeSpan.FromHours(4), "Asia/Baku", "Asia/Baku");
    }

    private readonly record struct DateRangePair(
        string DateFrom,
        string DateTo,
        string StartMonthIso,
        string EndMonthIso);

    /// <summary>
    /// Mirrors frontend getLast12CompletedMonthsRange (Azercard/src/utils/default-date-range.ts)
    /// so warmup URLs match OutputCache query keys verbatim.
    /// </summary>
    private static DateRangePair BuildLast12CompletedMonthsRange(DateTime referenceLocalDate, string? latestHint = null)
        => BuildLastNCompletedMonthsRange(12, referenceLocalDate, latestHint);

    /// <summary>
    /// Mirrors frontend getLastNCompletedMonthsRange (Azercard/src/utils/default-date-range.ts)
    /// so warmup URLs match OutputCache query keys verbatim.
    /// </summary>
    private static DateRangePair BuildLastNCompletedMonthsRange(int months, DateTime referenceLocalDate, string? latestHint = null)
    {
        int endYear;
        int endMonth;

        var match = !string.IsNullOrWhiteSpace(latestHint)
            ? YearMonthPrefixRegex().Match(latestHint.Trim())
            : Match.Empty;

        if (match.Success &&
            int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedYear) &&
            int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMonth) &&
            parsedMonth is >= 1 and <= 12)
        {
            endYear = parsedYear;
            endMonth = parsedMonth;
        }
        else
        {
            var prev = new DateTime(referenceLocalDate.Year, referenceLocalDate.Month, 1).AddMonths(-1);
            endYear = prev.Year;
            endMonth = prev.Month;
        }

        var safeMonths = Math.Max(1, months);
        var endMonthStart = new DateTime(endYear, endMonth, 1);
        var startMonth = endMonthStart.AddMonths(-(safeMonths - 1));
        var endDay = new DateTime(endYear, endMonth, DateTime.DaysInMonth(endYear, endMonth));

        return new DateRangePair(
            DateFrom: startMonth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTo: endDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StartMonthIso: startMonth.ToString("yyyy-MM-01'T'00:00:00", CultureInfo.InvariantCulture),
            EndMonthIso: endMonthStart.ToString("yyyy-MM-01'T'00:00:00", CultureInfo.InvariantCulture));
    }

    private static string[] TryExtractJsonStringArrayProperty(string json, string propName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [];

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals(propName, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Array)
                {
                    return prop.Value.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString()?.Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .Select(s => s!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
            }
            return [];
        }
        catch
        {
            return [];
        }
    }

    private static string? TryExtractJsonStringProperty(string json, string propName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            return FindStringPropertyIgnoreCase(doc.RootElement, propName);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryExtractFirstArrayElementStringProperty(string json, string propName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            var first = doc.RootElement[0];
            if (first.ValueKind != JsonValueKind.Object)
                return null;

            return FindStringPropertyIgnoreCase(first, propName);
        }
        catch
        {
            return null;
        }
    }

    private static string? FindStringPropertyIgnoreCase(JsonElement obj, string propName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(propName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }
        return null;
    }

    private static bool TryExtractDatePrefix(string? value, out string datePrefix)
    {
        datePrefix = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var match = DatePrefixRegex().Match(value.Trim());
        if (!match.Success)
            return false;

        datePrefix = match.Groups[1].Value;
        return DateTime.TryParseExact(datePrefix, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static bool TryShiftPreviousMonthIso(string? snapshotMonth, out string prevMonthIso)
    {
        prevMonthIso = string.Empty;
        if (string.IsNullOrWhiteSpace(snapshotMonth))
            return false;

        var match = YearMonthPrefixRegex().Match(snapshotMonth.Trim());
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) ||
            month is < 1 or > 12)
        {
            return false;
        }

        prevMonthIso = new DateTime(year, month, 1).AddMonths(-1).ToString("yyyy-MM-01'T'00:00:00", CultureInfo.InvariantCulture);
        return true;
    }

    private string ResolveLocalBaseUrl()
    {
        var server = _services.GetService<IServer>();
        var addresses = server?.Features.Get<IServerAddressesFeature>()?.Addresses;
        var raw = addresses?.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(raw))
            return "http://127.0.0.1:8080";

        return raw
            .Replace("://+:", "://127.0.0.1:")
            .Replace("://*:", "://127.0.0.1:")
            .Replace("://[::]:", "://127.0.0.1:")
            .Replace("://0.0.0.0:", "://127.0.0.1:");
    }

    [GeneratedRegex(@"^(\d{4})-(\d{2})")]
    private static partial Regex YearMonthPrefixRegex();

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2})")]
    private static partial Regex DatePrefixRegex();
}
