using Microsoft.Extensions.Logging;
using RMS.Application.Caching;
using RMS.Application.Forecasting;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Entities.Oracle.CardTransaction;
using RMS.Domain.Observability;
using RMS.Domain.Repositories.Oracle;
using System.Diagnostics;

namespace RMS.Application.Services.Oracle
{
    public class CardDashboardService : ICardDashboardService
    {
        private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
        private static readonly TimeSpan DataTtl = TimeSpan.FromHours(20);

        private readonly ICardDashboardRepository _repo;
        private readonly ILogger<CardDashboardService> _logger;
        private readonly IInMemoryCacheService? _cache;

        public CardDashboardService(
            ICardDashboardRepository repo,
            ILogger<CardDashboardService> logger,
            IInMemoryCacheService? cache = null)
        {
            _repo   = repo;
            _logger = logger;
            _cache  = cache;
        }

        // ── KPI ──────────────────────────────────────────────────────────────────

        public Task<KpiSummaryResponse> GetKpiAsync(DashboardFilterRequest filter, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetKpiSummaryAsync(filter, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:carddash:kpi", filter),
                    token => _repo.GetKpiSummaryAsync(filter, token),
                    DataTtl,
                    ct);

        // ── TREND + GROWTH-RATE FORECAST ─────────────────────────────────────────

        public Task<List<TrendPoint>> GetTrendWithForecastAsync(DashboardFilterRequest filter, CancellationToken ct = default)
            => _cache is null
                ? ComputeTrendWithForecastAsync(filter, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:carddash:trend", filter),
                    token => ComputeTrendWithForecastAsync(filter, token),
                    DataTtl,
                    ct);

        private async Task<List<TrendPoint>> ComputeTrendWithForecastAsync(DashboardFilterRequest filter, CancellationToken ct = default)
        {
            var telemetry = RequestTelemetryContext.Current;
            var sqlSw = Stopwatch.StartNew();
            var endDate = filter.DateTo ?? DateTime.Today;
            var historyStart = new DateTime(endDate.Year, endDate.Month, 1).AddMonths(-24);
            var historyEndMonth = new DateTime(endDate.Year, endDate.Month, 1);

            var needsSeparateHistory =
                filter.DateGrouping == DateGrouping.Monthly &&
                ((filter.DateFrom is null && filter.DateTo is null) ||
                 (filter.DateFrom is not null && filter.DateFrom.Value > historyStart));

            List<TrendPoint> trend;
            List<TrendPoint> historyTrend;

            if (needsSeparateHistory && filter.DateFrom is null && filter.DateTo is null)
            {
                trend = await _repo.GetTrendAsync(filter, ct);
                historyTrend = trend
                    .Where(t => !t.IsForecast && t.PeriodDate >= historyStart && t.PeriodDate <= historyEndMonth)
                    .ToList();
            }
            else if (needsSeparateHistory && filter.DateFrom is not null &&
                     (filter.DateTo is null || filter.DateFrom.Value.Date <= filter.DateTo.Value.Date))
            {
                var reqStart = new DateTime(filter.DateFrom.Value.Year, filter.DateFrom.Value.Month, 1);
                var unionPoints = await _repo.GetTrendAsync(new DashboardFilterRequest
                {
                    DateFrom         = historyStart,
                    DateTo           = filter.DateTo,
                    DateGrouping     = filter.DateGrouping,
                    RoundTo          = filter.RoundTo,
                    TargetBankName   = filter.TargetBankName,
                    TransGroup       = filter.TransGroup,
                    CardTypeCategory = filter.CardTypeCategory,
                    PaymentSystem    = filter.PaymentSystem,
                    PaymentType      = filter.PaymentType,
                    OperationType    = filter.OperationType,
                    TokenStatus      = filter.TokenStatus,
                    IsContactless    = filter.IsContactless
                }, ct);

                historyTrend = unionPoints
                    .Where(t => !t.IsForecast && t.PeriodDate >= historyStart && t.PeriodDate <= historyEndMonth)
                    .ToList();

                trend = unionPoints
                    .Where(t => t.PeriodDate >= reqStart)
                    .ToList();

                // Reset window LAG fields on the first sliced point to match the standalone range query
                if (trend.Count > 0)
                {
                    trend[0].PrevAmount = null;
                    trend[0].PrevTxCount = null;
                    trend[0].AmountChangePct = null;
                    trend[0].TxChangePct = null;
                }
            }
            else if (needsSeparateHistory)
            {
                // Inverted DateFrom > DateTo fallback
                var trendTask = _repo.GetTrendAsync(filter, ct);
                var historyTask = _repo.GetTrendAsync(new DashboardFilterRequest
                {
                    DateFrom         = historyStart,
                    DateTo           = endDate,
                    DateGrouping     = filter.DateGrouping,
                    RoundTo          = filter.RoundTo,
                    TargetBankName   = filter.TargetBankName,
                    TransGroup       = filter.TransGroup,
                    CardTypeCategory = filter.CardTypeCategory,
                    PaymentSystem    = filter.PaymentSystem,
                    PaymentType      = filter.PaymentType,
                    OperationType    = filter.OperationType,
                    TokenStatus      = filter.TokenStatus,
                    IsContactless    = filter.IsContactless
                }, ct);

                await Task.WhenAll(trendTask, historyTask);
                trend = await trendTask;
                historyTrend = await historyTask;
            }
            else
            {
                trend = await _repo.GetTrendAsync(filter, ct);
                historyTrend = trend;
            }
            sqlSw.Stop();

            // 2. Proqnoz yalnız aylıq rejimdə və ən azı 2 nöqtə varsa hesablanır
            if (filter.DateGrouping != DateGrouping.Monthly || trend.Count < 2)
            {
                _logger.LogInformation(
                    "GrowthRate forecast atlandı: DateGrouping={G}, TrendCount={C}, SqlFetchMs={SqlMs}, Endpoint={Endpoint}, RequestId={RequestId}",
                    filter.DateGrouping, trend.Count, sqlSw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");
                return trend;
            }

            var forecastSw = Stopwatch.StartNew();

            var realHistory = historyTrend.Where(t => !t.IsForecast).ToList();
            if (realHistory.Count < 2)
                realHistory = trend.Where(t => !t.IsForecast).ToList();

            var maxActualDate = realHistory
                .Select(t => t.PeriodDate)
                .DefaultIfEmpty(endDate)
                .Max();
            var effectiveEndDate = filter.DateTo is null
                ? maxActualDate
                : (maxActualDate < endDate ? maxActualDate : endDate);

            // 3. Əvvəlki ilin artım faizinə əsasən həm Dövriyyə, həm Əməliyyat sayı üçün proqnoz hesabla
            var amountActuals = realHistory
                .Select(t => (t.PeriodDate, t.TotalAmount))
                .ToList();
            var countActuals = realHistory
                .Select(t => (t.PeriodDate, (decimal)t.TotalTxCount))
                .ToList();

            var amountForecasts = GrowthRateForecastEngine.Compute(amountActuals, effectiveEndDate, horizonMonths: 12);
            var countForecastByMonth = GrowthRateForecastEngine
                .Compute(countActuals, effectiveEndDate, horizonMonths: 12)
                .ToDictionary(c => c.Month);

            // 4. Forecast nöqtələrini trend siyahısına əlavə et
            foreach (var f in amountForecasts)
            {
                countForecastByMonth.TryGetValue(f.Month, out var txForecast);
                trend.Add(new TrendPoint
                {
                    PeriodDate          = f.Month,
                    PeriodLabel         = f.Month.ToString("MM/yyyy"),
                    IsForecast          = true,

                    // Proqnoz dəyərləri + güvən aralığı
                    ForecastAmount      = f.Forecast,
                    ForecastAmountLow   = f.Lower,
                    ForecastAmountHigh  = f.Upper,
                    ForecastTxCount     = txForecast is null ? 0m : Math.Round(txForecast.Forecast, 0),
                    ForecastTxCountLow  = txForecast is null ? 0m : Math.Round(txForecast.Lower, 0),
                    ForecastTxCountHigh = txForecast is null ? 0m : Math.Round(txForecast.Upper, 0),

                    // Real dəyərlər yoxdur (gələcək)
                    TotalAmount         = 0,
                    TotalTxCount        = 0,
                });
            }

            forecastSw.Stop();
            _logger.LogInformation(
                "GrowthRate forecast əlavə edildi: EndDate={D}, ForecastCount={C}, SqlFetchMs={SqlMs}, ForecastMs={ForecastMs}, Endpoint={Endpoint}, RequestId={RequestId}",
                effectiveEndDate, amountForecasts.Count, sqlSw.ElapsedMilliseconds, forecastSw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");

            return trend;
        }

        // ── BREAKDOWN ────────────────────────────────────────────────────────────

        public Task<BreakdownResponse> GetBreakdownAsync(
            DashboardFilterRequest filter, BreakdownType type, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetBreakdownAsync(filter, type, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:carddash:breakdown", filter, ("Type", type)),
                    token => _repo.GetBreakdownAsync(filter, type, token),
                    DataTtl,
                    ct);

        // ── FULL DASHBOARD (6 paralel sorğu) ─────────────────────────────────────

        public Task<DashboardResponse> GetFullDashboardAsync(DashboardFilterRequest filter, CancellationToken ct = default)
            => _cache is null
                ? ComputeFullDashboardAsync(filter, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:carddash:dashboard", filter),
                    token => ComputeFullDashboardAsync(filter, token),
                    DataTtl,
                    ct);

        private async Task<DashboardResponse> ComputeFullDashboardAsync(DashboardFilterRequest filter, CancellationToken ct = default)
        {
            var telemetry = RequestTelemetryContext.Current;
            var sw = Stopwatch.StartNew();

            var kpiTask   = GetKpiAsync(filter, ct);
            var trendTask = GetTrendWithForecastAsync(filter, ct);
            var prodTask  = GetBreakdownAsync(filter, BreakdownType.ProductType, ct);
            var psTask    = GetBreakdownAsync(filter, BreakdownType.PaymentSystem, ct);
            var ptTask    = GetBreakdownAsync(filter, BreakdownType.PaymentType, ct);
            var cnTask    = GetBreakdownAsync(filter, BreakdownType.CashNonCash, ct);

            await Task.WhenAll(kpiTask, trendTask, prodTask, psTask, ptTask, cnTask);
            sw.Stop();

            _logger.LogInformation(
                "CardDashboard ComputeFullDashboard tamamlandı: TotalMs={TotalMs}, Endpoint={Endpoint}, RequestId={RequestId}",
                sw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");

            return new DashboardResponse
            {
                Kpi              = await kpiTask,
                Trend            = await trendTask,
                ProductBreakdown = await prodTask,
                PaymentSystem    = await psTask,
                PaymentType      = await ptTask,
                CashNonCash      = await cnTask,
            };
        }

        // ── FILTER LOOKUPS ───────────────────────────────────────────────────────

        public Task<FilterLookupResponse> GetFilterLookupsAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetFilterLookupsAsync(ct)
                : _cache.GetOrCreateAsync(
                    "oracle:lookup:carddash:filters",
                    token => _repo.GetFilterLookupsAsync(token),
                    LookupTtl,
                    ct);
    }
}
