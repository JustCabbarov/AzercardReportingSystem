using RMS.Application.Caching;
using RMS.Application.Forecasting;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Entities.Oracle.DeviceModel;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class DevicesService : IDevicesService
    {
        private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
        private static readonly TimeSpan DataTtl = TimeSpan.FromHours(20);
        private readonly IDevicesRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public DevicesService(IDevicesRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<DeviceAllFilters> GetAllFiltersAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetAllFiltersAsync(ct)
                : _cache.GetOrCreateAsync(
                    "oracle:lookup:devices:filters:all",
                    token => _repo.GetAllFiltersAsync(token),
                    LookupTtl,
                    ct);

        public async Task<IEnumerable<FilterValue>> GetFiltersAsync(string dimension, CancellationToken ct = default)
        {
            if (_cache is null)
                return await _repo.GetFiltersAsync(dimension, ct);

            var key = $"oracle:lookup:devices:filters:{dimension.ToLowerInvariant()}";
            return await _cache.GetOrCreateAsync(
                key,
                async token => (await _repo.GetFiltersAsync(dimension, token)).ToList(),
                LookupTtl,
                ct);
        }

        public Task<IEnumerable<SummaryItem>> GetSummaryAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default)
        {
            if (_cache is null)
                return _repo.GetSummaryAsync(dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, ct);

            var key = CacheKeyBuilder.Build("oracle:data:devices:summary", null,
                ("From", dateFrom), ("To", dateTo),
                ("Banks", bankNames), ("Regions", regionNames), ("Mccs", mccNames), ("Retail", retailCategories));
            return _cache.GetOrCreateAsync(key,
                async token => (IEnumerable<SummaryItem>)(await _repo.GetSummaryAsync(dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, token)).ToList(),
                DataTtl,
                ct);
        }

        public Task<IEnumerable<ShareItem>> GetShareAsync(
            DateTime? dateFrom, DateTime? dateTo,
            string? dimension,
            List<string>? bankNames,
            List<string>? regionNames,
            List<string>? mccNames,
            List<string>? retailCategories,
            CancellationToken ct = default)
        {
            if (_cache is null)
                return _repo.GetShareAsync(dateFrom, dateTo, dimension!, bankNames, regionNames, mccNames, retailCategories, ct);

            var key = CacheKeyBuilder.Build("oracle:data:devices:share", null,
                ("From", dateFrom), ("To", dateTo), ("Dim", dimension),
                ("Banks", bankNames), ("Regions", regionNames), ("Mccs", mccNames), ("Retail", retailCategories));
            return _cache.GetOrCreateAsync(key,
                async token => (IEnumerable<ShareItem>)(await _repo.GetShareAsync(dateFrom, dateTo, dimension!, bankNames, regionNames, mccNames, retailCategories, token)).ToList(),
                DataTtl,
                ct);
        }

        public Task<IEnumerable<MomItem>> GetMomComparisonAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default)
        {
            if (_cache is null)
                return _repo.GetMomComparisonAsync(dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, ct);

            var key = CacheKeyBuilder.Build("oracle:data:devices:mom", null,
                ("From", dateFrom), ("To", dateTo),
                ("Banks", bankNames), ("Regions", regionNames), ("Mccs", mccNames), ("Retail", retailCategories));
            return _cache.GetOrCreateAsync(key,
                async token => (IEnumerable<MomItem>)(await _repo.GetMomComparisonAsync(dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, token)).ToList(),
                DataTtl,
                ct);
        }

        // ── TREND + GROWTH-RATE FORECAST ─────────────────────────────────────────

        public Task<DeviceTrendResponse> GetTrendAsync(DeviceTrendRequest r, CancellationToken ct = default)
            => _cache is null
                ? ComputeTrendAsync(r, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:devices:trend", r),
                    token => ComputeTrendAsync(r, token),
                    DataTtl,
                    ct);

        private async Task<DeviceTrendResponse> ComputeTrendAsync(DeviceTrendRequest r, CancellationToken ct = default)
        {
            // EndDate-dən sonrakı 12 ayı proqnozlaşdır; illik artım faizi üçün 24 aylıq tarixçə lazımdır
            var endDate = r.DateTo ?? DateTime.Today;
            var historyStart = new DateTime(endDate.Year, endDate.Month, 1).AddMonths(-24);

            DeviceTrendResponse response;
            DeviceTrendResponse? historyResponse = null;

            if (r.DateFrom is not null && r.DateFrom.Value > historyStart)
            {
                var reqStartMonth = new DateTime(r.DateFrom.Value.Year, r.DateFrom.Value.Month, 1);
                var reqEndMonth = new DateTime(endDate.Year, endDate.Month, 1);

                if (reqStartMonth <= reqEndMonth)
                {
                    var unionResponse = await _repo.GetTrendAsync(new DeviceTrendRequest
                    {
                        DateFrom         = historyStart,
                        DateTo           = r.DateTo,
                        Dimension        = r.Dimension,
                        DimensionValues  = r.DimensionValues,
                        BankNames        = r.BankNames,
                        RegionNames      = r.RegionNames,
                        MccNames         = r.MccNames,
                        RetailCategories = r.RetailCategories
                    }, ct);

                    historyResponse = unionResponse;
                    response = new DeviceTrendResponse
                    {
                        Series = unionResponse.Series
                            .Select(s => new DeviceTrendSeries
                            {
                                Label  = s.Label,
                                Points = s.Points
                                    .Where(p => p.Period >= reqStartMonth && p.Period <= reqEndMonth)
                                    .ToList()
                            })
                            .Where(s => s.Points.Count > 0)
                            .ToList()
                    };
                }
                else
                {
                    var responseTask = _repo.GetTrendAsync(r, ct);
                    var historyTask = _repo.GetTrendAsync(new DeviceTrendRequest
                    {
                        DateFrom         = historyStart,
                        DateTo           = endDate,
                        Dimension        = r.Dimension,
                        DimensionValues  = r.DimensionValues,
                        BankNames        = r.BankNames,
                        RegionNames      = r.RegionNames,
                        MccNames         = r.MccNames,
                        RetailCategories = r.RetailCategories
                    }, ct);

                    await Task.WhenAll(responseTask, historyTask);
                    response = await responseTask;
                    historyResponse = await historyTask;
                }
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
                List<DeviceTrendPoint>? historyPoints = null;
                historyByLabel?.TryGetValue(series.Label, out historyPoints);
                var maxActual = (historyPoints is { Count: > 0 } ? historyPoints : series.Points.Where(p => !p.IsForecast))
                    .Select(p => p.Period)
                    .DefaultIfEmpty(endDate)
                    .Max();
                var effectiveEndDate = r.DateTo is null
                    ? maxActual
                    : (maxActual < endDate ? maxActual : endDate);
                AppendGrowthRateForecast(series, effectiveEndDate, historyPoints);
            }

            return response;
        }

        /// <summary>
        /// Terminal aktivliyi trend seriyasına Growth-Rate əsaslı proqnoz nöqtələri əlavə edir.
        /// </summary>
        private static void AppendGrowthRateForecast(
            DeviceTrendSeries series,
            DateTime endDate,
            List<DeviceTrendPoint>? historyPoints = null)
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
                series.Points.Add(new DeviceTrendPoint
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

        public Task<IEnumerable<XyItem>> GetXyAnalysisAsync(
            DateTime? dateFrom, DateTime? dateTo,
            string xDimension, string yDimension,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default)
        {
            if (_cache is null)
                return _repo.GetXyAnalysisAsync(dateFrom, dateTo, xDimension, yDimension, bankNames, regionNames, mccNames, retailCategories, ct);

            var key = CacheKeyBuilder.Build("oracle:data:devices:xy", null,
                ("From", dateFrom), ("To", dateTo), ("X", xDimension), ("Y", yDimension),
                ("Banks", bankNames), ("Regions", regionNames), ("Mccs", mccNames), ("Retail", retailCategories));
            return _cache.GetOrCreateAsync(key,
                async token => (IEnumerable<XyItem>)(await _repo.GetXyAnalysisAsync(dateFrom, dateTo, xDimension, yDimension, bankNames, regionNames, mccNames, retailCategories, token)).ToList(),
                DataTtl,
                ct);
        }

        public Task<DateTime> GetLatestReportMonthAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetLatestReportMonthAsync(ct)
                : _cache.GetOrCreateAsync("oracle:lookup:devices:latest-month", token => _repo.GetLatestReportMonthAsync(token), LookupTtl, ct);

        public Task<object> GetTotalDevicesAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default)
        {
            if (_cache is null)
                return _repo.GetTotalDevicesAsync(dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, ct);

            var key = CacheKeyBuilder.Build("oracle:data:devices:total", null,
                ("From", dateFrom), ("To", dateTo),
                ("Banks", bankNames), ("Regions", regionNames), ("Mccs", mccNames), ("Retail", retailCategories));
            return _cache.GetOrCreateAsync(key,
                token => _repo.GetTotalDevicesAsync(dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, token),
                DataTtl,
                ct);
        }
    }
}