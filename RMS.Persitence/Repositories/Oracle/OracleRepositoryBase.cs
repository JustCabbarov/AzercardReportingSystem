using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Observability;
using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace RMS.Persitence.Repositories.Oracle
{
    public static class OracleConnectionFactory
    {
        public const int DefaultFetchSizeBytes = 4 * 1024 * 1024;
        // Nginx proxy_read_timeout = 120s. Keeping CommandTimeout at 90s leaves headroom
        // for lock wait (10s), transient read retry, and response serialization/compression.
        public const int DefaultCommandTimeoutSeconds = 90;
        public const int SlowSqlThresholdMs = 2000;
        public const int DefaultMaxConcurrentQueries = 12;
        public const int DefaultAcquiringParallelDegree = 4;

        private static int _acquiringParallelDegree = ResolveIntConfig(
            null,
            "Oracle:AcquiringParallelDegree",
            "ORACLE_ACQUIRING_PARALLEL_DEGREE",
            DefaultAcquiringParallelDegree,
            0,
            16);

        private static SemaphoreSlim? _queryConcurrencyGate = CreateConcurrencyGate(ResolveIntConfig(
            null,
            "Oracle:MaxConcurrentQueries",
            "ORACLE_MAX_CONCURRENT_QUERIES",
            DefaultMaxConcurrentQueries,
            0,
            100));

        public static int AcquiringParallelDegree => Volatile.Read(ref _acquiringParallelDegree);

        public static void Configure(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var parallelDegree = ResolveIntConfig(
                configuration,
                "Oracle:AcquiringParallelDegree",
                "ORACLE_ACQUIRING_PARALLEL_DEGREE",
                DefaultAcquiringParallelDegree,
                0,
                16);
            Volatile.Write(ref _acquiringParallelDegree, parallelDegree);

            var maxConcurrent = ResolveIntConfig(
                configuration,
                "Oracle:MaxConcurrentQueries",
                "ORACLE_MAX_CONCURRENT_QUERIES",
                DefaultMaxConcurrentQueries,
                0,
                100);
            Volatile.Write(ref _queryConcurrencyGate, CreateConcurrencyGate(maxConcurrent));
        }

        private static SemaphoreSlim? CreateConcurrencyGate(int maxConcurrent)
            => maxConcurrent > 0 ? new SemaphoreSlim(maxConcurrent, maxConcurrent) : null;

        private static int ResolveIntConfig(
            IConfiguration? configuration,
            string configKey,
            string envKey,
            int defaultValue,
            int minValue,
            int maxValue)
        {
            var raw = configuration?[configKey] ?? Environment.GetEnvironmentVariable(envKey);
            if (!int.TryParse(raw, out var parsed))
                return defaultValue;

            return Math.Clamp(parsed, minValue, maxValue);
        }

        /// <summary>
        /// Optional delegate wired by Presentation layer: (isWarning, message).
        /// Keeps RMS.Persitence independent from Serilog.
        /// </summary>
        public static Action<bool, string>? TelemetryLogger { get; set; }

        private static readonly ConcurrentDictionary<string, string> _normalizedCache = new(StringComparer.Ordinal);

        static OracleConnectionFactory()
        {
            // TcpConnectTimeout bounds initial TCP handshake; DisableOOB prevents firewalls
            // from dropping out-of-band break packets during CommandTimeout cancellation.
            // Note: ODP.NET 23.26.100 has no SqlNetRecvTimeout C# property; RECV_TIMEOUT
            // must be configured via TNS descriptor in server .env / sqlnet.ora.
            OracleConfiguration.TcpConnectTimeout = 15;
            OracleConfiguration.DisableOOB = true;
        }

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
                    // MinPoolSize=0 avoids retaining overnight idle sockets that firewalls silently drop.
                    if (!ContainsKey(connStr, "Min Pool Size")) csb.MinPoolSize = 0;
                    if (!ContainsKey(connStr, "Max Pool Size")) csb.MaxPoolSize = 100;
                    if (!ContainsKey(connStr, "Incr Pool Size")) csb.IncrPoolSize = 5;
                    if (!ContainsKey(connStr, "Decr Pool Size")) csb.DecrPoolSize = 2;
                    if (!ContainsKey(connStr, "Connection Timeout")) csb.ConnectionTimeout = 20;
                    // ConnectionLifeTime + ValidateConnection discard aged/dead sockets at checkout (~1-5ms ping trade-off).
                    if (!ContainsKey(connStr, "Connection Lifetime")) csb.ConnectionLifeTime = 300;
                    if (!ContainsKey(connStr, "Validate Connection")) csb.ValidateConnection = true;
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
                CommandTimeout = DefaultCommandTimeoutSeconds,
                KeepAlive = true,
                KeepAliveTime = 60,
                KeepAliveInterval = 10
            };
            return conn;
        }

        public static bool IsTransientConnectionError(OracleException ex) =>
            ex.Number is 12537 or 12570 or 3113 or 3114 or 3135;

        /// <summary>
        /// Executes a READ-ONLY (SELECT) Oracle operation with one pool-clearing retry
        /// on transient connection drops (ORA-12537, ORA-12570, ORA-03113, ORA-03114, ORA-03135).
        /// NEVER use for write/DML operations.
        /// </summary>
        public static async Task<T> ExecuteReadWithRetryAsync<T>(
            string rawConnectionString,
            Func<OracleConnection, Task<T>> readAction,
            CancellationToken ct = default,
            [CallerMemberName] string? operationName = null)
        {
            var telemetry = RequestTelemetryContext.Current;
            var endpoint = telemetry?.Endpoint ?? "background/startup";
            var requestId = telemetry?.RequestId ?? "none";
            var operation = operationName ?? "OracleRead";

            var gate = Volatile.Read(ref _queryConcurrencyGate);
            if (gate is not null)
                await gate.WaitAsync(ct);

            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using var conn = Create(rawConnectionString);
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var result = await readAction(conn);
                        sw.Stop();
                        var elapsedMs = sw.ElapsedMilliseconds;
                        telemetry?.RecordSql(elapsedMs, isRetry: attempt > 0);

                        if (elapsedMs >= SlowSqlThresholdMs)
                        {
                            TelemetryLogger?.Invoke(
                                true,
                                $"Slow Oracle SQL: Operation={operation}, Endpoint={endpoint}, ElapsedMs={elapsedMs}, Attempt={attempt + 1}, RequestId={requestId}");
                        }

                        return result;
                    }
                    catch (OracleException ex) when (attempt == 0 && IsTransientConnectionError(ex) && !ct.IsCancellationRequested)
                    {
                        sw.Stop();
                        var elapsedMs = sw.ElapsedMilliseconds;
                        telemetry?.RecordSql(elapsedMs, isRetry: false);

                        TelemetryLogger?.Invoke(
                            true,
                            $"Transient Oracle error ORA-{ex.Number}, clearing pool and retrying once: Operation={operation}, Endpoint={endpoint}, ElapsedMs={elapsedMs}, RequestId={requestId}");

                        try
                        {
                            OracleConnection.ClearPool(conn);
                        }
                        catch
                        {
                            // Ignore pool-clear errors and proceed with single retry on fresh connection.
                        }
                    }
                    catch (OracleException ex)
                    {
                        sw.Stop();
                        var elapsedMs = sw.ElapsedMilliseconds;
                        telemetry?.RecordSql(elapsedMs, isRetry: attempt > 0);

                        TelemetryLogger?.Invoke(
                            true,
                            $"Oracle SQL failure ORA-{ex.Number}: Operation={operation}, Endpoint={endpoint}, ElapsedMs={elapsedMs}, Attempt={attempt + 1}, RequestId={requestId}, Message={ex.Message}");
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        sw.Stop();
                        telemetry?.RecordSql(sw.ElapsedMilliseconds, isRetry: attempt > 0);
                        throw;
                    }
                }

                throw new InvalidOperationException("Unreachable retry state.");
            }
            finally
            {
                gate?.Release();
            }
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

        protected Task<T> ExecuteReadWithRetryAsync<T>(
            Func<OracleConnection, Task<T>> readAction,
            CancellationToken ct = default,
            [CallerMemberName] string? operationName = null) =>
            OracleConnectionFactory.ExecuteReadWithRetryAsync(_connectionString, readAction, ct, operationName);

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

            var countTask = ExecuteReadWithRetryAsync(
                conn => conn.ExecuteScalarAsync<int>(
                    new CommandDefinition(
                        countSql,
                        param,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);

            var itemsTask = ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<T>(
                    new CommandDefinition(
                        pagedSql,
                        dynParam,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);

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