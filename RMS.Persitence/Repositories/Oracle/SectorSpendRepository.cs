using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Persitence.Repositories.Oracle
{
    public class SectorSpendRepository : OracleRepositoryBase, ISectorSpendRepository
    {
        private static bool _banksTableMissing;
        private static bool _mccGroupsTableMissing;

        private static List<(string Hash, string Name)>? _cachedBanks;
        private static DateTime _banksCacheExpiry = DateTime.MinValue;
        private static readonly SemaphoreSlim _banksLock = new(1, 1);

        private static List<(string Hash, string Name)>? _cachedMccGroups;
        private static DateTime _mccGroupsCacheExpiry = DateTime.MinValue;
        private static readonly SemaphoreSlim _mccGroupsLock = new(1, 1);

        public static void ClearCache()
        {
            _banksCacheExpiry = DateTime.MinValue;
            Volatile.Write(ref _cachedBanks, null);
            _mccGroupsCacheExpiry = DateTime.MinValue;
            Volatile.Write(ref _cachedMccGroups, null);
        }

        public SectorSpendRepository(IConfiguration configuration) : base(configuration) { }

        private const string SelectColumns = """
        SELECT
            REPORT_MONTH                        AS ReportMonth,
            BANK_NAME                           AS BankName,
            MCC_GROUP                           AS MccGroup,
            MCC                                 AS Mcc,
            SOURCE_CITY                         AS SourceCity,
            SOURCE_CITY_CATEGORY                AS SourceCityCategory,
            SOURCE_CHANNEL                      AS SourceChannel,
            OPERATION_TYPE                      AS OperationType,
            SOURCE_COUNTRY_CATEGORY             AS SourceCountryCategory,
            CASE WHEN TRIM(TO_CHAR(IS_ACQUIRING)) = '1' THEN 1 WHEN TRIM(TO_CHAR(IS_ACQUIRING)) = '0' THEN 0 ELSE NULL END AS IsAcquiring,
            CASE WHEN TRIM(TO_CHAR(IS_ISSUING)) = '1' THEN 1 WHEN TRIM(TO_CHAR(IS_ISSUING)) = '0' THEN 0 ELSE NULL END     AS IsIssuing,
            TOTAL_AMOUNT                        AS TotalAmount,
            TOTAL_COUNT                         AS TotalCount,
            TOTAL_LOCAL_AMOUNT                  AS TotalLocalAmount,
            AVG_TICKET                          AS AvgTicket,
            LOCAL_RATIO_PCT                     AS LocalRatioPct,
            SECTOR_MARKET_SHARE_PCT             AS SectorMarketSharePct
        FROM pg_mv_req8_sector_spend
        """;

        private async Task<PagedResult<SectorSpend>> QueryAsync(
            string? bankName,
            DateTime? month,
            string? mccGroup,
            string? sourceChannel,
            string? operationType,
            string? sourceCityCategory,
            string? sourceCountryCategory,
            int? isAcquiring,
            int? isIssuing,
            PageRequest? pageReq,
            CancellationToken ct,
            DateTime? startDate = null,
            DateTime? endDate = null)
        {
            var effectiveIsIssuing = (isIssuing is null && isAcquiring is null) ? 1 : isIssuing;

            var filter = new FilterBuilder()
                .AddString("BANK_NAME = :BankName", "BankName", bankName)
                .AddString("MCC_GROUP = :MccGroup", "MccGroup", mccGroup)
                .AddString("SOURCE_CHANNEL = :SourceChannel", "SourceChannel", sourceChannel)
                .AddString("OPERATION_TYPE = :OperationType", "OperationType", operationType)
                .AddString("SOURCE_CITY_CATEGORY = :CityCategory", "CityCategory", sourceCityCategory)
                .AddString("SOURCE_COUNTRY_CATEGORY = :CountryCategory", "CountryCategory", sourceCountryCategory)
                .AddString("TRIM(TO_CHAR(IS_ACQUIRING)) = :IsAcquiring", "IsAcquiring", isAcquiring?.ToString())
                .AddString("TRIM(TO_CHAR(IS_ISSUING)) = :IsIssuing", "IsIssuing", effectiveIsIssuing?.ToString())
                .AddDateMonth("REPORT_MONTH", "Month", month);

            if (startDate is not null)
                filter.AddDate("REPORT_MONTH >= TRUNC(:StartDate, 'MM')", "StartDate",
                    new DateTime(startDate.Value.Year, startDate.Value.Month, 1));

            if (endDate is not null)
                filter.AddDate("REPORT_MONTH <= TRUNC(:EndDate, 'MM')", "EndDate",
                    new DateTime(endDate.Value.Year, endDate.Value.Month, 1));

            if (pageReq is not null && month is null && startDate is null && endDate is null)
                filter.AddRaw("REPORT_MONTH = (SELECT MAX(REPORT_MONTH) FROM pg_mv_req8_sector_spend)");

            var baseSql = SelectColumns + $" {filter.WhereClause}";

            if (pageReq is not null)
            {
                return await QueryPagedAsync<SectorSpend>(
                    baseSql,
                    "ReportMonth DESC, MccGroup",
                    pageReq,
                    filter.Parameters,
                    ct);
            }

            var aggSql = $"""
                SELECT
                    MAX(REPORT_MONTH)                                                   AS ReportMonth,
                    BANK_NAME                                                           AS BankName,
                    MCC_GROUP                                                           AS MccGroup,
                    MAX(MCC)                                                            AS Mcc,
                    SOURCE_CITY                                                         AS SourceCity,
                    SOURCE_CITY_CATEGORY                                                AS SourceCityCategory,
                    SOURCE_CHANNEL                                                      AS SourceChannel,
                    OPERATION_TYPE                                                      AS OperationType,
                    SOURCE_COUNTRY_CATEGORY                                             AS SourceCountryCategory,
                    CASE WHEN TRIM(TO_CHAR(IS_ACQUIRING)) = '1' THEN 1 WHEN TRIM(TO_CHAR(IS_ACQUIRING)) = '0' THEN 0 ELSE NULL END AS IsAcquiring,
                    CASE WHEN TRIM(TO_CHAR(IS_ISSUING)) = '1' THEN 1 WHEN TRIM(TO_CHAR(IS_ISSUING)) = '0' THEN 0 ELSE NULL END     AS IsIssuing,
                    SUM(TOTAL_AMOUNT)                                                   AS TotalAmount,
                    SUM(TOTAL_COUNT)                                                    AS TotalCount,
                    SUM(TOTAL_LOCAL_AMOUNT)                                             AS TotalLocalAmount,
                    ROUND(SUM(TOTAL_AMOUNT) / NULLIF(SUM(TOTAL_COUNT), 0), 2)           AS AvgTicket,
                    ROUND(SUM(TOTAL_LOCAL_AMOUNT) / NULLIF(SUM(TOTAL_AMOUNT), 0) * 100, 2) AS LocalRatioPct,
                    ROUND(RATIO_TO_REPORT(SUM(TOTAL_AMOUNT)) OVER () * 100, 4)          AS SectorMarketSharePct
                FROM pg_mv_req8_sector_spend
                {filter.WhereClause}
                GROUP BY
                    BANK_NAME,
                    MCC_GROUP,
                    SOURCE_CITY,
                    SOURCE_CITY_CATEGORY,
                    SOURCE_CHANNEL,
                    OPERATION_TYPE,
                    SOURCE_COUNTRY_CATEGORY,
                    CASE WHEN TRIM(TO_CHAR(IS_ACQUIRING)) = '1' THEN 1 WHEN TRIM(TO_CHAR(IS_ACQUIRING)) = '0' THEN 0 ELSE NULL END,
                    CASE WHEN TRIM(TO_CHAR(IS_ISSUING)) = '1' THEN 1 WHEN TRIM(TO_CHAR(IS_ISSUING)) = '0' THEN 0 ELSE NULL END
                ORDER BY SUM(TOTAL_AMOUNT) DESC
                """;
            var items = (await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<SectorSpend>(
                    new CommandDefinition(
                        aggSql,
                        filter.Parameters,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct)).ToList();

            return new PagedResult<SectorSpend>
            {
                Items = items,
                TotalCount = items.Count,
                Page = 1,
                PageSize = items.Count > 0 ? items.Count : 1
            };
        }

        public Task<PagedResult<SectorSpend>> GetAllAsync(
            PageRequest pageReq, CancellationToken ct = default)
            => QueryAsync(null, null, null, null, null, null, null, null, null, pageReq, ct);

        public Task<PagedResult<SectorSpend>> GetByBankAsync(
            string bankName, PageRequest pageReq, CancellationToken ct = default)
            => QueryAsync(bankName, null, null, null, null, null, null, null, null, pageReq, ct);

        public Task<PagedResult<SectorSpend>> GetByBankAndMonthAsync(
            string bankName, DateTime month, PageRequest pageReq, CancellationToken ct = default)
            => QueryAsync(bankName, month, null, null, null, null, null, null, null, pageReq, ct);

        public Task<PagedResult<SectorSpend>> GetByMccGroupAsync(
            string mccGroup, PageRequest pageReq, CancellationToken ct = default)
            => QueryAsync(null, null, mccGroup, null, null, null, null, null, null, pageReq, ct);

        public Task<PagedResult<SectorSpend>> FilterAsync(
            SectorSpend f, PageRequest? pageReq = null, CancellationToken ct = default)
            => QueryAsync(
                f.BankName,
                f.ReportMonth == default ? null : f.ReportMonth,
                f.MccGroup,
                f.SourceChannel,
                f.OperationType,
                f.SourceCityCategory,
                f.SourceCountryCategory,
                f.IsAcquiring,
                f.IsIssuing,
                pageReq,
                ct,
                f.StartDate,
                f.EndDate);

        public async Task<IEnumerable<SectorSpendTrend>> GetTrendAsync(
            string bankName, string mccGroup, CancellationToken ct = default)
        {
            var filter = new FilterBuilder()
                .Add("BANK_NAME = :BankName", "BankName", bankName)
                .Add("MCC_GROUP = :MccGroup", "MccGroup", mccGroup)
                .AddRaw("TRIM(TO_CHAR(IS_ISSUING)) = '1'");

            var sql = $"""
            SELECT
                REPORT_MONTH                                                AS ReportMonth,
                SUM(TOTAL_AMOUNT)                                           AS TotalAmount,
                SUM(TOTAL_COUNT)                                            AS TotalCount,
                ROUND(SUM(TOTAL_AMOUNT) / NULLIF(SUM(TOTAL_COUNT), 0), 2)   AS AvgTicket,
                ROUND(AVG(SECTOR_MARKET_SHARE_PCT), 2)                      AS SectorMarketSharePct
            FROM pg_mv_req8_sector_spend
            {filter.WhereClause}
            GROUP BY REPORT_MONTH
            ORDER BY REPORT_MONTH
            """;

            return await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<SectorSpendTrend>(
                    new CommandDefinition(
                        sql,
                        filter.Parameters,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);
        }

        public async Task<IEnumerable<(string Hash, string Name)>> GetDistinctBanksAsync(CancellationToken ct = default)
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedBanks is not null && DateTime.UtcNow < _banksCacheExpiry)
                return _cachedBanks;

            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await _banksLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled && _cachedBanks is not null && DateTime.UtcNow < _banksCacheExpiry)
                    return _cachedBanks;

                const string sqlWithJoin = """
                SELECT DISTINCT
                    s.bank_name AS Hash,
                    COALESCE(b.bank_name, s.bank_name) AS Name
                FROM (
                    SELECT DISTINCT bank_name FROM pg_mv_req1_forecast_input WHERE bank_name IS NOT NULL
                    UNION ALL
                    SELECT DISTINCT bank_name FROM pg_mv_req5_world_map WHERE bank_name IS NOT NULL
                    UNION ALL
                    SELECT DISTINCT bank_name FROM pg_mv_req4_az_map WHERE bank_name IS NOT NULL
                    UNION ALL
                    SELECT DISTINCT bank_name FROM pg_mv_req7_benchmark WHERE bank_name IS NOT NULL
                    UNION ALL
                    SELECT DISTINCT bank_name FROM pg_mv_req8_sector_spend WHERE bank_name IS NOT NULL
                ) s
                LEFT JOIN banks b ON b.bank_hash = s.bank_name
                ORDER BY Name
                """;

                const string fallbackSql = """
                SELECT DISTINCT
                    s.bank_name AS Hash,
                    s.bank_name AS Name
                FROM (
                    SELECT DISTINCT bank_name FROM pg_mv_req1_forecast_input WHERE bank_name IS NOT NULL
                    UNION ALL
                    SELECT DISTINCT bank_name FROM pg_mv_req5_world_map WHERE bank_name IS NOT NULL
                    UNION ALL
                    SELECT DISTINCT bank_name FROM pg_mv_req4_az_map WHERE bank_name IS NOT NULL
                    UNION ALL
                    SELECT DISTINCT bank_name FROM pg_mv_req7_benchmark WHERE bank_name IS NOT NULL
                    UNION ALL
                    SELECT DISTINCT bank_name FROM pg_mv_req8_sector_spend WHERE bank_name IS NOT NULL
                ) s
                ORDER BY Name
                """;

                List<(string Hash, string Name)> result;

                if (_banksTableMissing)
                {
                    result = (await ExecuteReadWithRetryAsync(
                        conn => conn.QueryAsync<(string Hash, string Name)>(
                            new CommandDefinition(
                                fallbackSql,
                                commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                                cancellationToken: ct)),
                        ct)).ToList();
                }
                else
                {
                    try
                    {
                        result = (await ExecuteReadWithRetryAsync(
                            conn => conn.QueryAsync<(string Hash, string Name)>(
                                new CommandDefinition(
                                    sqlWithJoin,
                                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                                    cancellationToken: ct)),
                            ct)).ToList();
                    }
                    catch (OracleException ex) when (ex.Number == 942)
                    {
                        _banksTableMissing = true;
                        result = (await ExecuteReadWithRetryAsync(
                            conn => conn.QueryAsync<(string Hash, string Name)>(
                                new CommandDefinition(
                                    fallbackSql,
                                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                                    cancellationToken: ct)),
                            ct)).ToList();
                    }
                }

                if (OracleRepositoryBase.StaticCacheEnabled)
                {
                    _cachedBanks = result;
                    _banksCacheExpiry = DateTime.UtcNow.AddHours(20);
                }
                return result;
            }
            finally
            {
                if (acquired)
                    _banksLock.Release();
            }
        }

        public async Task<IEnumerable<(string Hash, string Name)>> GetDistinctMccGroupsAsync(CancellationToken ct = default)
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedMccGroups is not null && DateTime.UtcNow < _mccGroupsCacheExpiry)
                return _cachedMccGroups;

            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await _mccGroupsLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled && _cachedMccGroups is not null && DateTime.UtcNow < _mccGroupsCacheExpiry)
                    return _cachedMccGroups;

                const string sqlWithJoin = """
                SELECT DISTINCT 
                    s.mcc_group AS Hash,
                    COALESCE(m.mcc_name, s.mcc_group) AS Name
                FROM (
                    SELECT DISTINCT mcc_group FROM pg_mv_req1_forecast_input WHERE mcc_group IS NOT NULL
                    UNION
                    SELECT DISTINCT mcc_group FROM pg_mv_req8_sector_spend WHERE mcc_group IS NOT NULL
                ) s
                LEFT JOIN mcc_groups m ON m.mcc_hash = s.mcc_group
                ORDER BY Name
                """;

                const string fallbackSql = """
                SELECT DISTINCT 
                    s.mcc_group AS Hash,
                    s.mcc_group AS Name
                FROM (
                    SELECT DISTINCT mcc_group FROM pg_mv_req1_forecast_input WHERE mcc_group IS NOT NULL
                    UNION
                    SELECT DISTINCT mcc_group FROM pg_mv_req8_sector_spend WHERE mcc_group IS NOT NULL
                ) s
                ORDER BY Name
                """;

                List<(string Hash, string Name)> result;

                if (_mccGroupsTableMissing)
                {
                    result = (await ExecuteReadWithRetryAsync(
                        conn => conn.QueryAsync<(string Hash, string Name)>(
                            new CommandDefinition(
                                fallbackSql,
                                commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                                cancellationToken: ct)),
                        ct)).ToList();
                }
                else
                {
                    try
                    {
                        result = (await ExecuteReadWithRetryAsync(
                            conn => conn.QueryAsync<(string Hash, string Name)>(
                                new CommandDefinition(
                                    sqlWithJoin,
                                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                                    cancellationToken: ct)),
                            ct)).ToList();
                    }
                    catch (OracleException ex) when (ex.Number == 942)
                    {
                        _mccGroupsTableMissing = true;
                        result = (await ExecuteReadWithRetryAsync(
                            conn => conn.QueryAsync<(string Hash, string Name)>(
                                new CommandDefinition(
                                    fallbackSql,
                                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                                    cancellationToken: ct)),
                            ct)).ToList();
                    }
                }

                if (OracleRepositoryBase.StaticCacheEnabled)
                {
                    _cachedMccGroups = result;
                    _mccGroupsCacheExpiry = DateTime.UtcNow.AddHours(20);
                }
                return result;
            }
            finally
            {
                if (acquired)
                    _mccGroupsLock.Release();
            }
        }
    }
}