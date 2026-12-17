using System.Collections.Concurrent;
using System.Data;
using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Persitence.Repositories.Oracle
{
    public class WorldMapRepository : OracleRepositoryBase, IWorldMapRepository
    {
        private static readonly ConcurrentDictionary<string, (List<string> Values, DateTime Expiry)> _columnCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim _columnWarmLock = new(1, 1);
        private static volatile bool _groupingSetsSupported = true;
        private static volatile bool _targetBankColumnSupported = true;

        private static readonly string[] FilterColumnsOrder =
        [
            "IS_ISSUING_CATEGORY",
            "CARD_PRODUCT_TYPE_CATEGORY",
            "PAYMENT_SYSTEM",
            "CARD_ACCOUNT_CURRENCY",
            "TARGET_BANK_NAME",
            "SOURCE_BANK_NAME",
            "ACQUIRING_DEVICE_TYPE",
            "TRANS_GROUP",
            "OPERATION_TYPE",
            "TOKEN_STATUS",
        ];

        private static string EffectiveTargetBankCol => _targetBankColumnSupported ? "TARGET_BANK_NAME" : "BANK_NAME";

        private static readonly HashSet<string> AllowedFilterColumns = new(FilterColumnsOrder, StringComparer.OrdinalIgnoreCase);

        public static void ClearCache() => _columnCache.Clear();

        public WorldMapRepository(IConfiguration configuration) : base(configuration) { }

        private FilterBuilder BuildFilter(WorldMapTransaction f)
        {
            var targetBankCol = $"w.{EffectiveTargetBankCol}";
            var fb = new FilterBuilder()
                .AddString($"{targetBankCol} = :BankName", "BankName", f.BankName)
                .AddString($"{targetBankCol} = :TargetBankName", "TargetBankName", f.TargetBankName)
                .AddString("UPPER(w.SOURCE_COUNTRY) = UPPER(:SourceCountry)", "SourceCountry", f.SourceCountry)
                .AddString("w.SOURCE_COUNTRY_CATEGORY = :SourceCountryCategory", "SourceCountryCategory", f.SourceCountryCategory)
                .AddString("UPPER(w.TARGET_COUNTRY) = UPPER(:TargetCountry)", "TargetCountry", f.TargetCountry)
                .AddString("w.TARGET_COUNTRY_CATEGORY = :TargetCountryCategory", "TargetCountryCategory", f.TargetCountryCategory)
                .AddString("w.PAYMENT_SYSTEM = :PaymentSystem", "PaymentSystem", f.PaymentSystem)
                .AddString("w.IS_ISSUING_CATEGORY = :IsIssuingCategory", "IsIssuingCategory", f.IsIssuingCategory)
                .AddNormalizedString("w.CARD_PRODUCT_TYPE_CATEGORY", "CardProductTypeCategory", f.CardProductTypeCategory)
                .AddString("w.CARD_ACCOUNT_CURRENCY = :CardAccountCurrency", "CardAccountCurrency", f.CardAccountCurrency)
                .AddString("w.SOURCE_BANK_NAME = :SourceBankName", "SourceBankName", f.SourceBankName)
                .AddString("w.ACQUIRING_DEVICE_TYPE = :AcquiringDeviceType", "AcquiringDeviceType", f.AcquiringDeviceType)
                .AddString("w.TRANS_GROUP = :TransGroup", "TransGroup", f.TransGroup)
                .AddString("w.OPERATION_TYPE = :OperationType", "OperationType", f.OperationType)
                .AddString("w.TOKEN_STATUS = :TokenStatus", "TokenStatus", f.TokenStatus)
                .AddBool("w.IS_ISSUING", "IsIssuing", f.IsIssuing)
                .AddBool("w.IS_ACQUIRING", "IsAcquiring", f.IsAcquiring)
                .AddDateMonth("w.REPORT_MONTH", "Month",
                    f.ReportMonth == default ? null : f.ReportMonth);

            if (f.StartDate is not null)
                fb.AddDate("w.REPORT_MONTH >= :StartDate", "StartDate",
                    new DateTime(f.StartDate.Value.Year, f.StartDate.Value.Month, 1));

            if (f.EndDate is not null)
                fb.AddDate("w.REPORT_MONTH <= :EndDate", "EndDate",
                    new DateTime(f.EndDate.Value.Year, f.EndDate.Value.Month, 1));

            return fb;
        }

        private const string NormCountriesCte = """
            norm_countries AS (
                SELECT
                    UPPER(name)    AS uname,
                    MAX(latitude)  AS latitude,
                    MAX(longitude) AS longitude
                FROM countries
                GROUP BY UPPER(name)
            )
            """;

        private sealed class WorldMapAggSummaryRow
        {
            public int Cnt { get; set; }
            public decimal TotalAmt { get; set; }
            public long TotalOps { get; set; }
        }

        public async Task<WorldMapFilterResult> FilterAsync(
            WorldMapTransaction f,
            PageRequest? pageReq = null,
            CancellationToken ct = default)
        {
            try
            {
                return await FilterInternalAsync(f, pageReq, ct);
            }
            catch (OracleException ex) when (
                ex.Number == 904 &&
                _targetBankColumnSupported &&
                ex.Message.Contains("TARGET_BANK_NAME", StringComparison.OrdinalIgnoreCase))
            {
                _targetBankColumnSupported = false;
                OracleConnectionFactory.TelemetryLogger?.Invoke(
                    true,
                    "pg_mv_req5_world_map.TARGET_BANK_NAME tapılmadı; Server_Patch_Dashboard_Fixes.sql tətbiq edilənə qədər BANK_NAME fallback-a keçilir.");
                return await FilterInternalAsync(f, pageReq, ct);
            }
        }

        private async Task<WorldMapFilterResult> FilterInternalAsync(
            WorldMapTransaction f,
            PageRequest? pageReq,
            CancellationToken ct)
        {
            var filter = BuildFilter(f);
            var targetBankExpr = $"w.{EffectiveTargetBankCol}";

            if (pageReq is not null)
            {
                var aggCte = $"""
                    WITH agg_w AS (
                        SELECT
                            w.REPORT_MONTH                                                                                      AS ReportMonth,
                            {targetBankExpr}                                                                                    AS BankName,
                            INITCAP(w.SOURCE_COUNTRY)                                                                           AS SourceCountry,
                            w.SOURCE_COUNTRY_CATEGORY                                                                           AS SourceCountryCategory,
                            INITCAP(w.TARGET_COUNTRY)                                                                           AS TargetCountry,
                            w.TARGET_COUNTRY_CATEGORY                                                                           AS TargetCountryCategory,
                            w.PAYMENT_SYSTEM                                                                                    AS PaymentSystem,
                            CASE WHEN TO_CHAR(w.IS_ISSUING) = '1' THEN 1 WHEN TO_CHAR(w.IS_ISSUING) = '0' THEN 0 ELSE NULL END   AS IsIssuing,
                            CASE WHEN TO_CHAR(w.IS_ACQUIRING) = '1' THEN 1 WHEN TO_CHAR(w.IS_ACQUIRING) = '0' THEN 0 ELSE NULL END AS IsAcquiring,
                            SUM(w.TOTAL_AMOUNT)                                                                                 AS TotalAmount,
                            SUM(w.TOTAL_COUNT)                                                                                  AS TotalCount
                        FROM pg_mv_req5_world_map w
                        {filter.WhereClause}
                        GROUP BY
                            w.REPORT_MONTH,
                            {targetBankExpr},
                            INITCAP(w.SOURCE_COUNTRY),
                            w.SOURCE_COUNTRY_CATEGORY,
                            INITCAP(w.TARGET_COUNTRY),
                            w.TARGET_COUNTRY_CATEGORY,
                            w.PAYMENT_SYSTEM,
                            CASE WHEN TO_CHAR(w.IS_ISSUING) = '1' THEN 1 WHEN TO_CHAR(w.IS_ISSUING) = '0' THEN 0 ELSE NULL END,
                            CASE WHEN TO_CHAR(w.IS_ACQUIRING) = '1' THEN 1 WHEN TO_CHAR(w.IS_ACQUIRING) = '0' THEN 0 ELSE NULL END
                    )
                    """;

                var countSql = $"""
                    {aggCte}
                    SELECT
                        COUNT(*)                  AS Cnt,
                        NVL(SUM(TotalAmount), 0)  AS TotalAmt,
                        NVL(SUM(TotalCount), 0)   AS TotalOps
                    FROM agg_w
                    """;
                var pagedSql = $"""
                    {aggCte},
                    paged_w AS (
                        SELECT * FROM agg_w
                        ORDER BY ReportMonth DESC, TotalAmount DESC
                        OFFSET :Offset ROWS FETCH NEXT :PageSize ROWS ONLY
                    ),
                    {NormCountriesCte}
                    SELECT
                        pw.ReportMonth,
                        pw.BankName,
                        pw.BankName  AS TargetBankName,
                        pw.SourceCountry,
                        pw.SourceCountryCategory,
                        pw.TargetCountry,
                        pw.TargetCountryCategory,
                        pw.PaymentSystem,
                        pw.IsIssuing,
                        pw.IsAcquiring,
                        pw.TotalAmount,
                        pw.TotalCount,
                        sc.latitude  AS SourceLatitude,
                        sc.longitude AS SourceLongitude,
                        tc.latitude  AS TargetLatitude,
                        tc.longitude AS TargetLongitude
                    FROM paged_w pw
                    LEFT JOIN norm_countries sc ON sc.uname = UPPER(pw.SourceCountry)
                    LEFT JOIN norm_countries tc ON tc.uname = UPPER(pw.TargetCountry)
                    ORDER BY pw.ReportMonth DESC, pw.TotalAmount DESC
                    """;

                var dynParam = new DynamicParameters(filter.Parameters);
                dynParam.Add("Offset", (pageReq.Page - 1) * pageReq.PageSize);
                dynParam.Add("PageSize", pageReq.PageSize);

                var summaryTask = ExecuteReadWithRetryAsync(
                    countConn => countConn.QuerySingleAsync<WorldMapAggSummaryRow>(
                        new CommandDefinition(
                            countSql,
                            filter.Parameters,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct)),
                    ct);

                var itemsTask = ExecuteReadWithRetryAsync(
                    pageConn => pageConn.QueryAsync<WorldMapTransaction>(
                        new CommandDefinition(
                            pagedSql,
                            dynParam,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct)),
                    ct);

                await Task.WhenAll(summaryTask, itemsTask);
                var summary = await summaryTask;
                var average = summary.TotalOps > 0
                    ? Math.Round(summary.TotalAmt / summary.TotalOps, 2)
                    : 0m;

                return new WorldMapFilterResult
                {
                    Items = await itemsTask,
                    TotalCount = summary.Cnt,
                    Page = pageReq.Page,
                    PageSize = pageReq.PageSize,
                    TotalAmount = summary.TotalAmt,
                    TotalOperations = summary.TotalOps,
                    AverageAmount = average
                };
            }

            // Aggregate MV rows FIRST (~500-2000 rows), then LEFT JOIN countries
            var fullSql = $"""
                WITH agg_w AS (
                    SELECT
                        MAX(w.REPORT_MONTH)       AS ReportMonth,
                        {targetBankExpr}          AS BankName,
                        INITCAP(w.SOURCE_COUNTRY) AS SourceCountry,
                        w.SOURCE_COUNTRY_CATEGORY AS SourceCountryCategory,
                        INITCAP(w.TARGET_COUNTRY) AS TargetCountry,
                        w.TARGET_COUNTRY_CATEGORY AS TargetCountryCategory,
                        w.PAYMENT_SYSTEM          AS PaymentSystem,
                        SUM(w.TOTAL_AMOUNT)       AS TotalAmount,
                        SUM(w.TOTAL_COUNT)        AS TotalCount
                    FROM pg_mv_req5_world_map w
                    {filter.WhereClause}
                    GROUP BY
                        {targetBankExpr},
                        INITCAP(w.SOURCE_COUNTRY),
                        w.SOURCE_COUNTRY_CATEGORY,
                        INITCAP(w.TARGET_COUNTRY),
                        w.TARGET_COUNTRY_CATEGORY,
                        w.PAYMENT_SYSTEM
                ),
                {NormCountriesCte}
                SELECT
                    aw.ReportMonth,
                    aw.BankName,
                    aw.BankName  AS TargetBankName,
                    aw.SourceCountry,
                    aw.SourceCountryCategory,
                    aw.TargetCountry,
                    aw.TargetCountryCategory,
                    aw.PaymentSystem,
                    aw.TotalAmount,
                    aw.TotalCount,
                    sc.latitude  AS SourceLatitude,
                    sc.longitude AS SourceLongitude,
                    tc.latitude  AS TargetLatitude,
                    tc.longitude AS TargetLongitude
                FROM agg_w aw
                LEFT JOIN norm_countries sc ON sc.uname = UPPER(aw.SourceCountry)
                LEFT JOIN norm_countries tc ON tc.uname = UPPER(aw.TargetCountry)
                ORDER BY aw.TotalAmount DESC
                """;
            var items = (await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<WorldMapTransaction>(
                    new CommandDefinition(
                        fullSql,
                        filter.Parameters,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct)).ToList();

            var totalAmount = items.Sum(x => x.TotalAmount);
            var totalOperations = items.Sum(x => x.TotalCount);
            var averageAmount = totalOperations > 0
                ? Math.Round(totalAmount / totalOperations, 2)
                : 0m;

            return new WorldMapFilterResult
            {
                Items = items,
                TotalCount = items.Count,
                Page = 1,
                PageSize = items.Count > 0 ? items.Count : 1,
                TotalAmount = totalAmount,
                TotalOperations = totalOperations,
                AverageAmount = averageAmount
            };
        }

        private async Task<IEnumerable<WorldMapTransaction>> QueryAggregatedAsync(
            string? where, object? param, CancellationToken ct)
        {
            // Aggregate MV rows FIRST, then join countries on collapsed result set
            var sql = $"""
                WITH agg_w AS (
                    SELECT
                        INITCAP(w.SOURCE_COUNTRY)                                      AS SourceCountry,
                        w.SOURCE_COUNTRY_CATEGORY                                      AS SourceCountryCategory,
                        INITCAP(w.TARGET_COUNTRY)                                      AS TargetCountry,
                        w.TARGET_COUNTRY_CATEGORY                                      AS TargetCountryCategory,
                        w.PAYMENT_SYSTEM                                               AS PaymentSystem,
                        CASE WHEN MAX(TO_CHAR(w.IS_ISSUING)) = '1' THEN 1 ELSE 0 END   AS IsIssuing,
                        CASE WHEN MAX(TO_CHAR(w.IS_ACQUIRING)) = '1' THEN 1 ELSE 0 END AS IsAcquiring,
                        SUM(w.TOTAL_AMOUNT)                                            AS TotalAmount,
                        SUM(w.TOTAL_COUNT)                                             AS TotalCount
                    FROM pg_mv_req5_world_map w
                    {(where is null ? "" : $"WHERE {where}")}
                    GROUP BY
                        INITCAP(w.SOURCE_COUNTRY),
                        w.SOURCE_COUNTRY_CATEGORY,
                        INITCAP(w.TARGET_COUNTRY),
                        w.TARGET_COUNTRY_CATEGORY,
                        w.PAYMENT_SYSTEM
                ),
                {NormCountriesCte}
                SELECT
                    aw.SourceCountry,
                    aw.SourceCountryCategory,
                    aw.TargetCountry,
                    aw.TargetCountryCategory,
                    aw.PaymentSystem,
                    aw.IsIssuing,
                    aw.IsAcquiring,
                    aw.TotalAmount,
                    aw.TotalCount,
                    sc.latitude  AS SourceLatitude,
                    sc.longitude AS SourceLongitude,
                    tc.latitude  AS TargetLatitude,
                    tc.longitude AS TargetLongitude
                FROM agg_w aw
                LEFT JOIN norm_countries sc ON sc.uname = UPPER(aw.SourceCountry)
                LEFT JOIN norm_countries tc ON tc.uname = UPPER(aw.TargetCountry)
                ORDER BY aw.TotalAmount DESC
                """;

            return await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<WorldMapTransaction>(
                    new CommandDefinition(
                        sql,
                        param,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);
        }

        private async Task<IEnumerable<WorldMapTransaction>> QueryRawAsync(
            string? where, object? param, CancellationToken ct)
        {
            var sql = $"""
                SELECT
                    w.REPORT_MONTH                    AS ReportMonth,
                    w.BANK_NAME                       AS BankName,
                    INITCAP(w.SOURCE_COUNTRY)         AS SourceCountry,
                    w.SOURCE_COUNTRY_CATEGORY         AS SourceCountryCategory,
                    INITCAP(w.TARGET_COUNTRY)         AS TargetCountry,
                    w.TARGET_COUNTRY_CATEGORY         AS TargetCountryCategory,
                    w.PAYMENT_SYSTEM                  AS PaymentSystem,
                    CASE WHEN TO_CHAR(w.IS_ISSUING) = '1' THEN 1 WHEN TO_CHAR(w.IS_ISSUING) = '0' THEN 0 ELSE NULL END   AS IsIssuing,
                    CASE WHEN TO_CHAR(w.IS_ACQUIRING) = '1' THEN 1 WHEN TO_CHAR(w.IS_ACQUIRING) = '0' THEN 0 ELSE NULL END AS IsAcquiring,
                    w.TOTAL_AMOUNT                    AS TotalAmount,
                    w.TOTAL_COUNT                     AS TotalCount,
                    sc.latitude                       AS SourceLatitude,
                    sc.longitude                      AS SourceLongitude,
                    tc.latitude                       AS TargetLatitude,
                    tc.longitude                      AS TargetLongitude
                FROM pg_mv_req5_world_map w
                LEFT JOIN countries sc ON UPPER(sc.name) = UPPER(w.SOURCE_COUNTRY)
                LEFT JOIN countries tc ON UPPER(tc.name) = UPPER(w.TARGET_COUNTRY)
                {(where is null ? "" : $"WHERE {where}")}
                ORDER BY w.REPORT_MONTH DESC
                """;

            return await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<WorldMapTransaction>(
                    new CommandDefinition(
                        sql,
                        param,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);
        }

        public Task<IEnumerable<WorldMapTransaction>> GetAllAsync(
            CancellationToken ct = default)
            => QueryAggregatedAsync(null, null, ct);

        public Task<IEnumerable<WorldMapTransaction>> GetByBankAsync(
            string bankName, CancellationToken ct = default)
            => QueryAggregatedAsync(
                $"w.{EffectiveTargetBankCol} = :BankName",
                new { BankName = bankName },
                ct);

        public Task<IEnumerable<WorldMapTransaction>> GetByMonthAsync(
            DateTime month, CancellationToken ct = default)
        {
            var dp = new DynamicParameters();
            dp.Add("Month", new DateTime(month.Year, month.Month, 1), DbType.Date);
            return QueryAggregatedAsync("w.REPORT_MONTH = :Month", dp, ct);
        }

        public Task<IEnumerable<WorldMapTransaction>> GetBySourceCountryAsync(
            string country, CancellationToken ct = default)
            => QueryRawAsync(
                "UPPER(w.SOURCE_COUNTRY) = UPPER(:Country)",
                new { Country = country },
                ct);

        public Task<IEnumerable<WorldMapTransaction>> GetIssuingAsync(
            string bankName, CancellationToken ct = default)
            => QueryRawAsync(
                "w.BANK_NAME = :BankName AND w.IS_ISSUING = '1'",
                new { BankName = bankName },
                ct);

        public Task<IEnumerable<WorldMapTransaction>> GetAcquiringAsync(
            string bankName, CancellationToken ct = default)
            => QueryRawAsync(
                "w.BANK_NAME = :BankName AND w.IS_ACQUIRING = '1'",
                new { BankName = bankName },
                ct);

        public Task<IEnumerable<WorldMapTransaction>> GetByBankAndMonthAsync(
            string bankName, DateTime month, CancellationToken ct = default)
        {
            var dp = new DynamicParameters();
            dp.Add("BankName", bankName);
            dp.Add("Month", new DateTime(month.Year, month.Month, 1), DbType.Date);
            return QueryAggregatedAsync(
                $"w.{EffectiveTargetBankCol} = :BankName AND w.REPORT_MONTH = :Month",
                dp,
                ct);
        }

        private sealed class DistinctColRow
        {
            public string Col_Key { get; set; } = "";
            public string? Col_Val { get; set; }
        }

        public async Task<Dictionary<string, List<string>>> GetFilterOptionsColumnsAsync(CancellationToken ct = default)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            if (OracleRepositoryBase.StaticCacheEnabled && _groupingSetsSupported)
            {
                var now = DateTime.UtcNow;
                if (FilterColumnsOrder.All(col => _columnCache.TryGetValue(col, out var e) && now < e.Expiry))
                {
                    foreach (var col in FilterColumnsOrder)
                        result[col] = _columnCache[col].Values;
                    return result;
                }
            }

            if (_groupingSetsSupported)
            {
                // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
                var acquired = await _columnWarmLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
                try
                {
                    if (_groupingSetsSupported)
                    {
                        if (OracleRepositoryBase.StaticCacheEnabled)
                        {
                            var now = DateTime.UtcNow;
                            if (FilterColumnsOrder.All(col => _columnCache.TryGetValue(col, out var e) && now < e.Expiry))
                            {
                                foreach (var col in FilterColumnsOrder)
                                    result[col] = _columnCache[col].Values;
                                return result;
                            }
                        }

                        const string sql = """
                            WITH base AS (
                                SELECT /*+ MATERIALIZE */
                                    IS_ISSUING_CATEGORY,
                                    CARD_PRODUCT_TYPE_CATEGORY,
                                    PAYMENT_SYSTEM,
                                    CARD_ACCOUNT_CURRENCY,
                                    TARGET_BANK_NAME,
                                    SOURCE_BANK_NAME,
                                    ACQUIRING_DEVICE_TYPE,
                                    TRANS_GROUP,
                                    OPERATION_TYPE,
                                    TOKEN_STATUS
                                FROM pg_mv_req5_world_map
                                GROUP BY
                                    IS_ISSUING_CATEGORY,
                                    CARD_PRODUCT_TYPE_CATEGORY,
                                    PAYMENT_SYSTEM,
                                    CARD_ACCOUNT_CURRENCY,
                                    TARGET_BANK_NAME,
                                    SOURCE_BANK_NAME,
                                    ACQUIRING_DEVICE_TYPE,
                                    TRANS_GROUP,
                                    OPERATION_TYPE,
                                    TOKEN_STATUS
                            )
                            SELECT col_key, col_val
                            FROM (
                                SELECT
                                    CASE
                                        WHEN GROUPING(IS_ISSUING_CATEGORY) = 0        THEN 'IS_ISSUING_CATEGORY'
                                        WHEN GROUPING(CARD_PRODUCT_TYPE_CATEGORY) = 0 THEN 'CARD_PRODUCT_TYPE_CATEGORY'
                                        WHEN GROUPING(PAYMENT_SYSTEM) = 0             THEN 'PAYMENT_SYSTEM'
                                        WHEN GROUPING(CARD_ACCOUNT_CURRENCY) = 0      THEN 'CARD_ACCOUNT_CURRENCY'
                                        WHEN GROUPING(TARGET_BANK_NAME) = 0           THEN 'TARGET_BANK_NAME'
                                        WHEN GROUPING(SOURCE_BANK_NAME) = 0           THEN 'SOURCE_BANK_NAME'
                                        WHEN GROUPING(ACQUIRING_DEVICE_TYPE) = 0      THEN 'ACQUIRING_DEVICE_TYPE'
                                        WHEN GROUPING(TRANS_GROUP) = 0                THEN 'TRANS_GROUP'
                                        WHEN GROUPING(OPERATION_TYPE) = 0             THEN 'OPERATION_TYPE'
                                        WHEN GROUPING(TOKEN_STATUS) = 0               THEN 'TOKEN_STATUS'
                                    END AS Col_Key,
                                    CASE
                                        WHEN GROUPING(IS_ISSUING_CATEGORY) = 0        THEN TO_CHAR(IS_ISSUING_CATEGORY)
                                        WHEN GROUPING(CARD_PRODUCT_TYPE_CATEGORY) = 0 THEN TO_CHAR(CARD_PRODUCT_TYPE_CATEGORY)
                                        WHEN GROUPING(PAYMENT_SYSTEM) = 0             THEN TO_CHAR(PAYMENT_SYSTEM)
                                        WHEN GROUPING(CARD_ACCOUNT_CURRENCY) = 0      THEN TO_CHAR(CARD_ACCOUNT_CURRENCY)
                                        WHEN GROUPING(TARGET_BANK_NAME) = 0           THEN TO_CHAR(TARGET_BANK_NAME)
                                        WHEN GROUPING(SOURCE_BANK_NAME) = 0           THEN TO_CHAR(SOURCE_BANK_NAME)
                                        WHEN GROUPING(ACQUIRING_DEVICE_TYPE) = 0      THEN TO_CHAR(ACQUIRING_DEVICE_TYPE)
                                        WHEN GROUPING(TRANS_GROUP) = 0                THEN TO_CHAR(TRANS_GROUP)
                                        WHEN GROUPING(OPERATION_TYPE) = 0             THEN TO_CHAR(OPERATION_TYPE)
                                        WHEN GROUPING(TOKEN_STATUS) = 0               THEN TO_CHAR(TOKEN_STATUS)
                                    END AS Col_Val
                                FROM base
                                GROUP BY GROUPING SETS (
                                    (IS_ISSUING_CATEGORY),
                                    (CARD_PRODUCT_TYPE_CATEGORY),
                                    (PAYMENT_SYSTEM),
                                    (CARD_ACCOUNT_CURRENCY),
                                    (TARGET_BANK_NAME),
                                    (SOURCE_BANK_NAME),
                                    (ACQUIRING_DEVICE_TYPE),
                                    (TRANS_GROUP),
                                    (OPERATION_TYPE),
                                    (TOKEN_STATUS)
                                )
                            )
                            WHERE Col_Val IS NOT NULL
                            ORDER BY Col_Key, Col_Val
                            """;

                        var rows = (await ExecuteReadWithRetryAsync(
                            conn => conn.QueryAsync<DistinctColRow>(
                                new CommandDefinition(
                                    sql,
                                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                                    cancellationToken: ct)),
                            ct)).ToList();

                        var expiry = DateTime.UtcNow.AddHours(20);
                        var grouped = rows
                            .Where(r => !string.IsNullOrWhiteSpace(r.Col_Val))
                            .GroupBy(r => r.Col_Key, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(
                                g => g.Key,
                                g => g.Select(x => x.Col_Val!).ToList(),
                                StringComparer.OrdinalIgnoreCase);

                        foreach (var col in FilterColumnsOrder)
                        {
                            var list = grouped.TryGetValue(col, out var vals) ? vals : new List<string>();
                            result[col] = list;
                            if (OracleRepositoryBase.StaticCacheEnabled)
                                _columnCache[col] = (list, expiry);
                        }

                        return result;
                    }
                }
                catch (OracleException ex) when (ex.Number == 904)
                {
                    _groupingSetsSupported = false;
                }
                finally
                {
                    if (acquired)
                        _columnWarmLock.Release();
                }
            }

            foreach (var col in FilterColumnsOrder)
                result[col] = (await GetDistinctColumnValuesAsync(col, ct)).ToList();

            return result;
        }

        private async Task<bool> TryWarmAllColumnsAsync(CancellationToken ct)
        {
            if (!OracleRepositoryBase.StaticCacheEnabled || !_groupingSetsSupported)
                return false;

            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await _columnWarmLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (!_groupingSetsSupported)
                    return false;

                var now = DateTime.UtcNow;
                if (FilterColumnsOrder.All(col => _columnCache.TryGetValue(col, out var e) && now < e.Expiry))
                    return true;

                const string sql = """
                    SELECT
                        CASE
                            WHEN GROUPING(IS_ISSUING_CATEGORY) = 0        THEN 'IS_ISSUING_CATEGORY'
                            WHEN GROUPING(CARD_PRODUCT_TYPE_CATEGORY) = 0 THEN 'CARD_PRODUCT_TYPE_CATEGORY'
                            WHEN GROUPING(PAYMENT_SYSTEM) = 0             THEN 'PAYMENT_SYSTEM'
                            WHEN GROUPING(CARD_ACCOUNT_CURRENCY) = 0      THEN 'CARD_ACCOUNT_CURRENCY'
                            WHEN GROUPING(TARGET_BANK_NAME) = 0           THEN 'TARGET_BANK_NAME'
                            WHEN GROUPING(SOURCE_BANK_NAME) = 0           THEN 'SOURCE_BANK_NAME'
                            WHEN GROUPING(ACQUIRING_DEVICE_TYPE) = 0      THEN 'ACQUIRING_DEVICE_TYPE'
                            WHEN GROUPING(TRANS_GROUP) = 0                THEN 'TRANS_GROUP'
                            WHEN GROUPING(OPERATION_TYPE) = 0             THEN 'OPERATION_TYPE'
                            WHEN GROUPING(TOKEN_STATUS) = 0               THEN 'TOKEN_STATUS'
                        END AS Col_Key,
                        CASE
                            WHEN GROUPING(IS_ISSUING_CATEGORY) = 0        THEN TO_CHAR(IS_ISSUING_CATEGORY)
                            WHEN GROUPING(CARD_PRODUCT_TYPE_CATEGORY) = 0 THEN TO_CHAR(CARD_PRODUCT_TYPE_CATEGORY)
                            WHEN GROUPING(PAYMENT_SYSTEM) = 0             THEN TO_CHAR(PAYMENT_SYSTEM)
                            WHEN GROUPING(CARD_ACCOUNT_CURRENCY) = 0      THEN TO_CHAR(CARD_ACCOUNT_CURRENCY)
                            WHEN GROUPING(TARGET_BANK_NAME) = 0           THEN TO_CHAR(TARGET_BANK_NAME)
                            WHEN GROUPING(SOURCE_BANK_NAME) = 0           THEN TO_CHAR(SOURCE_BANK_NAME)
                            WHEN GROUPING(ACQUIRING_DEVICE_TYPE) = 0      THEN TO_CHAR(ACQUIRING_DEVICE_TYPE)
                            WHEN GROUPING(TRANS_GROUP) = 0                THEN TO_CHAR(TRANS_GROUP)
                            WHEN GROUPING(OPERATION_TYPE) = 0             THEN TO_CHAR(OPERATION_TYPE)
                            WHEN GROUPING(TOKEN_STATUS) = 0               THEN TO_CHAR(TOKEN_STATUS)
                        END AS Col_Val
                    FROM pg_mv_req5_world_map
                    GROUP BY GROUPING SETS (
                        (IS_ISSUING_CATEGORY),
                        (CARD_PRODUCT_TYPE_CATEGORY),
                        (PAYMENT_SYSTEM),
                        (CARD_ACCOUNT_CURRENCY),
                        (TARGET_BANK_NAME),
                        (SOURCE_BANK_NAME),
                        (ACQUIRING_DEVICE_TYPE),
                        (TRANS_GROUP),
                        (OPERATION_TYPE),
                        (TOKEN_STATUS)
                    )
                    """;

                var rows = (await ExecuteReadWithRetryAsync(
                    conn => conn.QueryAsync<DistinctColRow>(
                        new CommandDefinition(
                            sql,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct)),
                    ct)).ToList();

                var expiry = DateTime.UtcNow.AddHours(20);
                var grouped = rows
                    .Where(r => !string.IsNullOrWhiteSpace(r.Col_Val))
                    .GroupBy(r => r.Col_Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g => g.Select(x => x.Col_Val!).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                        StringComparer.OrdinalIgnoreCase);

                foreach (var col in FilterColumnsOrder)
                {
                    _columnCache[col] = (grouped.TryGetValue(col, out var list) ? list : new List<string>(), expiry);
                }

                return true;
            }
            catch (OracleException ex) when (ex.Number == 904)
            {
                _groupingSetsSupported = false;
                return false;
            }
            finally
            {
                if (acquired)
                    _columnWarmLock.Release();
            }
        }

        public async Task<IEnumerable<string>> GetDistinctColumnValuesAsync(
            string columnName,
            CancellationToken ct = default)
        {
            if (!AllowedFilterColumns.Contains(columnName))
                return Array.Empty<string>();

            if (OracleRepositoryBase.StaticCacheEnabled && _columnCache.TryGetValue(columnName, out var cached) && DateTime.UtcNow < cached.Expiry)
                return cached.Values;

            if (OracleRepositoryBase.StaticCacheEnabled &&
                await TryWarmAllColumnsAsync(ct) &&
                _columnCache.TryGetValue(columnName, out cached) &&
                DateTime.UtcNow < cached.Expiry)
            {
                return cached.Values;
            }

            var sql = $"""
                SELECT DISTINCT TO_CHAR({columnName}) AS VAL
                FROM pg_mv_req5_world_map
                WHERE {columnName} IS NOT NULL
                ORDER BY VAL
                """;

            try
            {
                var list = (await ExecuteReadWithRetryAsync(
                    conn => conn.QueryAsync<string>(
                        new CommandDefinition(
                            sql,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct)),
                    ct))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToList();

                if (OracleRepositoryBase.StaticCacheEnabled)
                    _columnCache[columnName] = (list, DateTime.UtcNow.AddHours(20));
                return list;
            }
            catch (OracleException ex) when (ex.Number == 904)
            {
                var empty = new List<string>();
                if (OracleRepositoryBase.StaticCacheEnabled)
                    _columnCache[columnName] = (empty, DateTime.UtcNow.AddHours(20));
                return empty;
            }
        }
    }
}