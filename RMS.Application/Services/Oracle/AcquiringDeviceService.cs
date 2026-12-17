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
    private readonly IAzMapService? _azMapService;
    private readonly IInMemoryCacheService? _cache;
    private readonly ILogger<AcquiringDeviceService>? _logger;

    public AcquiringDeviceService(
        IAcquiringDeviceRepository repo,
        IInMemoryCacheService? cache = null,
        ILogger<AcquiringDeviceService>? logger = null,
        IAzMapService? azMapService = null)
    {
        _repo = repo;
        _azMapService = azMapService;
        _cache = cache;
        _logger = logger;
    }

    public Task<AcquiringFilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default)
        => _cache is null
            ? ComputeFilterOptionsAsync(ct)
            : _cache.GetOrCreateAsync(
                "oracle:lookup:acquiring:filter-options",
                ComputeFilterOptionsAsync,
                LookupTtl,
                ct);

    private async Task<AcquiringFilterOptionsResponse> ComputeFilterOptionsAsync(CancellationToken ct)
    {
        var repoTask = _repo.GetFilterOptionsAsync(ct);
        var citiesTask = _azMapService is not null
            ? _azMapService.GetDistinctCitiesAsync(ct)
            : Task.FromResult<IEnumerable<string>>(Array.Empty<string>());

        await Task.WhenAll(repoTask, citiesTask);

        var repoOptions = await repoTask;
        var azCities = (await citiesTask).ToList();

        return new AcquiringFilterOptionsResponse
        {
            AcquiringDeviceTypes = repoOptions.AcquiringDeviceTypes,
            TransGroups = repoOptions.TransGroups,
            OperationTypes = repoOptions.OperationTypes,
            TokenStatuses = repoOptions.TokenStatuses,
            Mccs = repoOptions.Mccs,
            AcquiringCategories = repoOptions.AcquiringCategories,
            TargetBanks = repoOptions.TargetBanks,
            SourceBanks = repoOptions.SourceBanks,
            TargetCities = azCities.Count > 0 ? azCities : repoOptions.TargetCities,
            PaymentSystems = repoOptions.PaymentSystems,
            ContactlessStatuses = repoOptions.ContactlessStatuses,
            MinDate = repoOptions.MinDate,
            MaxDate = repoOptions.MaxDate,
        };
    }

    public Task<AcquiringDashboardResponse> GetDashboardAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        => _cache is null
            ? _repo.GetDashboardAsync(f, ct)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:acquiring:dashboard", f),
                token => BuildDashboardAsync(f, token),
                DataTtl,
                ct);

    private async Task<AcquiringDashboardResponse> BuildDashboardAsync(AcquiringDeviceFilter f, CancellationToken ct)
    {
        var mainRawFilter = CloneDimensionOnlyFilter(f, includeDeviceTypes: true);
        var hasDeviceFilter = mainRawFilter.AcquiringDeviceTypes is { Count: > 0 };

        var mainTask = GetDashboardRawCachedAsync(mainRawFilter, ct);
        Task<List<AcquiringDashboardRawRow>>? allDevicesTask = null;

        if (hasDeviceFilter)
        {
            var allDevicesFilter = CloneDimensionOnlyFilter(f, includeDeviceTypes: false);
            var allDashKey = CacheKeyBuilder.Build("oracle:raw:acquiring:dashboard", allDevicesFilter);
            if (_cache is not null &&
                _cache.TryGet<List<AcquiringDashboardRawRow>>(allDashKey, out var cachedAllDash) &&
                cachedAllDash is not null)
            {
                allDevicesTask = Task.FromResult(cachedAllDash);
            }
            else
            {
                allDevicesTask = GetDeviceSummaryRawCachedAsync(allDevicesFilter, ct);
            }
            await Task.WhenAll(mainTask, allDevicesTask);
        }

        var rows = await mainTask;
        var allDeviceRows = allDevicesTask is not null ? await allDevicesTask : rows;

        var divisor = IsCountCategory(f.Category) ? 1m : GetDivisor(f.AmountUnit);
        var unitDivisor = GetDivisor(f.AmountUnit);

        var deviceSummary = allDeviceRows
            .Where(r => r.Group_Key == "device")
            .Select(r => new DeviceSummaryRow
            {
                DeviceType = r.Label ?? "",
                Volume = Math.Round(r.Local_Amount / unitDivisor, 2),
                Count = r.Tx_Count,
                AvgAmount = Math.Round(r.Tx_Count == 0 ? 0m : r.Local_Amount / r.Tx_Count, 2),
            })
            .OrderByDescending(x => x.Volume)
            .ToList();

        List<(string Label, decimal Val, long Cnt)> BuildBucket(string key, bool skipNullLabel = false)
            => rows
                .Where(r => r.Group_Key == key && (!skipNullLabel || !string.IsNullOrWhiteSpace(r.Label)))
                .Select(r => (
                    Label: r.Label ?? "",
                    Val: ComputeMetricValue(r.Local_Amount, r.Tx_Count, f.Category, divisor),
                    Cnt: r.Tx_Count))
                .OrderByDescending(x => x.Val)
                .ToList();

        var pieBucket = BuildBucket("device");
        var pieTotal = pieBucket.Sum(x => x.Val);
        var pieChart = pieBucket.Select(x => new AcqPieItem
        {
            Label = x.Label,
            Value = x.Val,
            Count = x.Cnt,
            Percent = pieTotal == 0m ? 0d : Math.Round((double)(x.Val * 100m / pieTotal), 2),
        }).ToList();

        var transBucket = BuildBucket("trans");
        var transTotal = transBucket.Sum(x => x.Val);
        var transGroupChart = transBucket.Select(x => new TransGroupItem
        {
            TransGroup = x.Label,
            Value = x.Val,
            Count = x.Cnt,
            Percent = transTotal == 0m ? 0d : Math.Round((double)(x.Val * 100m / transTotal), 2),
        }).ToList();

        var payBucket = BuildBucket("pay_sys");
        var payTotal = payBucket.Sum(x => x.Val);
        var paymentSysChart = payBucket.Select(x => new PaymentSystemItem
        {
            PaymentSystem = x.Label,
            Value = x.Val,
            Count = x.Cnt,
            Percent = payTotal == 0m ? 0d : Math.Round((double)(x.Val * 100m / payTotal), 2),
        }).ToList();

        var srcBucket = BuildBucket("src_bank", skipNullLabel: true);
        var srcTotal = srcBucket.Sum(x => x.Val);
        var sourceBankChart = srcBucket.Take(20).Select(x => new BankItem
        {
            BankName = x.Label,
            Value = x.Val,
            Count = x.Cnt,
            Percent = srcTotal == 0m ? 0d : Math.Round((double)(x.Val * 100m / srcTotal), 2),
        }).ToList();

        var tgtBucket = BuildBucket("tgt_bank", skipNullLabel: true);
        var tgtTotal = tgtBucket.Sum(x => x.Val);
        var targetBankChart = tgtBucket.Take(20).Select(x => new BankItem
        {
            BankName = x.Label,
            Value = x.Val,
            Count = x.Cnt,
            Percent = tgtTotal == 0m ? 0d : Math.Round((double)(x.Val * 100m / tgtTotal), 2),
        }).ToList();

        return new AcquiringDashboardResponse
        {
            DeviceSummary = deviceSummary,
            PieChart = pieChart,
            TransGroupChart = transGroupChart,
            PaymentSysChart = paymentSysChart,
            SourceBankChart = sourceBankChart,
            TargetBankChart = targetBankChart,
        };
    }

    private Task<List<AcquiringDashboardRawRow>> GetDashboardRawCachedAsync(AcquiringDeviceFilter rawFilter, CancellationToken ct)
        => _cache is null
            ? _repo.GetDashboardRawRowsAsync(rawFilter, ct)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:raw:acquiring:dashboard", rawFilter),
                token => _repo.GetDashboardRawRowsAsync(rawFilter, token),
                DataTtl,
                ct);

    private Task<List<AcquiringDashboardRawRow>> GetDeviceSummaryRawCachedAsync(AcquiringDeviceFilter rawFilter, CancellationToken ct)
        => _cache is null
            ? _repo.GetDeviceSummaryRawAsync(rawFilter, ct)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:raw:acquiring:device-summary", rawFilter),
                token => _repo.GetDeviceSummaryRawAsync(rawFilter, token),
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

        var gran = r.Granularity?.Trim() ?? string.Empty;
        var isMonthly = string.IsNullOrEmpty(gran) || gran.Equals("month", StringComparison.OrdinalIgnoreCase);
        var isQuarter = gran.Equals("quarter", StringComparison.OrdinalIgnoreCase);
        var isYear = gran.Equals("year", StringComparison.OrdinalIgnoreCase);

        if (!isMonthly && !isQuarter && !isYear)
            return await _repo.GetTrendAsync(r, ct);

        var isWholeMonthAligned = IsWholeMonthStart(r.FromDate) && IsWholeMonthEnd(r.ToDate);
        var endDate = (r.ToDate ?? DateTime.Today).Date;
        var historyStart = new DateTime(endDate.Year, endDate.Month, 1).AddMonths(-24);

        if (_cache is not null && isWholeMonthAligned)
        {
            DateTime? effectiveFrom;
            if (!isMonthly)
            {
                if (r.FromDate is not null && r.ToDate is not null && r.FromDate.Value.Date > historyStart)
                {
                    var warm24mKey = BuildMonthlyTrendRawKey(r, historyStart, r.ToDate.Value.Date);
                    if (_cache.TryGet<List<AcquiringMonthlyTrendRawRow>>(warm24mKey, out var warm24mRows) && warm24mRows is not null)
                    {
                        sqlSw.Stop();
                        var reqFromM = new DateTime(r.FromDate.Value.Year, r.FromDate.Value.Month, 1);
                        var reqToM = new DateTime(r.ToDate.Value.Year, r.ToDate.Value.Month, 1);
                        var reqFromWarm = warm24mRows
                            .Where(x => x.Period >= reqFromM && x.Period <= reqToM)
                            .ToList();
                        return BuildRolledUpTrendResponse(reqFromWarm, isYear, r.Category, r.AmountUnit);
                    }
                }
                effectiveFrom = r.FromDate?.Date;
            }
            else
            {
                if (r.FromDate is null)
                    effectiveFrom = null;
                else if (r.ToDate is not null && r.FromDate.Value.Date >= historyStart)
                    effectiveFrom = historyStart;
                else if (r.FromDate.Value.Date > historyStart)
                    effectiveFrom = historyStart;
                else
                    effectiveFrom = r.FromDate.Value.Date;
            }

            DateTime? effectiveTo = r.ToDate?.Date;
            var rawRows = await GetMonthlyTrendRawCachedAsync(r, effectiveFrom, effectiveTo, ct);
            sqlSw.Stop();

            DateTime? reqFromMonth = r.FromDate is not null ? new DateTime(r.FromDate.Value.Year, r.FromDate.Value.Month, 1) : null;
            DateTime? reqToMonth = r.ToDate is not null ? new DateTime(r.ToDate.Value.Year, r.ToDate.Value.Month, 1) : null;
            var reqRows = rawRows
                .Where(x => (reqFromMonth is null || x.Period >= reqFromMonth.Value) &&
                            (reqToMonth is null || x.Period <= reqToMonth.Value))
                .ToList();

            if (!isMonthly)
                return BuildRolledUpTrendResponse(reqRows, isYear, r.Category, r.AmountUnit);

            var forecastSw = Stopwatch.StartNew();
            var trendResp = BuildMonthlyTrendResponse(reqRows, r.Category, r.AmountUnit);
            var histEndMonth = new DateTime(endDate.Year, endDate.Month, 1);
            var histRows = rawRows
                .Where(x => x.Period >= historyStart && x.Period <= histEndMonth)
                .ToList();
            var historyResp = BuildMonthlyTrendResponse(histRows, r.Category, r.AmountUnit);

            AppendForecastToSeries(trendResp, historyResp, r.ToDate, endDate);
            forecastSw.Stop();

            _logger?.LogInformation(
                "AcquiringDevice ComputeTrend tamamlandı (raw cache): SeriesCount={SeriesCount}, SqlFetchMs={SqlMs}, ForecastMs={ForecastMs}, Endpoint={Endpoint}, RequestId={RequestId}",
                trendResp.Series.Count, sqlSw.ElapsedMilliseconds, forecastSw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");

            return trendResp;
        }

        if (!isMonthly)
        {
            var rawRows = await GetMonthlyTrendRawCachedAsync(r, r.FromDate?.Date, r.ToDate?.Date, ct);
            sqlSw.Stop();
            return BuildRolledUpTrendResponse(rawRows, isYear, r.Category, r.AmountUnit);
        }

        // Mid-month custom dates + Monthly granularity fallback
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

        var fallbackForecastSw = Stopwatch.StartNew();
        AppendForecastToSeries(trendResponse, historyResponse, r.ToDate, endDate);
        fallbackForecastSw.Stop();

        _logger?.LogInformation(
            "AcquiringDevice ComputeTrend tamamlandı: SeriesCount={SeriesCount}, SqlFetchMs={SqlMs}, ForecastMs={ForecastMs}, Endpoint={Endpoint}, RequestId={RequestId}",
            trendResponse.Series.Count, sqlSw.ElapsedMilliseconds, fallbackForecastSw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");

        return trendResponse;
    }

    private static string BuildMonthlyTrendRawKey(
        AcquiringTrendRequest r,
        DateTime? effectiveFrom,
        DateTime? effectiveTo)
    {
        var rawFilter = CloneDimensionOnlyFilter(r, includeDeviceTypes: true);
        rawFilter.FromDate = effectiveFrom;
        rawFilter.ToDate = effectiveTo;
        var normDim = r.Dimension?.Trim().ToLowerInvariant() ?? "";
        var normDimValues = NormalizeCacheList(r.DimValues);

        return CacheKeyBuilder.Build(
            "oracle:raw:acquiring:trend-monthly",
            rawFilter,
            ("Dimension", normDim),
            ("DimValues", normDimValues));
    }

    private Task<List<AcquiringMonthlyTrendRawRow>> GetMonthlyTrendRawCachedAsync(
        AcquiringTrendRequest r,
        DateTime? effectiveFrom,
        DateTime? effectiveTo,
        CancellationToken ct)
    {
        if (_cache is null)
            return _repo.GetMonthlyTrendRawAsync(r, effectiveFrom, effectiveTo, ct);

        var key = BuildMonthlyTrendRawKey(r, effectiveFrom, effectiveTo);

        return _cache.GetOrCreateAsync(
            key,
            token => _repo.GetMonthlyTrendRawAsync(r, effectiveFrom, effectiveTo, token),
            DataTtl,
            ct);
    }

    private static void AppendForecastToSeries(
        AcqTrendResponse trendResponse,
        AcqTrendResponse? historyResponse,
        DateTime? requestedToDate,
        DateTime endDate)
    {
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
            var effectiveEndDate = requestedToDate is null
                ? maxActualPeriod
                : (maxActualPeriod < endDate ? maxActualPeriod : endDate);
            AppendGrowthRateForecast(series, effectiveEndDate, historyPoints);
        }
    }

    private static AcqTrendResponse BuildMonthlyTrendResponse(
        List<AcquiringMonthlyTrendRawRow> rows,
        string? category,
        string? amountUnit)
    {
        var divisor = IsCountCategory(category) ? 1m : GetDivisor(amountUnit);
        var series = rows
            .GroupBy(x => x.Series_Label ?? "")
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new AcqTrendSeries
            {
                Label = g.Key,
                Points = g.OrderBy(x => x.Period)
                    .Select(x => new AcqTrendPoint
                    {
                        Period = x.Period,
                        Actual = ComputeMetricValue(x.Local_Amount, x.Tx_Count, category, divisor)
                    })
                    .ToList()
            })
            .ToList();

        return new AcqTrendResponse { Series = series };
    }

    private static AcqTrendResponse BuildRolledUpTrendResponse(
        List<AcquiringMonthlyTrendRawRow> rows,
        bool isYear,
        string? category,
        string? amountUnit)
    {
        var divisor = IsCountCategory(category) ? 1m : GetDivisor(amountUnit);

        static DateTime ToBucketPeriod(DateTime p, bool yearly)
            => yearly
                ? new DateTime(p.Year, 1, 1)
                : new DateTime(p.Year, ((p.Month - 1) / 3) * 3 + 1, 1);

        var series = rows
            .GroupBy(x => x.Series_Label ?? "")
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new AcqTrendSeries
            {
                Label = g.Key,
                Points = g
                    .GroupBy(x => ToBucketPeriod(x.Period, isYear))
                    .OrderBy(bg => bg.Key)
                    .Select(bg => new AcqTrendPoint
                    {
                        Period = bg.Key,
                        Actual = ComputeMetricValue(
                            bg.Sum(r => r.Local_Amount),
                            bg.Sum(r => r.Tx_Count),
                            category,
                            divisor)
                    })
                    .ToList()
            })
            .ToList();

        return new AcqTrendResponse { Series = series };
    }

    private static AcquiringDeviceFilter CloneDimensionOnlyFilter(AcquiringDeviceFilter f, bool includeDeviceTypes) => new()
    {
        FromDate = f.FromDate,
        ToDate = f.ToDate,
        Category = "",
        AmountUnit = "",
        AcquiringDeviceTypes = includeDeviceTypes ? NormalizeUpperCacheList(f.AcquiringDeviceTypes) : null,
        TransGroups = NormalizeCacheList(f.TransGroups),
        OperationTypes = NormalizeCacheList(f.OperationTypes),
        TokenStatuses = NormalizeCacheList(f.TokenStatuses),
        Mccs = NormalizeCacheList(f.Mccs),
        AcquiringCategories = NormalizeCacheList(f.AcquiringCategories),
        TargetBankNames = NormalizeCacheList(f.TargetBankNames),
        SourceBankNames = NormalizeCacheList(f.SourceBankNames),
        TargetCities = NormalizeCacheList(f.TargetCities),
        PaymentSystems = NormalizeCacheList(f.PaymentSystems),
        ContactlessStatuses = NormalizeCacheList(f.ContactlessStatuses),
    };

    private static List<string>? NormalizeCacheList(List<string>? values)
    {
        if (values is null || values.Count == 0) return null;
        var list = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToList();
        return list.Count > 0 ? list : null;
    }

    private static List<string>? NormalizeUpperCacheList(List<string>? values)
    {
        if (values is null || values.Count == 0) return null;
        var list = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToList();
        return list.Count > 0 ? list : null;
    }

    private static bool IsWholeMonthStart(DateTime? d) => d is null || d.Value.Day == 1;

    private static bool IsWholeMonthEnd(DateTime? d)
        => d is null || d.Value.Day == DateTime.DaysInMonth(d.Value.Year, d.Value.Month);

    private static decimal GetDivisor(string? unit) => unit switch
    {
        "mlrd" => 1_000_000_000m,
        "mln" => 1_000_000m,
        _ => 1m
    };

    private static bool IsCountCategory(string? category)
        => string.Equals(category?.Trim(), "count", StringComparison.OrdinalIgnoreCase);

    private static bool IsAvgCategory(string? category)
        => string.Equals(category?.Trim(), "avg", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(category?.Trim(), "average", StringComparison.OrdinalIgnoreCase);

    private static decimal ComputeMetricValue(decimal localAmount, long txCount, string? category, decimal divisor)
    {
        decimal raw = IsCountCategory(category)
            ? txCount
            : IsAvgCategory(category)
                ? (txCount == 0 ? 0m : localAmount / txCount)
                : localAmount;
        return Math.Round(raw / divisor, 2);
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