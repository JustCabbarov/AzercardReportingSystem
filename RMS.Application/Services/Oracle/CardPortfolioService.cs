using RMS.Application.Caching;
using RMS.Application.Forecasting;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Entities.Oracle.CardPortfolio.RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class CardPortfolioService : ICardPortfolioService
    {
        private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
        private static readonly TimeSpan DataTtl = TimeSpan.FromHours(20);
        private readonly ICardPortfolioRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public CardPortfolioService(ICardPortfolioRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<FilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetFilterOptionsAsync(ct)
                : _cache.GetOrCreateAsync(
                    "oracle:lookup:cards:filter-options",
                    token => _repo.GetFilterOptionsAsync(token),
                    LookupTtl,
                    ct);

        public Task<DateTime> GetLatestReportMonthAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetLatestReportMonthAsync(ct)
                : _cache.GetOrCreateAsync("oracle:lookup:cards:latest-month", token => _repo.GetLatestReportMonthAsync(token), LookupTtl, ct);

        public Task<IEnumerable<TopSchemeCardDto>> GetTopCardsAsync(CardPortfolioFilter f, string? dimension, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetTopCardsAsync(f, dimension, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cards:top-cards", f, ("Dimension", dimension)),
                    token => _repo.GetTopCardsAsync(f, dimension, token),
                    DataTtl,
                    ct);

        public Task<CrossTableResponse> GetCrossTableAsync(CrossTableRequest r, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetCrossTableAsync(r, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cards:cross-table", r),
                    token => _repo.GetCrossTableAsync(r, token),
                    DataTtl,
                    ct);

        public Task<PayChartResponse> GetPayChartAsync(PayChartRequest r, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetPayChartAsync(r, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cards:pay-chart", r),
                    token => _repo.GetPayChartAsync(r, token),
                    DataTtl,
                    ct);

        // ── TREND + GROWTH-RATE FORECAST ─────────────────────────────────────────

        public Task<TrendChartResponse> GetTrendAsync(TrendChartRequest r, CancellationToken ct = default)
            => _cache is null
                ? ComputeTrendAsync(r, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cards:trend", r),
                    token => ComputeTrendAsync(r, token),
                    DataTtl,
                    ct);

        private async Task<TrendChartResponse> ComputeTrendAsync(TrendChartRequest r, CancellationToken ct = default)
        {
            var isMonthly = string.IsNullOrWhiteSpace(r.Granularity)
                || r.Granularity.Trim().Equals("month", StringComparison.OrdinalIgnoreCase);
            if (!isMonthly)
                return await _repo.GetTrendAsync(r, ct);

            // EndDate-dən sonrakı 12 ayı proqnozlaşdır; illik artım faizi üçün 24 aylıq tarixçə lazımdır
            var endDate = r.ToMonth ?? DateTime.Today;
            var historyStart = new DateTime(endDate.Year, endDate.Month, 1).AddMonths(-24);

            var needsSeparateHistory = r.FromMonth is not null && r.FromMonth.Value > historyStart;

            TrendChartResponse response;
            TrendChartResponse? historyResponse = null;

            if (needsSeparateHistory)
            {
                var responseTask = _repo.GetTrendAsync(r, ct);
                var historyTask = _repo.GetTrendAsync(new TrendChartRequest
                {
                    FromMonth         = historyStart,
                    ToMonth           = endDate,
                    BankNames         = r.BankNames,
                    RegionNames       = r.RegionNames,
                    PaymentSchemes    = r.PaymentSchemes,
                    ProductTypes      = r.ProductTypes,
                    ContactlessStatus   = r.ContactlessStatus,
                    ExpStatus           = r.ExpStatus,
                    ContactlessStatuses = r.ContactlessStatuses,
                    ExpStatuses         = r.ExpStatuses,
                    Status3Ds         = r.Status3Ds,
                    BaseCurrencies    = r.BaseCurrencies,
                    CardProductNames  = r.CardProductNames,
                    Dimension         = r.Dimension,
                    DimValues         = r.DimValues,
                    Granularity       = "month"
                }, ct);

                await Task.WhenAll(responseTask, historyTask);
                response = await responseTask;
                historyResponse = await historyTask;
            }
            else
            {
                response = await _repo.GetTrendAsync(r, ct);
                historyResponse = response;
            }

            var historyByLabel = historyResponse?.Series
                .ToDictionary(s => s.Label, s => s.Points.Where(p => !p.IsForecast).ToList());

            foreach (var series in response.Series)
            {
                List<TrendPoint>? historyPoints = null;
                historyByLabel?.TryGetValue(series.Label, out historyPoints);
                var maxActual = (historyPoints is { Count: > 0 } ? historyPoints : series.Points.Where(p => !p.IsForecast))
                    .Select(p => p.Period)
                    .DefaultIfEmpty(endDate)
                    .Max();
                var effectiveEndDate = r.ToMonth is null
                    ? maxActual
                    : (maxActual < endDate ? maxActual : endDate);
                AppendGrowthRateForecast(series, effectiveEndDate, historyPoints);
            }

            return response;
        }

        /// <summary>
        /// Kart portfoliosu trend seriyasına Growth-Rate əsaslı proqnoz nöqtələri əlavə edir.
        /// </summary>
        private static void AppendGrowthRateForecast(
            TrendSeries series,
            DateTime endDate,
            List<TrendPoint>? historyPoints = null)
        {
            // Yalnız real nöqtələri götür
            var sourcePoints = (historyPoints is { Count: >= 2 } ? historyPoints : series.Points)
                .Where(p => !p.IsForecast)
                .ToList();
            if (sourcePoints.Count < 2) return;

            var actuals = sourcePoints
                .Select(p => (p.Period, (decimal)p.Count))
                .ToList();

            var forecasts = GrowthRateForecastEngine.Compute(actuals, endDate, horizonMonths: 12);

            foreach (var f in forecasts)
            {
                series.Points.Add(new TrendPoint
                {
                    Period             = f.Month,
                    Count              = 0,
                    IsForecast         = true,
                    Forecast           = f.Forecast,
                    ForecastGrowthRate = f.GrowthRate
                });
            }
        }

        // ── DİGƏR METODLAR ───────────────────────────────────────────────────────

        public Task<XyChartResponse> GetXyChartAsync(XyChartRequest r, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetXyChartAsync(r, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cards:xy-chart", r),
                    token => _repo.GetXyChartAsync(r, token),
                    DataTtl,
                    ct);
    }
}