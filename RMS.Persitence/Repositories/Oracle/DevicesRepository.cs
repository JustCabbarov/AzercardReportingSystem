using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle.DeviceModel;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Persitence.Repositories.Oracle
{
    public class DevicesRepository : IDevicesRepository
    {
        private readonly string _connStr;

        public DevicesRepository(IConfiguration config)
        {
            var raw = config.GetConnectionString("OracleConnection")
                ?? config.GetConnectionString("PostgreSqlConnection")!;
            _connStr = OracleConnectionFactory.NormalizeConnectionString(raw);
        }

        private OracleConnection Connect() => OracleConnectionFactory.Create(_connStr);

        // ── shared filter builder ─────────────────────────────────────
        private static FilterBuilder BuildCommonFilter(
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            string tableAlias = "")
        {
            var p = string.IsNullOrEmpty(tableAlias) ? "" : tableAlias + ".";

            return new FilterBuilder()
                .AddList($"{p}bank_name", "BankName", bankNames)
                .AddList($"{p}region_name", "RegionName", regionNames)
                .AddList($"{p}mcc_name", "MccName", mccNames)
                .AddList($"{p}retail_category", "RetailCategory", retailCategories);
        }

        private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Expiry, List<FilterValue> Data)> _filterCache = new();
        private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _filterLocks = new(StringComparer.OrdinalIgnoreCase);
        private static DeviceAllFilters? _cachedAllFilters;
        private static DateTime _allFiltersExpiry = DateTime.MinValue;
        private static readonly SemaphoreSlim _allFiltersLock = new(1, 1);

        public static void ClearCache()
        {
            _filterCache.Clear();
            _allFiltersExpiry = DateTime.MinValue;
            Volatile.Write(ref _cachedAllFilters, null);
        }

        private sealed class DeviceFilterRow
        {
            public string Col_Key { get; set; } = "";
            public string? Dim_Value { get; set; }
        }

        // ── /api/filters (single-pass GROUPING SETS) ──────────────────
        public async Task<DeviceAllFilters> GetAllFiltersAsync(CancellationToken ct = default)
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedAllFilters is not null && DateTime.UtcNow < _allFiltersExpiry)
                return _cachedAllFilters;

            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await _allFiltersLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled && _cachedAllFilters is not null && DateTime.UtcNow < _allFiltersExpiry)
                    return _cachedAllFilters;

                const string sql = """
                    WITH base AS (
                        SELECT /*+ MATERIALIZE */
                            bank_name,
                            region_name,
                            mcc_name,
                            retail_category
                        FROM mv_devices_base
                        GROUP BY
                            bank_name,
                            region_name,
                            mcc_name,
                            retail_category
                    )
                    SELECT col_key, dim_value
                    FROM (
                        SELECT
                            CASE
                                WHEN GROUPING(bank_name) = 0       THEN 'bank_name'
                                WHEN GROUPING(region_name) = 0     THEN 'region_name'
                                WHEN GROUPING(mcc_name) = 0        THEN 'mcc_name'
                                WHEN GROUPING(retail_category) = 0 THEN 'retail_category'
                            END AS col_key,
                            CASE
                                WHEN GROUPING(bank_name) = 0       THEN bank_name
                                WHEN GROUPING(region_name) = 0     THEN region_name
                                WHEN GROUPING(mcc_name) = 0        THEN mcc_name
                                WHEN GROUPING(retail_category) = 0 THEN retail_category
                            END AS dim_value
                        FROM base
                        GROUP BY GROUPING SETS (
                            (bank_name),
                            (region_name),
                            (mcc_name),
                            (retail_category)
                        )
                    )
                    WHERE dim_value IS NOT NULL
                    ORDER BY col_key, dim_value
                    """;

                var rows = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                    _connStr,
                    db => db.QueryAsync<DeviceFilterRow>(new CommandDefinition(
                        sql,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                    ct)).ToList();

                List<string> Pick(string key) => rows
                    .Where(r => r.Col_Key == key && r.Dim_Value is not null)
                    .Select(r => r.Dim_Value!)
                    .ToList();

                var result = new DeviceAllFilters
                {
                    BankNames        = Pick("bank_name"),
                    RegionNames      = Pick("region_name"),
                    MccNames         = Pick("mcc_name"),
                    RetailCategories = Pick("retail_category"),
                };

                if (OracleRepositoryBase.StaticCacheEnabled)
                {
                    _cachedAllFilters = result;
                    _allFiltersExpiry = DateTime.UtcNow.AddHours(20);
                }
                return result;
            }
            finally
            {
                if (acquired)
                    _allFiltersLock.Release();
            }
        }

        // ── /api/filters ─────────────────────────────────────────────
        public async Task<IEnumerable<FilterValue>> GetFiltersAsync(string dimension, CancellationToken ct = default)
        {
            var allowedColumns = new HashSet<string>
            {
                "bank_name", "region_name", "mcc_name", "retail_category"
            };

            var col = dimension.ToLower();
            if (!allowedColumns.Contains(col))
                throw new ArgumentException($"Namelum dimension: {dimension}");

            if (OracleRepositoryBase.StaticCacheEnabled && _filterCache.TryGetValue(col, out var cached) && DateTime.UtcNow < cached.Expiry)
                return cached.Data;

            var colLock = _filterLocks.GetOrAdd(col, _ => new SemaphoreSlim(1, 1));
            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await colLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled && _filterCache.TryGetValue(col, out cached) && DateTime.UtcNow < cached.Expiry)
                    return cached.Data;

                var sql = $"SELECT DISTINCT {col} AS dim_value FROM mv_devices_base WHERE {col} IS NOT NULL ORDER BY {col}";

                var list = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                    _connStr,
                    db => db.QueryAsync<FilterValue>(new CommandDefinition(
                        sql,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                    ct)).ToList();
                if (OracleRepositoryBase.StaticCacheEnabled)
                    _filterCache[col] = (DateTime.UtcNow.AddHours(20), list);
                return list;
            }
            finally
            {
                if (acquired)
                    colLock.Release();
            }
        }

        // ── /api/summary ─────────────────────────────────────────────
        public async Task<IEnumerable<SummaryItem>> GetSummaryAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var filter = BuildCommonFilter(bankNames, regionNames, mccNames, retailCategories)
                .AddPeriodRange("report_month", "DateFrom", "DateTo", dateFrom, dateTo,
                    d => new DateTime(d.Year, d.Month, 1));

            var sql = $"""
                SELECT
                    report_month, bank_name, region_name, mcc_name,
                    retail_category, transaction_class, ctls_status,
                    total_devices, grand_total_month
                FROM mv_devices_base
                {filter.WhereClause}
                ORDER BY total_devices DESC
                """;

            return await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<SummaryItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);
        }

        // ── /api/share ───────────────────────────────────────────────
        public async Task<IEnumerable<ShareItem>> GetShareAsync(
     DateTime? dateFrom, DateTime? dateTo,
     string? dimension,
     List<string>? bankNames = null,
     List<string>? regionNames = null,
     List<string>? mccNames = null,
     List<string>? retailCategories = null,
     CancellationToken ct = default)
        {
            var allowedColumns = new HashSet<string>
    {
        "bank_name", "region_name", "mcc_name", "retail_category"
    };

            var filter = new FilterBuilder()
                .AddPeriodRange("report_month", "DateFrom", "DateTo", dateFrom, dateTo,
                    d => new DateTime(d.Year, d.Month, 1))
                .AddList("bank_name", "BankName", bankNames)
                .AddList("region_name", "RegionName", regionNames)
                .AddList("mcc_name", "MccName", mccNames)
                .AddList("retail_category", "RetailCategory", retailCategories);

            string sql;

            if (string.IsNullOrWhiteSpace(dimension))
            {
                sql = $"""
            WITH filtered AS (
                SELECT *
                FROM mv_devices_base
                {filter.WhereClause}
            ),
            latest_snap AS (
                SELECT *
                FROM filtered
                WHERE report_month = (SELECT MAX(report_month) FROM filtered)
            )
            SELECT
                'All'              AS dimension_value,
                SUM(total_devices) AS total_devices,
                100.00             AS share_pct,
                MAX(report_month)  AS snapshot_month
            FROM latest_snap
            """;
            }
            else
            {
                var dim = dimension.ToLowerInvariant();

                if (!allowedColumns.Contains(dim))
                    throw new ArgumentException($"Namelum dimension: {dimension}");

                sql = $"""
                WITH filtered AS (
                    SELECT *
                    FROM mv_devices_base
                    {filter.WhereClause}
                ),
                latest_snap AS (
                    SELECT *
                    FROM filtered
                    WHERE report_month = (SELECT MAX(report_month) FROM filtered)
                ),
                grouped_data AS (
                    SELECT
                        {dim}              AS dimension_value,
                        SUM(total_devices) AS total_devices,
                        MAX(report_month)  AS snapshot_month
                    FROM latest_snap
                    GROUP BY {dim}
                )
                SELECT
                    dimension_value,
                    total_devices,
                    ROUND(
                        total_devices * 100.0 / NULLIF(SUM(total_devices) OVER (), 0),
                        2
                    ) AS share_pct,
                    snapshot_month
                FROM grouped_data
                ORDER BY total_devices DESC
                """;
            }

            return await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<ShareItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);
        }

        // ── /api/mom-comparison ──────────────────────────────────────
        public async Task<IEnumerable<MomItem>> GetMomComparisonAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var filter = BuildCommonFilter(bankNames, regionNames, mccNames, retailCategories)
                .AddPeriodRange("report_month", "DateFrom", "DateTo", dateFrom, dateTo,
                    d => new DateTime(d.Year, d.Month, 1));

            var sql = $"""
                SELECT
                    report_month, bank_name, region_name, mcc_name,
                    retail_category, transaction_class, ctls_status,
                    total_devices, prev_month_devices, mom_diff, mom_pct_change
                FROM mv_devices_trend
                {filter.WhereClause}
                ORDER BY total_devices DESC
                """;

            return await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<MomItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);
        }

        // ── /api/trend ───────────────────────────────────────────────
        public async Task<DeviceTrendResponse> GetTrendAsync(DeviceTrendRequest r, CancellationToken ct = default)
        {
            var allowedColumns = new HashSet<string>
            {
                "bank_name", "region_name", "mcc_name", "retail_category"
            };

            var dim = string.IsNullOrWhiteSpace(r.Dimension) ? "retail_category" : r.Dimension.ToLower();
            if (!allowedColumns.Contains(dim))
                throw new ArgumentException($"Namelum dimension: {r.Dimension}");

            var filter = BuildCommonFilter(r.BankNames, r.RegionNames, r.MccNames, r.RetailCategories)
                .AddPeriodRange("report_month", "DateFrom", "DateTo", r.DateFrom, r.DateTo,
                    d => new DateTime(d.Year, d.Month, 1))
                .AddList(dim, "DimensionValues", r.DimensionValues);

            var sql = $"""
                SELECT
                    {dim}                         AS series_label,
                    report_month                  AS period,
                    SUM(total_devices)            AS cnt,
                    SUM(prev_month_devices)       AS prev_month_devices,
                    SUM(mom_diff)                 AS mom_diff,
                    ROUND(
                        (SUM(total_devices) - SUM(prev_month_devices)) * 100.0 /
                        NULLIF(SUM(prev_month_devices), 0),
                        2
                    )                             AS mom_pct_change
                FROM mv_devices_trend
                {filter.WhereClause}
                GROUP BY {dim}, report_month
                ORDER BY {dim}, report_month
                """;

            var rows = await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<DeviceTrendDbRow>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);

            var series = rows
                .GroupBy(x => x.Series_Label ?? "")
                .Select(g => new DeviceTrendSeries
                {
                    Label = g.Key,
                    Points = g.Select(x => new DeviceTrendPoint
                    {
                        Period = x.Period,
                        Count = x.Cnt,
                        PrevMonthDevices = x.Prev_Month_Devices,
                        MomDiff = x.Mom_Diff,
                        MomPctChange = x.Mom_Pct_Change
                    }).ToList()
                }).ToList();

            return new DeviceTrendResponse { Series = series };
        }

        private record DeviceTrendDbRow
        {
            public string? Series_Label { get; set; }
            public DateTime Period { get; set; }
            public long Cnt { get; set; }
            public long? Prev_Month_Devices { get; set; }
            public long? Mom_Diff { get; set; }
            public decimal? Mom_Pct_Change { get; set; }
        }

        // ── /api/xy-analysis ─────────────────────────────────────────
        public async Task<IEnumerable<XyItem>> GetXyAnalysisAsync(
            DateTime? dateFrom, DateTime? dateTo,
            string xDimension, string yDimension,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var allowedColumns = new HashSet<string>
            {
                "bank_name", "region_name", "mcc_name", "retail_category"
            };

            var x = xDimension.ToLower();
            var y = yDimension.ToLower();

            if (!allowedColumns.Contains(x) || !allowedColumns.Contains(y))
                throw new ArgumentException("Namelum dimension adlari");

            if (x == y)
                throw new ArgumentException("X ve Y eyni ola bilmez");

            var filter = BuildCommonFilter(bankNames, regionNames, mccNames, retailCategories, tableAlias: "b")
                .AddPeriodRange("b.report_month", "DateFrom", "DateTo", dateFrom, dateTo,
                    d => new DateTime(d.Year, d.Month, 1));

            var sql = $"""
                WITH filtered AS (
                    SELECT *
                    FROM mv_devices_base b
                    {filter.WhereClause}
                ),
                latest_snap AS (
                    SELECT *
                    FROM filtered
                    WHERE report_month = (SELECT MAX(report_month) FROM filtered)
                ),
                grouped AS (
                    SELECT
                        b.{x} AS x_value,
                        b.{y} AS y_value,
                        SUM(b.total_devices) AS device_count,
                        SUM(t.mom_diff)      AS mom_diff,
                        ROUND(
                            (SUM(b.total_devices) - SUM(t.prev_month_devices)) * 100.0 /
                            NULLIF(SUM(t.prev_month_devices), 0),
                            2
                        )                    AS mom_pct_change
                    FROM latest_snap b
                    LEFT JOIN mv_devices_trend t
                        ON  b.report_month                          = t.report_month
                        AND DECODE(b.bank_name,         t.bank_name,         1, 0) = 1
                        AND DECODE(b.region_name,       t.region_name,       1, 0) = 1
                        AND DECODE(b.region_name_clean, t.region_name_clean, 1, 0) = 1
                        AND DECODE(b.mcc_name,          t.mcc_name,          1, 0) = 1
                        AND DECODE(b.retail_category,   t.retail_category,   1, 0) = 1
                        AND DECODE(b.transaction_class, t.transaction_class, 1, 0) = 1
                        AND DECODE(b.ctls_status,       t.ctls_status,       1, 0) = 1
                    GROUP BY b.{x}, b.{y}
                ),
                totals AS (
                    SELECT x_value, SUM(device_count) AS x_total
                    FROM grouped
                    GROUP BY x_value
                )
                SELECT
                    g.x_value,
                    g.y_value,
                    g.device_count,
                    ROUND(g.device_count * 100.0 / NULLIF(t.x_total, 0), 2) AS share_pct,
                    g.mom_diff,
                    g.mom_pct_change
                FROM grouped g
                JOIN totals t ON g.x_value = t.x_value
                ORDER BY g.x_value, g.device_count DESC
                """;

            return await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<XyItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);
        }

        // ── /api/latest-month ─────────────────────────────────────────
        public async Task<DateTime> GetLatestReportMonthAsync(CancellationToken ct = default)
        {
            var sql = "SELECT MAX(report_month) FROM mv_devices_base";
            return await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.ExecuteScalarAsync<DateTime>(new CommandDefinition(
                    sql,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);
        }

        // ── /api/total-devices ────────────────────────────────────────
        public async Task<object> GetTotalDevicesAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var filter = BuildCommonFilter(bankNames, regionNames, mccNames, retailCategories)
                .AddPeriodRange("report_month", "DateFrom", "DateTo", dateFrom, dateTo,
                    d => new DateTime(d.Year, d.Month, 1));

            var sql = $"""
                WITH filtered AS (
                    SELECT *
                    FROM mv_devices_base
                    {filter.WhereClause}
                ),
                latest_snap AS (
                    SELECT *
                    FROM filtered
                    WHERE report_month = (SELECT MAX(report_month) FROM filtered)
                )
                SELECT
                    retail_category,
                    SUM(total_devices) AS total_devices
                FROM latest_snap
                GROUP BY retail_category
                ORDER BY total_devices DESC
                """;

            var items = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<RetailCategoryTotalItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct)).ToList();

            return new
            {
                DateFrom = dateFrom,
                DateTo = dateTo,
                Total = items.Sum(x => x.TotalDevices),
                Categories = items
            };
        }
    }
}