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
            .AddNormalizedString("PAYMENT_SYSTEM", "PS", f.PaymentSystem)
            .AddNormalizedString("IS_ISSUING_CATEGORY", "PT", f.PaymentType)
            .AddNormalizedString("OPERATION_TYPE", "OT", f.OperationType)
            .AddNormalizedString("CARD_PRODUCT_TYPE_CATEGORY", "CT", f.CardTypeCategory)
            .AddNormalizedString("TOKEN_STATUS", "TS", f.TokenStatus)
            .AddNormalizedString("TRANS_GROUP", "TG", f.TransGroup)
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

    public async Task<KpiSummaryResponse> GetKpiSummaryAsync(DashboardFilterRequest filter, CancellationToken ct = default)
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

        var r = await OracleConnectionFactory.ExecuteReadWithRetryAsync(
            _connStr,
            con => con.QuerySingleOrDefaultAsync<KpiDbRow>(new CommandDefinition(
                sql, fb.Parameters, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
            ct);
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

    public async Task<List<TrendPoint>> GetTrendAsync(DashboardFilterRequest filter, CancellationToken ct = default)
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

        var rows = await OracleConnectionFactory.ExecuteReadWithRetryAsync(
            _connStr,
            con => con.QueryAsync<TrendDbRow>(new CommandDefinition(
                sql, fb.Parameters, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
            ct);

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
        DashboardFilterRequest filter, BreakdownType type, CancellationToken ct = default)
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
                TRIM({categoryCol})                                         AS Category,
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
            GROUP BY TRIM({categoryCol})
            ORDER BY TotalAmount DESC";

        var rows = await OracleConnectionFactory.ExecuteReadWithRetryAsync(
            _connStr,
            con => con.QueryAsync<BreakdownDbRow>(new CommandDefinition(
                sql, fb.Parameters, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
            ct);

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

    private sealed class FilterLookupRow
    {
        public string Col_Key { get; set; } = "";
        public string? Col_Val { get; set; }
    }

    // ── FILTER LOOKUPS (Single-pass GROUPING SETS) ────────────────────────────

    public async Task<FilterLookupResponse> GetFilterLookupsAsync(CancellationToken ct = default)
    {
        if (OracleRepositoryBase.StaticCacheEnabled && _cachedLookups is not null && DateTime.UtcNow < _lookupsCacheExpiry)
            return _cachedLookups;

        // Deliberate unguarded fallback after 10s lock wait to prevent one stuck request
        // from cascading 504s across callers; bounded by CommandTimeout (90s) and MaxPoolSize (100).
        var acquired = await _lookupsLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
        try
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedLookups is not null && DateTime.UtcNow < _lookupsCacheExpiry)
                return _cachedLookups;

            const string sql = """
                WITH base AS (
                    SELECT /*+ MATERIALIZE */
                        PAYMENT_SYSTEM,
                        IS_ISSUING_CATEGORY,
                        OPERATION_TYPE,
                        CARD_PRODUCT_TYPE_CATEGORY,
                        TOKEN_STATUS,
                        TRANS_GROUP,
                        TARGET_BANK_NAME
                    FROM MV_CARD_DASHBOARD
                    GROUP BY
                        PAYMENT_SYSTEM,
                        IS_ISSUING_CATEGORY,
                        OPERATION_TYPE,
                        CARD_PRODUCT_TYPE_CATEGORY,
                        TOKEN_STATUS,
                        TRANS_GROUP,
                        TARGET_BANK_NAME
                )
                SELECT col_key, col_val
                FROM (
                    SELECT
                        CASE
                            WHEN GROUPING(PAYMENT_SYSTEM) = 0             THEN 'ps'
                            WHEN GROUPING(IS_ISSUING_CATEGORY) = 0        THEN 'pt'
                            WHEN GROUPING(OPERATION_TYPE) = 0             THEN 'ot'
                            WHEN GROUPING(CARD_PRODUCT_TYPE_CATEGORY) = 0 THEN 'ct'
                            WHEN GROUPING(TOKEN_STATUS) = 0               THEN 'ts'
                            WHEN GROUPING(TRANS_GROUP) = 0                THEN 'tg'
                            WHEN GROUPING(TARGET_BANK_NAME) = 0           THEN 'tb'
                        END AS col_key,
                        CASE
                            WHEN GROUPING(PAYMENT_SYSTEM) = 0             THEN PAYMENT_SYSTEM
                            WHEN GROUPING(IS_ISSUING_CATEGORY) = 0        THEN IS_ISSUING_CATEGORY
                            WHEN GROUPING(OPERATION_TYPE) = 0             THEN OPERATION_TYPE
                            WHEN GROUPING(CARD_PRODUCT_TYPE_CATEGORY) = 0 THEN CARD_PRODUCT_TYPE_CATEGORY
                            WHEN GROUPING(TOKEN_STATUS) = 0               THEN TOKEN_STATUS
                            WHEN GROUPING(TRANS_GROUP) = 0                THEN TRANS_GROUP
                            WHEN GROUPING(TARGET_BANK_NAME) = 0           THEN TARGET_BANK_NAME
                        END AS col_val
                    FROM base
                    GROUP BY GROUPING SETS (
                        (PAYMENT_SYSTEM),
                        (IS_ISSUING_CATEGORY),
                        (OPERATION_TYPE),
                        (CARD_PRODUCT_TYPE_CATEGORY),
                        (TOKEN_STATUS),
                        (TRANS_GROUP),
                        (TARGET_BANK_NAME)
                    )
                )
                WHERE col_val IS NOT NULL
                ORDER BY col_key, col_val
                """;

            var rows = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                con => con.QueryAsync<FilterLookupRow>(new CommandDefinition(
                    sql,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct)).ToList();

            List<string> Pick(string key) => rows
                .Where(r => r.Col_Key == key && !string.IsNullOrWhiteSpace(r.Col_Val))
                .Select(r => r.Col_Val!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var response = new FilterLookupResponse
            {
                PaymentSystems     = Pick("ps"),
                PaymentTypes       = Pick("pt"),
                OperationTypes     = Pick("ot"),
                CardTypeCategories = Pick("ct"),
                TokenStatuses      = Pick("ts"),
                TransGroups        = Pick("tg"),
                TargetBankNames    = Pick("tb"),
            };

            if (OracleRepositoryBase.StaticCacheEnabled)
            {
                _cachedLookups = response;
                _lookupsCacheExpiry = DateTime.UtcNow.AddHours(20);
            }
            return response;
        }
        finally
        {
            if (acquired)
                _lookupsLock.Release();
        }
    }
}