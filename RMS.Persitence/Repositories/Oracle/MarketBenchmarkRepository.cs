using Dapper;
using Microsoft.Extensions.Configuration;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Persitence.Repositories.Oracle
{
    public class MarketBenchmarkRepository : OracleRepositoryBase, IMarketBenchmarkRepository
    {
        public MarketBenchmarkRepository(IConfiguration configuration) : base(configuration) { }

        private const string LatestNonEmptyBenchmarkMonthSubquery = """
            COALESCE(
                (SELECT MAX(REPORT_MONTH) FROM pg_mv_req7_benchmark WHERE BANK_TRANS_AMOUNT > 0 AND BANK_CARD_COUNT > 0),
                (SELECT MAX(REPORT_MONTH) FROM pg_mv_req7_benchmark WHERE BANK_TRANS_AMOUNT > 0 OR BANK_CARD_COUNT > 0),
                (SELECT MAX(REPORT_MONTH) FROM pg_mv_req7_benchmark)
            )
            """;

        private const string CellWeightExpr = """
            CASE
                WHEN SUM(b.BANK_CARD_COUNT) OVER (PARTITION BY b.REPORT_MONTH, b.BANK_NAME) > 0
                    THEN b.BANK_CARD_COUNT / SUM(b.BANK_CARD_COUNT) OVER (PARTITION BY b.REPORT_MONTH, b.BANK_NAME)
                ELSE 1.0 / NULLIF(COUNT(*) OVER (PARTITION BY b.REPORT_MONTH, b.BANK_NAME), 0)
            END
            """;

        private const string NormalizedCellCte = $"""
        WITH bank_issuing_monthly AS (
            SELECT
                REPORT_MONTH AS BIM_MONTH,
                BANK_NAME    AS BIM_BANK,
                SUM(TOTAL_AMOUNT) AS BANK_MONTH_AMOUNT,
                SUM(TOTAL_COUNT)  AS BANK_MONTH_COUNT
            FROM pg_mv_req8_sector_spend
            WHERE TRIM(TO_CHAR(IS_ISSUING)) = '1'
            GROUP BY REPORT_MONTH, BANK_NAME
        ),
        cell_base AS (
            SELECT
                b.REPORT_MONTH      AS CB_MONTH,
                b.BANK_NAME         AS CB_BANK,
                b.REGION_NAME_CLEAN AS CB_REGION,
                b.CARD_BRAND_NAME   AS CB_BRAND,
                b.PRODUCT_TYPE      AS CB_PRODUCT,
                b.BANK_CARD_COUNT   AS CB_CARDS,
                COALESCE(i.BANK_MONTH_AMOUNT, b.BANK_TRANS_AMOUNT)
                    * NVL({CellWeightExpr}, 0) AS CELL_TRANS_AMOUNT,
                ROUND(
                    COALESCE(i.BANK_MONTH_COUNT, b.BANK_TRANS_COUNT)
                    * NVL({CellWeightExpr}, 0)
                ) AS CELL_TRANS_COUNT
            FROM pg_mv_req7_benchmark b
            LEFT JOIN bank_issuing_monthly i
                ON i.BIM_MONTH = b.REPORT_MONTH
               AND i.BIM_BANK  = b.BANK_NAME
            WHERE ROWNUM > 0
        ),
        normalized_cells AS (
            SELECT
                CB_MONTH            AS REPORT_MONTH,
                CB_BANK             AS BANK_NAME,
                CB_REGION           AS REGION_NAME_CLEAN,
                CB_BRAND            AS CARD_BRAND_NAME,
                CB_PRODUCT          AS PRODUCT_TYPE,
                ROUND(CELL_TRANS_AMOUNT, 4) AS BANK_TRANS_AMOUNT,
                CELL_TRANS_COUNT    AS BANK_TRANS_COUNT,
                CB_CARDS            AS BANK_CARD_COUNT,
                ROUND(SUM(CELL_TRANS_AMOUNT) OVER (PARTITION BY CB_MONTH, CB_REGION, CB_BRAND, CB_PRODUCT), 4) AS MARKET_TOTAL_AMOUNT,
                SUM(CB_CARDS)   OVER (PARTITION BY CB_MONTH, CB_REGION, CB_BRAND, CB_PRODUCT) AS MARKET_TOTAL_CARDS
            FROM cell_base
            WHERE ROWNUM > 0
        )
        """;

        private const string SelectColumns = NormalizedCellCte + """

        SELECT
            REPORT_MONTH        AS ReportMonth,
            BANK_NAME           AS BankName,
            REGION_NAME_CLEAN   AS RegionNameClean,
            CARD_BRAND_NAME     AS CardBrandName,
            PRODUCT_TYPE        AS ProductType,
            BANK_TRANS_AMOUNT   AS BankTransAmount,
            BANK_TRANS_COUNT    AS BankTransCount,
            BANK_CARD_COUNT     AS BankCardCount,
            MARKET_TOTAL_AMOUNT AS MarketTotalAmount,
            MARKET_TOTAL_CARDS  AS MarketTotalCards
        FROM normalized_cells
        """;

        private Task<PagedResult<MarketBenchmark>> QueryAsync(
            string? bankName,
            DateTime? month,
            string? regionNameClean,
            PageRequest pageReq,
            CancellationToken ct)
        {
            var filter = new FilterBuilder()
                .AddString("BANK_NAME = :BankName", "BankName", bankName)
                .AddString("REGION_NAME_CLEAN = :Region", "Region", regionNameClean)
                .AddMonth("REPORT_MONTH", "Month", month);

            if (month is null)
                filter.AddRaw($"REPORT_MONTH = {LatestNonEmptyBenchmarkMonthSubquery}");

            return QueryPagedAsync<MarketBenchmark>(
                SelectColumns + $" {filter.WhereClause}",
                "ReportMonth DESC",
                pageReq,
                filter.Parameters,
                ct);
        }

        public Task<PagedResult<MarketBenchmark>> GetAllAsync(
            PageRequest pageReq, CancellationToken ct = default)
            => QueryAsync(null, null, null, pageReq, ct);

        public Task<PagedResult<MarketBenchmark>> GetByBankAsync(
            string bankName, PageRequest pageReq, CancellationToken ct = default)
            => QueryAsync(bankName, null, null, pageReq, ct);

        public Task<PagedResult<MarketBenchmark>> GetByMonthAsync(
            DateTime month, PageRequest pageReq, CancellationToken ct = default)
            => QueryAsync(null, month, null, pageReq, ct);

        public Task<PagedResult<MarketBenchmark>> GetByBankAndMonthAsync(
            string bankName, DateTime month, PageRequest pageReq, CancellationToken ct = default)
            => QueryAsync(bankName, month, null, pageReq, ct);

        public async Task<PagedResult<MarketBenchmark>> GetRankedByMonthAsync(
            DateTime month,
            PageRequest pageReq,
            string? regionNameClean = null,
            CancellationToken ct = default)
        {
            var filter = new FilterBuilder()
                .Add("REGION_NAME_CLEAN = :Region", "Region", regionNameClean)
                .AddMonth("REPORT_MONTH", "Month", month);

            var allSql = $"""
                {NormalizedCellCte}
                SELECT
                    REPORT_MONTH               AS ReportMonth,
                    BANK_NAME                  AS BankName,
                    NVL(MAX(REGION_NAME_CLEAN), 'ALL') AS RegionNameClean,
                    'ALL'                      AS CardBrandName,
                    'ALL'                      AS ProductType,
                    ROUND(SUM(BANK_TRANS_AMOUNT), 2) AS BankTransAmount,
                    SUM(BANK_TRANS_COUNT)      AS BankTransCount,
                    SUM(BANK_CARD_COUNT)       AS BankCardCount,
                    ROUND(SUM(SUM(BANK_TRANS_AMOUNT)) OVER (), 2) AS MarketTotalAmount,
                    SUM(SUM(BANK_CARD_COUNT)) OVER ()             AS MarketTotalCards,
                    DENSE_RANK() OVER (ORDER BY SUM(BANK_TRANS_AMOUNT) DESC) AS BankRank
                FROM normalized_cells
                {filter.WhereClause}
                GROUP BY REPORT_MONTH, BANK_NAME
                ORDER BY BankRank, BankName
                """;

            var rows = (await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<MarketBenchmark>(
                    new CommandDefinition(
                        allSql,
                        filter.Parameters,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct))
                .ToList();

            return new PagedResult<MarketBenchmark>
            {
                Items = rows.Skip((pageReq.Page - 1) * pageReq.PageSize)
                                 .Take(pageReq.PageSize),
                TotalCount = rows.Count,
                Page = pageReq.Page,
                PageSize = pageReq.PageSize
            };
        }

        public async Task<PagedResult<MarketBenchmark>> FilterAsync(
            MarketBenchmark f,
            PageRequest? pageReq = null,
            CancellationToken ct = default)
        {
            var dateFilter = new FilterBuilder()
                .AddMonth("b.REPORT_MONTH", "Month",
                    f.ReportMonth == default ? null : (DateTime?)f.ReportMonth);

            if (f.StartDate is not null)
                dateFilter.Add("b.REPORT_MONTH >= TRUNC(:StartDate, 'MM')", "StartDate",
                    new DateTime(f.StartDate.Value.Year, f.StartDate.Value.Month, 1));

            if (f.EndDate is not null)
                dateFilter.Add("b.REPORT_MONTH <= TRUNC(:EndDate, 'MM')", "EndDate",
                    new DateTime(f.EndDate.Value.Year, f.EndDate.Value.Month, 1));

            if (f.ReportMonth == default && f.StartDate is null && f.EndDate is null)
                dateFilter.AddRaw($"b.REPORT_MONTH = {LatestNonEmptyBenchmarkMonthSubquery}");

            var dimFilter = new FilterBuilder()
                .AddString("WM_BANK = :BankName", "BankName", f.BankName)
                .AddString("WM_REGION = :Region", "Region", f.RegionNameClean)
                .AddString("WM_BRAND = :CardBrand", "CardBrand", f.CardBrandName)
                .AddString("WM_PRODUCT = :ProductType", "ProductType", f.ProductType);

            var allParams = new DynamicParameters();
            allParams.AddDynamicParams(dateFilter.Parameters);
            allParams.AddDynamicParams(dimFilter.Parameters);

            if (pageReq is not null)
            {
                var pagedDimFilter = new FilterBuilder()
                    .AddString("b.BANK_NAME = :BankName", "BankName", f.BankName)
                    .AddString("b.REGION_NAME_CLEAN = :Region", "Region", f.RegionNameClean)
                    .AddString("b.CARD_BRAND_NAME = :CardBrand", "CardBrand", f.CardBrandName)
                    .AddString("b.PRODUCT_TYPE = :ProductType", "ProductType", f.ProductType);

                var pagedSql = $"""
                    {NormalizedCellCte}
                    SELECT
                        b.REPORT_MONTH        AS ReportMonth,
                        b.BANK_NAME           AS BankName,
                        b.REGION_NAME_CLEAN   AS RegionNameClean,
                        b.CARD_BRAND_NAME     AS CardBrandName,
                        b.PRODUCT_TYPE        AS ProductType,
                        b.BANK_TRANS_AMOUNT   AS BankTransAmount,
                        b.BANK_TRANS_COUNT    AS BankTransCount,
                        b.BANK_CARD_COUNT     AS BankCardCount,
                        b.MARKET_TOTAL_AMOUNT AS MarketTotalAmount,
                        b.MARKET_TOTAL_CARDS  AS MarketTotalCards
                    FROM normalized_cells b
                    {dateFilter.WhereClause}
                    {(pagedDimFilter.WhereClause.Length > 0 ? (dateFilter.WhereClause.Length > 0 ? "AND " + pagedDimFilter.WhereClause[6..] : pagedDimFilter.WhereClause) : "")}
                    """;

                return await QueryPagedAsync<MarketBenchmark>(
                    pagedSql,
                    "ReportMonth DESC",
                    pageReq,
                    allParams,
                    ct);
            }

            var aggSql = $"""
                WITH bank_issuing_monthly AS (
                    SELECT
                        REPORT_MONTH      AS BIM_MONTH,
                        BANK_NAME         AS BIM_BANK,
                        SUM(TOTAL_AMOUNT) AS BANK_MONTH_AMOUNT,
                        SUM(TOTAL_COUNT)  AS BANK_MONTH_COUNT
                    FROM pg_mv_req8_sector_spend
                    WHERE TRIM(TO_CHAR(IS_ISSUING)) = '1'
                    GROUP BY REPORT_MONTH, BANK_NAME
                ),
                filtered_months AS (
                    SELECT
                        b.REPORT_MONTH      AS FM_MONTH,
                        b.BANK_NAME         AS FM_BANK,
                        b.REGION_NAME_CLEAN AS FM_REGION,
                        b.CARD_BRAND_NAME   AS FM_BRAND,
                        b.PRODUCT_TYPE      AS FM_PRODUCT,
                        b.BANK_CARD_COUNT   AS FM_CARDS,
                        NVL(
                            MAX(CASE WHEN b.BANK_CARD_COUNT > 0 THEN b.REPORT_MONTH END) OVER (),
                            MAX(b.REPORT_MONTH) OVER ()
                        ) AS LATEST_MONTH,
                        COALESCE(i.BANK_MONTH_AMOUNT, b.BANK_TRANS_AMOUNT)
                            * NVL({CellWeightExpr}, 0) AS CELL_TRANS_AMOUNT,
                        ROUND(
                            COALESCE(i.BANK_MONTH_COUNT, b.BANK_TRANS_COUNT)
                            * NVL({CellWeightExpr}, 0)
                        ) AS CELL_TRANS_COUNT
                    FROM pg_mv_req7_benchmark b
                    LEFT JOIN bank_issuing_monthly i
                        ON i.BIM_MONTH = b.REPORT_MONTH
                       AND i.BIM_BANK  = b.BANK_NAME
                    {dateFilter.WhereClause}
                ),
                agg_cells AS (
                    SELECT
                        MAX(FM_MONTH)                                                              AS AC_MONTH,
                        FM_BANK                                                                    AS AC_BANK,
                        FM_REGION                                                                  AS AC_REGION,
                        FM_BRAND                                                                   AS AC_BRAND,
                        FM_PRODUCT                                                                 AS AC_PRODUCT,
                        SUM(CELL_TRANS_AMOUNT)                                                     AS AC_BANK_AMOUNT,
                        SUM(CELL_TRANS_COUNT)                                                      AS AC_BANK_COUNT,
                        SUM(CASE WHEN FM_MONTH = LATEST_MONTH THEN FM_CARDS ELSE 0 END)            AS AC_BANK_CARDS
                    FROM filtered_months
                    WHERE ROWNUM > 0
                    GROUP BY
                        FM_BANK,
                        FM_REGION,
                        FM_BRAND,
                        FM_PRODUCT
                ),
                with_market AS (
                    SELECT
                        AC_MONTH       AS WM_MONTH,
                        AC_BANK        AS WM_BANK,
                        AC_REGION      AS WM_REGION,
                        AC_BRAND       AS WM_BRAND,
                        AC_PRODUCT     AS WM_PRODUCT,
                        ROUND(AC_BANK_AMOUNT, 4) AS WM_BANK_AMOUNT,
                        AC_BANK_COUNT  AS WM_BANK_COUNT,
                        AC_BANK_CARDS  AS WM_BANK_CARDS,
                        ROUND(SUM(AC_BANK_AMOUNT) OVER (PARTITION BY AC_REGION, AC_BRAND, AC_PRODUCT), 4) AS WM_MARKET_AMOUNT,
                        SUM(AC_BANK_CARDS) OVER (PARTITION BY AC_REGION, AC_BRAND, AC_PRODUCT)            AS WM_MARKET_CARDS
                    FROM agg_cells
                    WHERE ROWNUM > 0
                )
                SELECT
                    WM_MONTH         AS ReportMonth,
                    WM_BANK          AS BankName,
                    WM_REGION        AS RegionNameClean,
                    WM_BRAND         AS CardBrandName,
                    WM_PRODUCT       AS ProductType,
                    WM_BANK_AMOUNT   AS BankTransAmount,
                    WM_BANK_COUNT    AS BankTransCount,
                    WM_BANK_CARDS    AS BankCardCount,
                    WM_MARKET_AMOUNT AS MarketTotalAmount,
                    WM_MARKET_CARDS  AS MarketTotalCards
                FROM with_market
                {(dimFilter.WhereClause.Length > 0 ? dimFilter.WhereClause + " AND ROWNUM > 0" : "WHERE ROWNUM > 0")}
                ORDER BY WM_BANK_AMOUNT DESC
                """;
            var items = (await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<MarketBenchmark>(
                    new CommandDefinition(
                        aggSql,
                        allParams,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct)).ToList();

            return new PagedResult<MarketBenchmark>
            {
                Items = items,
                TotalCount = items.Count,
                Page = 1,
                PageSize = items.Count > 0 ? items.Count : 1
            };
        }

        public async Task<IEnumerable<MarketBenchmarkTrend>> GetTrendAsync(
            string bankName, CancellationToken ct = default)
        {
            const string sql = """
                WITH bank_issuing AS (
                    SELECT
                        REPORT_MONTH,
                        BANK_NAME,
                        SUM(TOTAL_AMOUNT) AS BANK_AMOUNT
                    FROM pg_mv_req8_sector_spend
                    WHERE TRIM(TO_CHAR(IS_ISSUING)) = '1'
                    GROUP BY REPORT_MONTH, BANK_NAME
                ),
                tx_shares AS (
                    SELECT
                        REPORT_MONTH,
                        BANK_NAME,
                        BANK_AMOUNT,
                        SUM(BANK_AMOUNT) OVER (PARTITION BY REPORT_MONTH) AS MARKET_AMOUNT
                    FROM bank_issuing
                ),
                card_shares AS (
                    SELECT
                        REPORT_MONTH,
                        BANK_NAME,
                        SUM(BANK_CARD_COUNT) AS BANK_CARDS,
                        SUM(SUM(BANK_CARD_COUNT)) OVER (PARTITION BY REPORT_MONTH) AS MARKET_CARDS
                    FROM pg_mv_req7_benchmark
                    GROUP BY REPORT_MONTH, BANK_NAME
                )
                SELECT
                    c.REPORT_MONTH AS Month,
                    NVL(ROUND(t.BANK_AMOUNT / NULLIF(t.MARKET_AMOUNT, 0) * 100, 2), 0) AS MarketSharePct,
                    NVL(ROUND(c.BANK_CARDS  / NULLIF(c.MARKET_CARDS, 0)  * 100, 2), 0) AS CardSharePct
                FROM card_shares c
                LEFT JOIN tx_shares t
                    ON t.REPORT_MONTH = c.REPORT_MONTH
                   AND t.BANK_NAME    = c.BANK_NAME
                WHERE c.BANK_NAME = :BankName
                ORDER BY c.REPORT_MONTH
                """;

            return await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<MarketBenchmarkTrend>(
                    new CommandDefinition(
                        sql,
                        new { BankName = bankName },
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);
        }
    }
}