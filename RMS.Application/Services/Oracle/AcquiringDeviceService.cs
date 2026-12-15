using Microsoft.Extensions.Logging;
using RMS.Application.Caching;
using RMS.Application.Forecasting;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Entities.Oracle.AcquiringTransaction;
using RMS.Domain.Observability;
using RMS.Domain.Repositories.Oracle;
using System.Diagnostics;

public class AcquiringDeviceService : IAcquiringDeviceService
{
    private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
    private static readonly TimeSpan DataTtl = TimeSpan.FromHours(20);

    private readonly IAcquiringDeviceRepository _repo;
    private readonly IInMemoryCacheService? _cache;
    private readonly ILogger<AcquiringDeviceService>? _logger;

    public AcquiringDeviceService(
        IAcquiringDeviceRepository repo,
        IInMemoryCacheService? cache = null,
        ILogger<AcquiringDeviceService>? logger = null)
    {
        _repo = repo;
        _cache = cache;
        _logger = logger;
    }

    public Task<AcquiringFilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default)
        => _cache is null
            ? _repo.GetFilterOptionsAsync(ct)
            : _cache.GetOrCreateAsync(
                "oracle:lookup:acquiring:filter-options",
                token => _repo.GetFilterOptionsAsync(token),
                LookupTtl,
                ct);

    public Task<AcquiringDashboardResponse> GetDashboardAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        => _cache is null
            ? _repo.GetDashboardAsync(f, ct)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:acquiring:dashboard", f),
                token => _repo.GetDashboardAsync(f, token),
                DataTtl,
                ct);

    public Task<DateTime> GetLatestReportDateAsync(CancellationToken ct = default)
        => _cache is null
            ? _repo.GetLatestReportDateAsync(ct)
            : _cache.GetOrCreateAsync(
                "oracle:lookup:acquiring:latest-date",
                token => _repo.GetLatestReportDateAsync(token),
                LookupTtl,
                ct);

    public Task<AcqTrendResponse> GetTrendAsync(AcquiringTrendRequest r, CancellationToken ct = default)
        => _cache is null
            ? ComputeTrendAsync(r, ct)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:acquiring:trend", r),
                token => ComputeTrendAsync(r, token),
                DataTtl,
                ct);

    private async Task<AcqTrendResponse> ComputeTrendAsync(AcquiringTrendRequest r, CancellationToken ct = default)
    {
        var telemetry = RequestTelemetryContext.Current;
        var sqlSw = Stopwatch.StartNew();

        // Proqnoz yalnız aylıq rejimdə tətbiq olunur
        var isMonthly = string.IsNullOrWhiteSpace(r.Granularity)
            || r.Granularity.Trim().Equals("month", StringComparison.OrdinalIgnoreCase);
        if (!isMonthly)
            return await _repo.GetTrendAsync(r, ct);

        // EndDate-dən sonrakı 12 ayı proqnozlaşdır; illik artım faizi üçün 24 aylıq tarixçə lazımdır
        var endDate = r.ToDate ?? DateTime.Today;
        var historyStart = new DateTime(endDate.Year, endDate.Month, 1).AddMonths(-24);

        var needsSeparateHistory = r.FromDate is not null && r.FromDate.Value > historyStart;

        AcqTrendResponse trendResponse;
        AcqTrendResponse? historyResponse = null;

        if (needsSeparateHistory)
        {
            (trendResponse, historyResponse) = await _repo.GetTrendWithHistoryAsync(r, historyStart, endDate, ct);
        }
        else
        {
            trendResponse = await _repo.GetTrendAsync(r, ct);
            historyResponse = trendResponse;
        }
        sqlSw.Stop();

        var forecastSw = Stopwatch.StartNew();
        var historyByLabel = historyResponse?.Series
            .ToDictionary(s => s.Label, s => s.Points.Where(p => !p.IsForecast).ToList());

        foreach (var series in trendResponse.Series)
        {
            List<AcqTrendPoint>? historyPoints = null;
            historyByLabel?.TryGetValue(series.Label, out historyPoints);
            var maxActualPeriod = (historyPoints is { Count: > 0 } ? historyPoints : series.Points.Where(p => !p.IsForecast))
                .Select(p => p.Period)
                .DefaultIfEmpty(endDate)
                .Max();
            var effectiveEndDate = r.ToDate is null
                ? maxActualPeriod
                : (maxActualPeriod < endDate ? maxActualPeriod : endDate);
            AppendGrowthRateForecast(series, effectiveEndDate, historyPoints);
        }
        forecastSw.Stop();

        _logger?.LogInformation(
            "AcquiringDevice ComputeTrend tamamlandı: SeriesCount={SeriesCount}, SqlFetchMs={SqlMs}, ForecastMs={ForecastMs}, Endpoint={Endpoint}, RequestId={RequestId}",
            trendResponse.Series.Count, sqlSw.ElapsedMilliseconds, forecastSw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");

        return trendResponse;
    }

    // ── Growth-Rate Proqnoz ──────────────────────────────────────────────────────

    /// <summary>
    /// Seriyaya Growth-Rate əsaslı proqnoz nöqtələri və güvən aralığı əlavə edir.
    /// </summary>
    private static void AppendGrowthRateForecast(
        AcqTrendSeries series,
        DateTime endDate,
        List<AcqTrendPoint>? historyPoints = null)
    {
        var sourcePoints = (historyPoints is { Count: >= 2 } ? historyPoints : series.Points)
            .Where(p => !p.IsForecast)
            .ToList();
        if (sourcePoints.Count < 2) return;

        var actuals = sourcePoints
            .Select(p => (p.Period, p.Actual))
            .ToList();

        var forecasts = GrowthRateForecastEngine.Compute(actuals, endDate, horizonMonths: 12);

        foreach (var f in forecasts)
        {
            series.Points.Add(new AcqTrendPoint
            {
                Period        = f.Month,
                Actual        = 0,
                Forecast      = f.Forecast,
                ForecastLower = f.Lower,
                ForecastUpper = f.Upper,
                IsForecast    = true,
                ForecastModel = "GrowthRate"
            });
        }
    }
}