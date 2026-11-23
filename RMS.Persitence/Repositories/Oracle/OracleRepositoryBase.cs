using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle;
using System.Collections.Concurrent;
using System.Data;

namespace RMS.Persitence.Repositories.Oracle
{
    public static class OracleConnectionFactory
    {
        public const int DefaultFetchSizeBytes = 4 * 1024 * 1024;
        public const int DefaultCommandTimeoutSeconds = 120;

        private static readonly ConcurrentDictionary<string, string> _normalizedCache = new(StringComparer.Ordinal);

        public static string NormalizeConnectionString(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return raw;

            return _normalizedCache.GetOrAdd(raw, static connStr =>
            {
                try
                {
                    var csb = new OracleConnectionStringBuilder(connStr);
                    if (!ContainsKey(connStr, "Pooling")) csb.Pooling = true;
                    if (!ContainsKey(connStr, "Min Pool Size")) csb.MinPoolSize = 5;
                    if (!ContainsKey(connStr, "Max Pool Size")) csb.MaxPoolSize = 100;
                    if (!ContainsKey(connStr, "Incr Pool Size")) csb.IncrPoolSize = 5;
                    if (!ContainsKey(connStr, "Decr Pool Size")) csb.DecrPoolSize = 2;
                    if (!ContainsKey(connStr, "Connection Timeout")) csb.ConnectionTimeout = 30;
                    if (!ContainsKey(connStr, "Statement Cache Size")) csb.StatementCacheSize = 50;
                    if (!ContainsKey(connStr, "Self Tuning")) csb.SelfTuning = true;
                    return csb.ConnectionString;
                }
                catch
                {
                    return connStr;
                }
            });
        }

        public static OracleConnection Create(string rawConnectionString)
        {
            var conn = new OracleConnection(NormalizeConnectionString(rawConnectionString))
            {
                FetchSize = DefaultFetchSizeBytes,
                CommandTimeout = DefaultCommandTimeoutSeconds
            };
            return conn;
        }

        private static bool ContainsKey(string connStr, string key) =>
            connStr.Contains(key, StringComparison.OrdinalIgnoreCase);
    }

    public abstract class OracleRepositoryBase
    {
        public static volatile bool StaticCacheEnabled = true;

        private readonly string _connectionString;

        protected OracleRepositoryBase(IConfiguration configuration)
        {
            var raw = configuration.GetConnectionString("OracleConnection")
                ?? configuration.GetConnectionString("PostgreSqlConnection")
                ?? throw new InvalidOperationException("Oracle connection tapılmadı");
            _connectionString = OracleConnectionFactory.NormalizeConnectionString(raw);
        }

        protected IDbConnection CreateConnection() => CreateOracleConnection();

        protected OracleConnection CreateOracleConnection() =>
            OracleConnectionFactory.Create(_connectionString);

        public static void ClearAllStaticCaches()
        {
            AcquiringDeviceRepository.ClearCache();
            AzMapRepository.ClearCache();
            WorldMapRepository.ClearCache();
            CardDashboardRepository.ClearCache();
            RMS.Persistence.Repositories.Cards.CardPortfolioRepository.ClearCache();
            DevicesRepository.ClearCache();
            SectorSpendRepository.ClearCache();
        }

        protected async Task<PagedResult<T>> QueryPagedAsync<T>(
            string baseSql,
            string orderBy,
            PageRequest pageReq,
            DynamicParameters? param,
            CancellationToken ct)
        {
            var countSql = $"SELECT COUNT(*) FROM ({baseSql}) t_count";

            var pagedSql = $"""
    SELECT * FROM ({baseSql}) t_paged
    ORDER BY {orderBy}
    OFFSET :Offset ROWS FETCH NEXT :PageSize ROWS ONLY
    """;

            var dynParam = new DynamicParameters(param);
            dynParam.Add("Offset", (pageReq.Page - 1) * pageReq.PageSize);
            dynParam.Add("PageSize", pageReq.PageSize);

            using var countConn = CreateOracleConnection();
            using var pageConn = CreateOracleConnection();

            var countTask = countConn.ExecuteScalarAsync<int>(
                new CommandDefinition(
                    countSql,
                    param,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct));

            var itemsTask = pageConn.QueryAsync<T>(
                new CommandDefinition(
                    pagedSql,
                    dynParam,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct));

            await Task.WhenAll(countTask, itemsTask);

            return new PagedResult<T>
            {
                Items = await itemsTask,
                TotalCount = await countTask,
                Page = pageReq.Page,
                PageSize = pageReq.PageSize
            };
        }
    }
}