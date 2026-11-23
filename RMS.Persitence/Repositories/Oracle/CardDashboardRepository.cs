using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle.CardTransaction;
using RMS.Domain.Repositories.Oracle;


namespace RMS.Persitence.Repositories.Oracle;

public class CardDashboardRepository : ICardDashboardRepository
{
    private readonly string _connStr;

    public CardDashboardRepository(IConfiguration config)
    {
        var raw = config.GetConnectionString("OracleConnection")
            ?? config.GetConnectionString("PostgreSqlConnection")!;
        _connStr = OracleConnectionFactory.NormalizeConnectionString(raw);
    }

    private OracleConnection Connection => OracleConnectionFactory.Create(_connStr);

    // ── HELPERS ──────────────────────────────────────────────────────────────

    private static string PeriodColumn(DateGrouping g) => g switch
    {
        DateGrouping.Quarterly => "REPORT_QUARTER",
        DateGrouping.Yearly => "REPORT_YEAR",
        _ => "REPORT_MONTH"
    };

    private static decimal Round(decimal v, RoundTo r) => r switch
    {
        RoundTo.Thousands => Math.Round(v / 1_000M, 2),
        RoundTo.Millions => Math.Round(v / 1_000_000M, 2),
        RoundTo.Billions => Math.Round(v / 1_000_000_000M, 2),
        _ => Math.Round(v, 2)
    };

    private static decimal? Pct(decimal cur, decimal? prev) =>
        prev is null or 0 ? null
        : Math.Round((cur - prev.Value) / Math.Abs(prev.Value) * 100, 2);

    private static DateTime NormalizePeriodStart(DateTime dt, DateGrouping g) => g switch
    {
        DateGrouping.Quarterly => new DateTime(dt.Year, ((dt.Month - 1) / 3) * 3 + 1, 1),
        DateGrouping.Yearly    => new DateTime(dt.Year, 1, 1),
        _                      => new DateTime(dt.Year, dt.Month, 1)
    };

    private static FilterBuilder BuildFilter(DashboardFilterRequest f)
    {
        var col = PeriodColumn(f.DateGrouping);

        return new FilterBuilder()
            .AddPeriodRange(col, "DateFrom", "DateTo", f.DateFrom, f.DateTo,
                dt => NormalizePeriodStart(dt, f.DateGrouping))
            .AddString("PAYMENT_SYSTEM = :PS", "PS", f.PaymentSystem)
            .AddString("IS_ISSUING_CATEGORY = :PT", "PT", f.PaymentType)
            .AddString("OPERATION_TYPE = :OT", "OT", f.OperationType)
            .AddString("CARD_PRODUCT_TYPE_CATEGORY = :CT", "CT", f.CardTypeCategory)
            .AddString("TOKEN_STATUS = :TS", "TS", f.TokenStatus)
            .AddString("TRANS_GROUP = :TG", "TG", f.TransGroup)
            .AddString("TARGET_BANK_NAME = :TB", "TB", f.TargetBankName)
            .AddBool("IS_CONTACTLESS", "IC", f.IsContactless);
    }

    // ── 1. KPI SUMMARY  (Widget 1-4) ─────────────────────────────────────────

    private record KpiDbRow
    {
        public decimal? TotalAmount { get; set; }
        public decimal? TotalTxCount { get; set; }
        public decimal? MaxAmount { get; set; }
        public decimal? AvgAmount { get; set; }
    }

    private record TrendDbRow
    {
        public DateTime? PeriodDate { get; set; }
        public decimal? TotalAmount { get; set; }
        public decimal? TotalTxCount { get; set; }
        public decimal? MaxAmount { get; set; }
        public decimal? PrevAmount { get; set; }
        public decimal? PrevTxCount { get; set; }
    }

    private record BreakdownDbRow
    {
        public string? Category { get; set; }
        public decimal? TotalAmount { get; set; }
        public decimal? TotalTxCount { get; set; }
        public decimal? MaxAmount { get; set; }
        public decimal? AmountPct { get; set; }
        public decimal? TxCountPct { get; set; }
    }

    public async Task<KpiSummaryResponse> GetKpiSummaryAsync(DashboardFilterRequest filter)
    {
        var fb = BuildFilter(filter);

        var sql = $@"
            SELECT
                SUM(TOTAL_AMOUNT)   AS TotalAmount,
                SUM(TOTAL_TX_COUNT) AS TotalTxCount,
                MAX(MAX_AMOUNT)     AS MaxAmount,
                CASE WHEN SUM(TOTAL_TX_COUNT) > 0
                     THEN ROUND(SUM(TOTAL_AMOUNT) / SUM(TOTAL_TX_COUNT), 2)
                     ELSE 0 END     AS AvgAmount
            FROM MV_CARD_DASHBOARD
            {fb.WhereClause}";

        using var con = Connection;
        var r = await con.QuerySingleOrDefaultAsync<KpiDbRow>(sql, fb.Parameters);
        if (r is null) return new();

        return new KpiSummaryResponse
        {
            TotalAmount = Round(r.TotalAmount ?? 0m, filter.RoundTo),
            TotalTxCount = (long)(r.TotalTxCount ?? 0m),
            MaxAmount = Round(r.MaxAmount ?? 0m, filter.RoundTo),
            AvgAmount = Round(r.AvgAmount ?? 0m, filter.RoundTo),
        };
    }

    // ── 2. TREND  (Widget 5) ──────────────────────────────────────────────────

    public async Task<List<TrendPoint>> GetTrendAsync(DashboardFilterRequest filter)
    {
        var fb = BuildFilter(filter);
        var col = PeriodColumn(filter.DateGrouping);

        var sql = $@"
            SELECT
                {col}                                           AS PeriodDate,
                SUM(TOTAL_AMOUNT)                               AS TotalAmount,
                SUM(TOTAL_TX_COUNT)                             AS TotalTxCount,
                MAX(MAX_AMOUNT)                                 AS MaxAmount,
                LAG(SUM(TOTAL_AMOUNT))   OVER (ORDER BY {col}) AS PrevAmount,
                LAG(SUM(TOTAL_TX_COUNT)) OVER (ORDER BY {col}) AS PrevTxCount
            FROM MV_CARD_DASHBOARD
            {fb.WhereClause}
            GROUP BY {col}
            ORDER BY {col}";

        using var con = Connection;
        var rows = await con.QueryAsync<TrendDbRow>(sql, fb.Parameters);

        return rows.Select(r =>
        {
            decimal total = r.TotalAmount ?? 0m;
            decimal totalTx = r.TotalTxCount ?? 0m;
            decimal? prev = r.PrevAmount;
            decimal? prevTx = r.PrevTxCount;
            DateTime dt = r.PeriodDate ?? DateTime.MinValue;

            return new TrendPoint
            {
                PeriodDate = dt,
                PeriodLabel = filter.DateGrouping switch
                {
                    DateGrouping.Quarterly => $"Q{(dt.Month - 1) / 3 + 1}/{dt.Year}",
                    DateGrouping.Yearly => dt.ToString("yyyy"),
                    _ => dt.ToString("MM/yyyy")
                },
                TotalAmount = Round(total, filter.RoundTo),
                TotalTxCount = (long)totalTx,
                MaxAmount = Round(r.MaxAmount ?? 0m, filter.RoundTo),
                PrevAmount = prev == null ? null : Round(prev.Value, filter.RoundTo),
                PrevTxCount = prevTx,
                AmountChangePct = Pct(total, prev),
                TxChangePct = Pct(totalTx, prevTx),
            };
        }).ToList();
    }

    // ── 3-6. BREAKDOWN  (Widget 6,7,8,9) ─────────────────────────────────────

    public async Task<BreakdownResponse> GetBreakdownAsync(
        DashboardFilterRequest filter, BreakdownType type)
    {
        var categoryCol = type switch
        {
            BreakdownType.ProductType => "CARD_PRODUCT_TYPE_CATEGORY",
            BreakdownType.PaymentSystem => "PAYMENT_SYSTEM",
            BreakdownType.PaymentType => "IS_ISSUING_CATEGORY",
            BreakdownType.CashNonCash => "OPERATION_TYPE",
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

        var fb = BuildFilter(filter);

        var sql = $@"
            SELECT
                {categoryCol}                                               AS Category,
                SUM(TOTAL_AMOUNT)                                           AS TotalAmount,
                SUM(TOTAL_TX_COUNT)                                         AS TotalTxCount,
                MAX(MAX_AMOUNT)                                             AS MaxAmount,
                ROUND(
                    SUM(TOTAL_AMOUNT) * 100.0
                    / NULLIF(SUM(SUM(TOTAL_AMOUNT)) OVER (), 0), 2)         AS AmountPct,
                ROUND(
                    SUM(TOTAL_TX_COUNT) * 100.0
                    / NULLIF(SUM(SUM(TOTAL_TX_COUNT)) OVER (), 0), 2)       AS TxCountPct
            FROM MV_CARD_DASHBOARD
            {fb.WhereClause}
            GROUP BY {categoryCol}
            ORDER BY TotalAmount DESC";

        using var con = Connection;
        var rows = await con.QueryAsync<BreakdownDbRow>(sql, fb.Parameters);

        return new BreakdownResponse
        {
            GroupBy = categoryCol,
            Items = rows.Select(r => new BreakdownItem
            {
                Category = r.Category ?? "",
                TotalAmount = Round(r.TotalAmount ?? 0m, filter.RoundTo),
                TotalTxCount = (long)(r.TotalTxCount ?? 0m),
                MaxAmount = Round(r.MaxAmount ?? 0m, filter.RoundTo),
                AmountPct = r.AmountPct ?? 0m,
                TxCountPct = r.TxCountPct ?? 0m,
            }).ToList()
        };
    }

    private static FilterLookupResponse? _cachedLookups;
    private static DateTime _lookupsCacheExpiry = DateTime.MinValue;
    private static readonly SemaphoreSlim _lookupsLock = new(1, 1);

    public static void ClearCache()
    {
        _lookupsCacheExpiry = DateTime.MinValue;
        Volatile.Write(ref _cachedLookups, null);
    }

    // ── FILTER LOOKUPS (Parallel SELECT DISTINCT per column) ─────────────────

    public async Task<FilterLookupResponse> GetFilterLookupsAsync(CancellationToken ct = default)
    {
        if (OracleRepositoryBase.StaticCacheEnabled && _cachedLookups is not null && DateTime.UtcNow < _lookupsCacheExpiry)
            return _cachedLookups;

        await _lookupsLock.WaitAsync(ct);
        try
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedLookups is not null && DateTime.UtcNow < _lookupsCacheExpiry)
                return _cachedLookups;

            async Task<List<string>> QueryColAsync(string col)
            {
                using var con = Connection;
                return (await con.QueryAsync<string>(new CommandDefinition(
                    $"SELECT DISTINCT {col} FROM MV_CARD_DASHBOARD WHERE {col} IS NOT NULL ORDER BY 1",
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct))).ToList();
            }

            var psTask = QueryColAsync("PAYMENT_SYSTEM");
            var ptTask = QueryColAsync("IS_ISSUING_CATEGORY");
            var otTask = QueryColAsync("OPERATION_TYPE");
            var ctTask = QueryColAsync("CARD_PRODUCT_TYPE_CATEGORY");
            var tsTask = QueryColAsync("TOKEN_STATUS");
            var tgTask = QueryColAsync("TRANS_GROUP");
            var tbTask = QueryColAsync("TARGET_BANK_NAME");

            await Task.WhenAll(psTask, ptTask, otTask, ctTask, tsTask, tgTask, tbTask);

            var response = new FilterLookupResponse
            {
                PaymentSystems     = await psTask,
                PaymentTypes       = await ptTask,
                OperationTypes     = await otTask,
                CardTypeCategories = await ctTask,
                TokenStatuses      = await tsTask,
                TransGroups        = await tgTask,
                TargetBankNames    = await tbTask,
            };

            if (OracleRepositoryBase.StaticCacheEnabled)
            {
                _cachedLookups = response;
                _lookupsCacheExpiry = DateTime.UtcNow.AddMinutes(30);
            }
            return response;
        }
        finally
        {
            _lookupsLock.Release();
        }
    }
}