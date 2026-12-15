using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Entities.Oracle.CardPortfolio.RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;
using RMS.Persitence.Repositories.Oracle;

namespace RMS.Persistence.Repositories.Cards
{
    public class CardPortfolioRepository : ICardPortfolioRepository
    {
        private readonly string _connStr;

        public CardPortfolioRepository(IConfiguration config)
        {
            var raw = config.GetConnectionString("OracleConnection")
                ?? config.GetConnectionString("PostgreSqlConnection")!;
            _connStr = OracleConnectionFactory.NormalizeConnectionString(raw);
        }

        private OracleConnection Connect() => OracleConnectionFactory.Create(_connStr);

        private static readonly HashSet<string> AllowedDimensions = new(StringComparer.OrdinalIgnoreCase)
        {
            "bank_name", "region_name", "payment_scheme", "base_currency_name",
            "product_type", "card_product_name", "contactless_status",
            "exp_status", "status_3d", "card_category_name", "card_commercial_name", "card_brand_name"
        };

        private static string SafeDim(string dim) =>
            AllowedDimensions.Contains(dim)
                ? dim.ToLower()
                : throw new ArgumentException($"Invalid dimension: {dim}");

        private static FilterBuilder BuildCommonFilter(CardPortfolioFilter f, string alias = "m")
        {
            var fb = new FilterBuilder()
                .AddList($"{alias}.bank_name", "BankName", f.BankNames)
                .AddList($"{alias}.region_name", "RegionName", f.RegionNames)
                .AddList($"{alias}.payment_scheme", "PaymentScheme", f.PaymentSchemes)
                .AddList($"{alias}.product_type", "ProductType", f.ProductTypes)
                .AddList($"{alias}.status_3d", "Status3d", f.Status3Ds)
                .AddList($"{alias}.base_currency_name", "Currency", f.BaseCurrencies)
                .AddList($"{alias}.card_product_name", "CardProduct", f.CardProductNames)
                .AddList($"{alias}.contactless_status", "ContactlessStatuses", f.ContactlessStatuses)
                .AddList($"{alias}.exp_status", "ExpStatuses", f.ExpStatuses)
                .AddPeriodRange($"{alias}.report_month", "FromMonth", "ToMonth", f.FromMonth, f.ToMonth,
                    d => new DateTime(d.Year, d.Month, 1));

            if (!string.IsNullOrEmpty(f.ContactlessStatus))
            {
                fb.AddRaw($"{alias}.contactless_status = :ContactlessStatus");
                fb.Parameters.Add("ContactlessStatus", f.ContactlessStatus);
            }

            if (!string.IsNullOrEmpty(f.ExpStatus))
            {
                fb.AddRaw($"{alias}.exp_status = :ExpStatus");
                fb.Parameters.Add("ExpStatus", f.ExpStatus);
            }

            return fb;
        }

        private async Task<PagedResult<T>> QueryPagedAsync<T>(
            string baseSql,
            string orderBy,
            PageRequest pageReq,
            object? parameters,
            CancellationToken ct = default)
        {
            var countSql = $"SELECT COUNT(*) FROM ({baseSql}) t_cnt";
            var dataSql = $"""
                {baseSql}
                ORDER BY {orderBy}
                OFFSET :Offset ROWS FETCH NEXT :PageSize ROWS ONLY
                """;

            var dynParams = new DynamicParameters(parameters);
            dynParams.Add("PageSize", pageReq.PageSize);
            dynParams.Add("Offset", (pageReq.Page - 1) * pageReq.PageSize);

            var totalTask = OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                countDb => countDb.ExecuteScalarAsync<int>(
                    new CommandDefinition(
                        countSql,
                        parameters,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);
            var itemsTask = OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                dataDb => dataDb.QueryAsync<T>(
                    new CommandDefinition(
                        dataSql,
                        dynParams,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);

            await Task.WhenAll(totalTask, itemsTask);

            return new PagedResult<T>
            {
                Items = await itemsTask,
                TotalCount = await totalTask,
                Page = pageReq.Page,
                PageSize = pageReq.PageSize
            };
        }

        private static FilterOptionsResponse? _cachedFilterOptions;
        private static DateTime _filterOptionsCacheExpiry = DateTime.MinValue;
        private static readonly SemaphoreSlim _filterOptionsLock = new(1, 1);

        public static void ClearCache()
        {
            _filterOptionsCacheExpiry = DateTime.MinValue;
            Volatile.Write(ref _cachedFilterOptions, null);
        }

        private sealed class CardFilterOptionRow
        {
            public string Col_Key { get; set; } = "";
            public string? Col_Val { get; set; }
            public DateTime? Min_Month { get; set; }
            public DateTime? Max_Month { get; set; }
        }

        // ─────────────────────────────────────────────
        // FILTER OPTIONS (Single-pass GROUPING SETS)
        // ─────────────────────────────────────────────
        public async Task<FilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default)
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedFilterOptions is not null && DateTime.UtcNow < _filterOptionsCacheExpiry)
                return _cachedFilterOptions;

            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await _filterOptionsLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled && _cachedFilterOptions is not null && DateTime.UtcNow < _filterOptionsCacheExpiry)
                    return _cachedFilterOptions;

                const string sql = """
                    WITH base AS (
                        SELECT /*+ MATERIALIZE */
                            bank_name,
                            region_name,
                            payment_scheme,
                            product_type,
                            contactless_status,
                            exp_status,
                            status_3d,
                            base_currency_name,
                            card_product_name,
                            MIN(report_month) AS min_m,
                            MAX(report_month) AS max_m
                        FROM mv_card_portfolio
                        GROUP BY
                            bank_name,
                            region_name,
                            payment_scheme,
                            product_type,
                            contactless_status,
                            exp_status,
                            status_3d,
                            base_currency_name,
                            card_product_name
                    )
                    SELECT col_key, col_val, min_month, max_month
                    FROM (
                        SELECT
                            CASE
                                WHEN GROUPING(bank_name) = 0          THEN 'bank'
                                WHEN GROUPING(region_name) = 0        THEN 'region'
                                WHEN GROUPING(payment_scheme) = 0     THEN 'scheme'
                                WHEN GROUPING(product_type) = 0       THEN 'product'
                                WHEN GROUPING(contactless_status) = 0 THEN 'contactless'
                                WHEN GROUPING(exp_status) = 0         THEN 'exp'
                                WHEN GROUPING(status_3d) = 0          THEN 'status3d'
                                WHEN GROUPING(base_currency_name) = 0 THEN 'currency'
                                WHEN GROUPING(card_product_name) = 0  THEN 'cardproduct'
                                ELSE 'minmax'
                            END AS col_key,
                            CASE
                                WHEN GROUPING(bank_name) = 0          THEN bank_name
                                WHEN GROUPING(region_name) = 0        THEN region_name
                                WHEN GROUPING(payment_scheme) = 0     THEN payment_scheme
                                WHEN GROUPING(product_type) = 0       THEN product_type
                                WHEN GROUPING(contactless_status) = 0 THEN contactless_status
                                WHEN GROUPING(exp_status) = 0         THEN exp_status
                                WHEN GROUPING(status_3d) = 0          THEN status_3d
                                WHEN GROUPING(base_currency_name) = 0 THEN base_currency_name
                                WHEN GROUPING(card_product_name) = 0  THEN card_product_name
                                ELSE NULL
                            END AS col_val,
                            CASE WHEN GROUPING_ID(
                                bank_name, region_name, payment_scheme, product_type,
                                contactless_status, exp_status, status_3d, base_currency_name,
                                card_product_name) = 511 THEN MIN(min_m) END AS min_month,
                            CASE WHEN GROUPING_ID(
                                bank_name, region_name, payment_scheme, product_type,
                                contactless_status, exp_status, status_3d, base_currency_name,
                                card_product_name) = 511 THEN MAX(max_m) END AS max_month
                        FROM base
                        GROUP BY GROUPING SETS (
                            (bank_name),
                            (region_name),
                            (payment_scheme),
                            (product_type),
                            (contactless_status),
                            (exp_status),
                            (status_3d),
                            (base_currency_name),
                            (card_product_name),
                            ()
                        )
                    )
                    WHERE col_key = 'minmax' OR col_val IS NOT NULL
                    ORDER BY col_key, col_val
                    """;

                var rows = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                    _connStr,
                    db => db.QueryAsync<CardFilterOptionRow>(new CommandDefinition(
                        sql,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                    ct)).ToList();

                List<string> Pick(string key) => rows
                    .Where(r => r.Col_Key == key && r.Col_Val is not null)
                    .Select(r => r.Col_Val!)
                    .ToList();

                var minmax = rows.FirstOrDefault(r => r.Col_Key == "minmax");

                var response = new FilterOptionsResponse
                {
                    Banks               = Pick("bank"),
                    Regions             = Pick("region"),
                    PaymentSchemes      = Pick("scheme"),
                    ProductTypes        = Pick("product"),
                    ContactlessStatuses = Pick("contactless"),
                    ExpStatuses         = Pick("exp"),
                    Status3Ds           = Pick("status3d"),
                    Currencies          = Pick("currency"),
                    CardProducts        = Pick("cardproduct"),
                    MinMonth            = minmax?.Min_Month ?? default,
                    MaxMonth            = minmax?.Max_Month ?? default
                };

                if (OracleRepositoryBase.StaticCacheEnabled)
                {
                    _cachedFilterOptions = response;
                    _filterOptionsCacheExpiry = DateTime.UtcNow.AddHours(20);
                }
                return response;
            }
            finally
            {
                if (acquired)
                    _filterOptionsLock.Release();
            }
        }

        // ─────────────────────────────────────────────
        // LATEST MONTH
        // ─────────────────────────────────────────────
        public async Task<DateTime> GetLatestReportMonthAsync(CancellationToken ct = default)
        {
            const string sql = "SELECT MAX(report_month) FROM mv_card_portfolio";
            return await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.ExecuteScalarAsync<DateTime>(new CommandDefinition(
                    sql,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);
        }

        // ─────────────────────────────────────────────
        // TOP SCHEMES
        // ─────────────────────────────────────────────
        public async Task<IEnumerable<TopSchemeCardDto>> GetTopCardsAsync(
            CardPortfolioFilter f,
            string? dimension,
            CancellationToken ct = default)
        {
            var allowedColumns = new HashSet<string>
            {
                "payment_scheme", "product_type", "bank_name",
                "region_name", "contactless_status", "exp_status",
                "card_product_name", "status_3d", "base_currency_name"
            };

            var filter = BuildCommonFilter(f, "m");

            string sql;

            if (string.IsNullOrWhiteSpace(dimension))
            {
                sql = $"""
                    WITH filtered AS (
                        SELECT *
                        FROM mv_card_portfolio m
                        {filter.WhereClause}
                    ),
                    latest_snap AS (
                        SELECT *
                        FROM filtered
                        WHERE report_month = (SELECT MAX(report_month) FROM filtered)
                    )
                    SELECT
                        'All'             AS payment_scheme,
                        SUM(total_cards)  AS total_cards,
                        100.00            AS share_percent,
                        MAX(report_month) AS snapshot_month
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
                        FROM mv_card_portfolio m
                        {filter.WhereClause}
                    ),
                    latest_snap AS (
                        SELECT *
                        FROM filtered
                        WHERE report_month = (SELECT MAX(report_month) FROM filtered)
                    ),
                    grouped_data AS (
                        SELECT
                            {dim}             AS payment_scheme,
                            SUM(total_cards)  AS total_cards,
                            MAX(report_month) AS snapshot_month
                        FROM latest_snap
                        GROUP BY {dim}
                    )
                    SELECT
                        payment_scheme,
                        total_cards,
                        ROUND(
                            total_cards * 100.0 / NULLIF(SUM(total_cards) OVER (), 0),
                            2
                        ) AS share_percent,
                        snapshot_month
                    FROM grouped_data
                    ORDER BY total_cards DESC
                    """;
            }

            return await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<TopSchemeCardDto>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);
        }

        // ─────────────────────────────────────────────
        // CROSS TABLE
        // ─────────────────────────────────────────────
        public async Task<CrossTableResponse> GetCrossTableAsync(CrossTableRequest r, CancellationToken ct = default)
        {
            var dim = SafeDim(r.RowDimension);
            var filter = BuildCommonFilter(r, "m");

            var sql = $"""
                WITH filtered AS (
                    SELECT *
                    FROM mv_card_portfolio m
                    {filter.WhereClause}
                ),
                latest_snap AS (
                    SELECT *
                    FROM filtered
                    WHERE report_month = (SELECT MAX(report_month) FROM filtered)
                ),
                cur AS (
                    SELECT {dim} AS label,
                           product_type,
                           SUM(total_cards)      AS cnt,
                           SUM(prev_total_cards) AS prev_cnt
                    FROM latest_snap
                    GROUP BY {dim}, product_type
                )
                SELECT
                    label,
                    product_type,
                    cnt                                                                        AS cur_cnt,
                    COALESCE(prev_cnt, 0)                                                      AS prev_cnt,
                    COALESCE(ROUND((cnt - prev_cnt) * 100.0 / NULLIF(prev_cnt, 0), 2), 0)     AS mom_pct
                FROM cur
                ORDER BY label, product_type
                """;

            var rows = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<CrossTableDbItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct)).ToList();

            var colHeaders = rows
                .Select(x => x.Product_Type ?? "")
                .Distinct()
                .OrderBy(x => x)
                .ToList();

            var tableRows = rows
                .GroupBy(x => x.Label ?? "")
                .Select(g => new CrossTableRow
                {
                    Label = g.Key,
                    Total = g.Sum(x => x.Cur_Cnt),
                    Columns = g.Select(x => new CrossTableCell
                    {
                        ProductType = x.Product_Type ?? "",
                        Count = x.Cur_Cnt,
                        MomPct = x.Mom_Pct,
                        MomUp = x.Mom_Pct >= 0
                    }).ToList()
                }).ToList();

            return new CrossTableResponse { ColumnHeaders = colHeaders, Rows = tableRows };
        }

        private record CrossTableDbItem
        {
            public string? Label { get; set; }
            public string? Product_Type { get; set; }
            public long Cur_Cnt { get; set; }
            public long Prev_Cnt { get; set; }
            public double Mom_Pct { get; set; }
        }

        // ─────────────────────────────────────────────
        // PAY CHART
        // ─────────────────────────────────────────────
        public async Task<PayChartResponse> GetPayChartAsync(PayChartRequest r, CancellationToken ct = default)
        {
            var dim = SafeDim(r.Dimension);
            var filter = BuildCommonFilter(r, "m");

            var sql = $"""
                WITH filtered AS (
                    SELECT *
                    FROM mv_card_portfolio m
                    {filter.WhereClause}
                ),
                latest_snap AS (
                    SELECT *
                    FROM filtered
                    WHERE report_month = (SELECT MAX(report_month) FROM filtered)
                ),
                totals AS (
                    SELECT {dim} AS label, SUM(total_cards) AS cnt
                    FROM latest_snap
                    GROUP BY {dim}
                ),
                grand AS (SELECT SUM(cnt) AS g FROM totals)
                SELECT label, cnt, ROUND(cnt * 100.0 / NULLIF(g, 0), 2) AS pct
                FROM totals CROSS JOIN grand
                ORDER BY cnt DESC
                """;

            var rows = await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<PayChartDbItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);

            return new PayChartResponse
            {
                Items = rows.Select(x => new PayChartItem
                {
                    Label = x.Label ?? "",
                    Count = x.Cnt,
                    Percent = x.Pct
                }).ToList()
            };
        }

        private record PayChartDbItem
        {
            public string? Label { get; set; }
            public long Cnt { get; set; }
            public double Pct { get; set; }
        }

        // ─────────────────────────────────────────────
        // TREND
        // ─────────────────────────────────────────────
        public async Task<TrendChartResponse> GetTrendAsync(TrendChartRequest r, CancellationToken ct = default)
        {
            var isTotal = string.Equals(r.Dimension?.Trim(), "total", StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Dimension?.Trim(), "all", StringComparison.OrdinalIgnoreCase);
            var dim = isTotal ? null : SafeDim(r.Dimension);
            var filter = BuildCommonFilter(r, "m");

            if (!isTotal && r.DimValues != null && r.DimValues.Count > 0)
                filter.AddList($"m.{dim}", "DimValues", r.DimValues);

            var isYear = string.Equals(r.Granularity?.Trim(), "year", StringComparison.OrdinalIgnoreCase);
            var selectDim = isTotal ? "'All'" : dim!;
            var groupDimPrefix = isTotal ? "" : $"{dim}, ";
            var orderDimPrefix = isTotal ? "" : $"{dim}, ";

            var sql = isYear
                ? $"""
                WITH ranked AS (
                    SELECT
                        {selectDim}                  AS series_label,
                        TRUNC(report_month, 'YYYY')  AS period,
                        report_month,
                        total_cards,
                        MAX(report_month) OVER (PARTITION BY TRUNC(report_month, 'YYYY')) AS max_m_in_year
                    FROM mv_card_portfolio m
                    {filter.WhereClause}
                )
                SELECT
                    series_label,
                    period,
                    SUM(total_cards) AS cnt
                FROM ranked
                WHERE report_month = max_m_in_year
                GROUP BY series_label, period
                ORDER BY series_label, period
                """
                : $"""
                SELECT
                    {selectDim}      AS series_label,
                    report_month     AS period,
                    SUM(total_cards) AS cnt
                FROM mv_card_portfolio m
                {filter.WhereClause}
                GROUP BY {groupDimPrefix}report_month
                ORDER BY {orderDimPrefix}period
                """;

            var rows = await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<TrendDbItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);

            var series = rows
                .GroupBy(x => x.Series_Label ?? "")
                .Select(g => new TrendSeries
                {
                    Label = g.Key,
                    Points = g.Select(x => new TrendPoint
                    {
                        Period = x.Period ?? DateTime.MinValue,
                        Count = x.Cnt ?? 0L
                    }).ToList()
                }).ToList();

            return new TrendChartResponse { Series = series };
        }

        private record TrendDbItem
        {
            public string? Series_Label { get; set; }
            public DateTime? Period { get; set; }
            public long? Cnt { get; set; }
        }

        // ─────────────────────────────────────────────
        // XY CHART
        // ─────────────────────────────────────────────
        public async Task<XyChartResponse> GetXyChartAsync(XyChartRequest r, CancellationToken ct = default)
        {
            var xDim = SafeDim(r.XDimension);
            var yDim = SafeDim(r.YDimension);

            if (xDim == yDim)
                throw new ArgumentException("X and Y cannot be same");

            var filter = BuildCommonFilter(r, "m");

            var sql = $"""
                WITH filtered AS (
                    SELECT *
                    FROM mv_card_portfolio m
                    {filter.WhereClause}
                ),
                latest_snap AS (
                    SELECT *
                    FROM filtered
                    WHERE report_month = (SELECT MAX(report_month) FROM filtered)
                )
                SELECT
                    {xDim}                AS x_label,
                    {yDim}                AS y_label,
                    SUM(total_cards)      AS cnt,
                    SUM(prev_total_cards) AS prev_cnt,
                    ROUND(
                        SUM(total_cards) * 100.0 /
                        NULLIF(SUM(SUM(total_cards)) OVER (PARTITION BY {xDim}), 0),
                    2) AS share_pct,
                    COALESCE(ROUND(
                        (SUM(total_cards) - SUM(prev_total_cards)) * 100.0 /
                        NULLIF(SUM(prev_total_cards), 0), 2), 0) AS mom_pct,
                    CASE WHEN SUM(total_cards) >= COALESCE(SUM(prev_total_cards), 0) THEN 1 ELSE 0 END AS mom_is_up
                FROM latest_snap
                GROUP BY {xDim}, {yDim}
                ORDER BY {xDim}, cnt DESC
                """;

            var rows = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<XyChartDbItem>(new CommandDefinition(
                    sql,
                    filter.Parameters,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct)).ToList();

            return new XyChartResponse
            {
                XLabels = rows.Select(x => x.X_Label ?? "").Distinct().OrderBy(x => x).ToList(),
                YLabels = rows.Select(x => x.Y_Label ?? "").Distinct().OrderBy(x => x).ToList(),
                Cells = rows.Select(x => new XyCell
                {
                    XLabel = x.X_Label ?? "",
                    YLabel = x.Y_Label ?? "",
                    Count = x.Cnt,
                    SharePct = x.Share_Pct,
                    MomPct = x.Mom_Pct,
                    MomIsUp = x.Mom_Is_Up == 1
                }).ToList()
            };
        }

        private record XyChartDbItem
        {
            public string? X_Label { get; set; }
            public string? Y_Label { get; set; }
            public long Cnt { get; set; }
            public double Share_Pct { get; set; }
            public double Mom_Pct { get; set; }
            public int Mom_Is_Up { get; set; }
        }
    }
}