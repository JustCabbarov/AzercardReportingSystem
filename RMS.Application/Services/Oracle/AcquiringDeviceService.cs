using RMS.Application.Caching;
using RMS.Application.Forecasting;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Entities.Oracle.AcquiringTransaction;
using RMS.Domain.Repositories.Oracle;

public class AcquiringDeviceService : IAcquiringDeviceService
{
    private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
    private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);

    private readonly IAcquiringDeviceRepository _repo;
    private readonly IInMemoryCacheService? _cache;

    public AcquiringDeviceService(IAcquiringDeviceRepository repo, IInMemoryCacheService? cache = null)
    {
        _repo = repo;
        _cache = cache;
    }

    public Task<AcquiringFilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default)
        => _cache is null
            ? _repo.GetFilterOptionsAsync(ct)
            : _cache.GetOrCreateAsync(
                "oracle:lookup:acquiring:filter-options",
                token => _repo.GetFilterOptionsAsync(token),
                LookupTtl,
                ct);

    public Task<AcquiringDashboardResponse> GetDashboardAsync(AcquiringDeviceFilter f)
        => _cache is null
            ? _repo.GetDashboardAsync(f)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:acquiring:dashboard", f),
                _ => _repo.GetDashboardAsync(f),
                DataTtl);

    public Task<DateTime> GetLatestReportDateAsync()
        => _cache is null
            ? _repo.GetLatestReportDateAsync()
            : _cache.GetOrCreateAsync(
                "oracle:lookup:acquiring:latest-date",
                _ => _repo.GetLatestReportDateAsync(),
                LookupTtl);

    public Task<AcqTrendResponse> GetTrendAsync(AcquiringTrendRequest r)
        => _cache is null
            ? ComputeTrendAsync(r)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:acquiring:trend", r),
                _ => ComputeTrendAsync(r),
                DataTtl);

    private async Task<AcqTrendResponse> ComputeTrendAsync(AcquiringTrendRequest r)
    {
        // Proqnoz yalnız aylıq rejimdə tətbiq olunur
        var isMonthly = string.IsNullOrWhiteSpace(r.Granularity)
            || r.Granularity.Trim().Equals("month", StringComparison.OrdinalIgnoreCase);
        if (!isMonthly)
            return await _repo.GetTrendAsync(r);

        // EndDate-dən sonrakı 12 ayı proqnozlaşdır; illik artım faizi üçün 24 aylıq tarixçə lazımdır
        var endDate = r.ToDate ?? DateTime.Today;
        var historyStart = new DateTime(endDate.Year, endDate.Month, 1).AddMonths(-24);

        var needsSeparateHistory =
            (r.FromDate is null && r.ToDate is null) ||
            (r.FromDate is not null && r.FromDate.Value > historyStart);

        AcqTrendResponse trendResponse;
        AcqTrendResponse? historyResponse = null;

        if (needsSeparateHistory)
        {
            var historyRequest = new AcquiringTrendRequest
            {
                FromDate             = historyStart,
                ToDate               = endDate,
                Category             = r.Category,
                AmountUnit           = r.AmountUnit,
                AcquiringDeviceTypes = r.AcquiringDeviceTypes,
                TransGroups          = r.TransGroups,
                OperationTypes       = r.OperationTypes,
                TokenStatuses        = r.TokenStatuses,
                Mccs                 = r.Mccs,
                AcquiringCategories  = r.AcquiringCategories,
                TargetBankNames      = r.TargetBankNames,
                SourceBankNames      = r.SourceBankNames,
                TargetCities         = r.TargetCities,
                PaymentSystems       = r.PaymentSystems,
                ContactlessStatuses  = r.ContactlessStatuses,
                Dimension            = r.Dimension,
                DimValues            = r.DimValues,
                Granularity          = "month"
            };

            var trendTask = _repo.GetTrendAsync(r);
            var historyTask = _repo.GetTrendAsync(historyRequest);
            await Task.WhenAll(trendTask, historyTask);
            trendResponse = await trendTask;
            historyResponse = await historyTask;
        }
        else
        {
            trendResponse = await _repo.GetTrendAsync(r);
            historyResponse = trendResponse;
        }

        var historyByLabel = historyResponse?.Series
            .ToDictionary(s => s.Label, s => s.Points.Where(p => !p.IsForecast).ToList());

        foreach (var series in trendResponse.Series)
        {
            List<AcqTrendPoint>? historyPoints = null;
            historyByLabel?.TryGetValue(series.Label, out historyPoints);
            AppendGrowthRateForecast(series, endDate, historyPoints);
        }

        return trendResponse;
    }

    // ── Growth-Rate Proqnoz ──────────────────────────────────────────────────────

    /// <summary>
    /// Seriyaya Growth-Rate əsaslı proqnoz nöqtələri əlavə edir.
    /// GrowthRate(M) = actual(M, prev_year) / actual(M-1, prev_year)
    /// Forecast(M)   = Forecast_or_Actual(M-1) × GrowthRate(M)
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
                IsForecast    = true,
                ForecastModel = "GrowthRate"
            });
        }
    }
}