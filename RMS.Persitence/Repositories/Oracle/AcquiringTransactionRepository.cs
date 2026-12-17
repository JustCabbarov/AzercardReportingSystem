using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle.AcquiringTransaction;
using RMS.Domain.Repositories.Oracle;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RMS.Persitence.Repositories.Oracle
{

    public class AcquiringDeviceRepository : IAcquiringDeviceRepository
    {
        private readonly string _connStr;
        private static readonly SemaphoreSlim _filterOptionsLock = new(1, 1);
        private static readonly SemaphoreSlim _fbiProbeLock = new(1, 1);
        private static readonly SemaphoreSlim _targetCityRawMapLock = new(1, 1);
        private static volatile bool _fbiProbeCompleted;
        private static readonly ConcurrentDictionary<string, string> _fbiColumnExprs = new(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, List<string>>? _targetCityRawMap;
        private static DateTime _targetCityRawMapExpiry = DateTime.MinValue;

        private static readonly Dictionary<string, (string Column, string Template)> FbiIndexMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["IDX_MV_ACQ_DEV_SRC_BANK"]  = ("source_bank_name",      "CAST(SUBSTR({0}.source_bank_name, 1, 200) AS VARCHAR2(200 CHAR))"),
            ["IDX_MV_ACQ_DEV_TRANS_GRP"] = ("trans_group",           "CAST(SUBSTR({0}.trans_group, 1, 200) AS VARCHAR2(200 CHAR))"),
            ["IDX_MV_ACQ_DEV_PAY_SYS"]   = ("payment_system",        "CAST(SUBSTR({0}.payment_system, 1, 200) AS VARCHAR2(200 CHAR))"),
            ["IDX_MV_ACQ_DEV_CITY"]      = ("target_city",           "CAST(SUBSTR({0}.target_city, 1, 200) AS VARCHAR2(200 CHAR))"),
            ["IDX_MV_ACQ_DEV_OP_TYPE"]   = ("operation_type",        "CAST(SUBSTR({0}.operation_type, 1, 200) AS VARCHAR2(200 CHAR))"),
            ["IDX_MV_ACQ_DEV_ACQ_CAT"]   = ("is_acquiring_category", "CAST(SUBSTR({0}.is_acquiring_category, 1, 200) AS VARCHAR2(200 CHAR))"),
            ["IDX_MV_ACQ_DEV_TOKEN"]     = ("token_status",          "CAST(SUBSTR({0}.token_status, 1, 200) AS VARCHAR2(200 CHAR))"),
            ["IDX_MV_ACQ_DEV_CTLS"]      = ("is_contactless",        "CAST(SUBSTR(TO_CHAR({0}.is_contactless), 1, 10) AS VARCHAR2(10 BYTE))"),
        };

        private static string ParallelHint(string alias = "m")
            => OracleConnectionFactory.AcquiringParallelDegree > 1
                ? $"PARALLEL({alias}, {OracleConnectionFactory.AcquiringParallelDegree})"
                : string.Empty;

        private static string SelectHint(params string[] hints)
        {
            var nonEmpty = hints.Where(h => !string.IsNullOrWhiteSpace(h)).ToArray();
            return nonEmpty.Length > 0 ? $"/*+ {string.Join(" ", nonEmpty)} */" : string.Empty;
        }

        private static string ColExpr(string alias, string col)
            => _fbiColumnExprs.TryGetValue(col, out var template)
                ? string.Format(template, alias)
                : $"{alias}.{col}";

        private async Task EnsureFbiMetadataLoadedAsync(CancellationToken ct)
        {
            if (_fbiProbeCompleted)
                return;

            await _fbiProbeLock.WaitAsync(ct);
            try
            {
                if (_fbiProbeCompleted)
                    return;

                try
                {
                    await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                        _connStr,
                        async db =>
                        {
                            await db.OpenAsync(ct);
                            using var cmd = db.CreateCommand();
                            cmd.CommandText = """
                                SELECT UPPER(index_name) AS index_name, column_expression
                                FROM all_ind_expressions
                                WHERE table_name = 'MV_ACQUIRING_DEVICE_TRANSACTION'
                                """;
                            cmd.InitialLONGFetchSize = 4000;
                            cmd.CommandTimeout = 15;
                            using var reader = await cmd.ExecuteReaderAsync(ct);
                            while (await reader.ReadAsync(ct))
                            {
                                var indexName = reader.IsDBNull(0) ? null : reader.GetString(0);
                                var expr = reader.IsDBNull(1) ? null : reader.GetString(1);
                                if (indexName is not null &&
                                    expr is not null &&
                                    FbiIndexMap.TryGetValue(indexName, out var map) &&
                                    expr.Contains("CAST(SUBSTR(", StringComparison.OrdinalIgnoreCase))
                                {
                                    _fbiColumnExprs[map.Column] = map.Template;
                                }
                            }
                            return 0;
                        },
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // ALL_IND_EXPRESSIONS oxuna bilməzsə adi sütun predikatları ilə davam et.
                }

                _fbiProbeCompleted = true;
            }
            finally
            {
                _fbiProbeLock.Release();
            }
        }

        public AcquiringDeviceRepository(IConfiguration config)
        {
            var raw = config.GetConnectionString("OracleConnection")
                ?? config.GetConnectionString("PostgreSqlConnection")!;
            _connStr = OracleConnectionFactory.NormalizeConnectionString(raw);
        }

        private OracleConnection Connect() => OracleConnectionFactory.Create(_connStr);

        private static readonly HashSet<string> AllowedDimensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
            "acquiring_device_type_calc", "trans_group", "payment_system",
            "source_bank_name", "target_bank_name", "target_city",
            "operation_type", "is_contactless", "mcc", "is_acquiring_category"
            };

        private static bool IsTotalDimension(string? dim) =>
            string.Equals(dim?.Trim(), "total", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(dim?.Trim(), "all", StringComparison.OrdinalIgnoreCase);

        private static string SafeDim(string dim) =>
            AllowedDimensions.Contains(dim)
                ? dim.ToLower()
                : throw new ArgumentException($"Invalid dimension: {dim}");

        private static List<string>? NormalizeUpperList(List<string>? values)
        {
            if (values is null || values.Count == 0) return null;
            var list = values
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return list.Count > 0 ? list : null;
        }

        private static List<string>? NormalizeContactlessList(List<string>? values)
        {
            if (values is null || values.Count == 0) return null;
            var list = values
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim().ToLowerInvariant() switch
                {
                    "1" or "true" or "yes" or "y" or "contactless" or "bəli" => "1",
                    "0" or "false" or "no" or "n" or "contact" or "xeyr" => "0",
                    var other => other
                })
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return list.Count > 0 ? list : null;
        }

        private async Task<Dictionary<string, List<string>>> GetTargetCityRawMapAsync(CancellationToken ct)
        {
            if (OracleRepositoryBase.StaticCacheEnabled &&
                _targetCityRawMap is not null &&
                DateTime.UtcNow < _targetCityRawMapExpiry)
            {
                return _targetCityRawMap;
            }

            var acquired = await _targetCityRawMapLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled &&
                    _targetCityRawMap is not null &&
                    DateTime.UtcNow < _targetCityRawMapExpiry)
                {
                    return _targetCityRawMap;
                }

                var hint = SelectHint(ParallelHint("m"));
                var sql = $"""
                    SELECT {hint} DISTINCT target_city
                    FROM mv_acquiring_device_transaction m
                    WHERE target_city IS NOT NULL
                    """;

                var rawValues = await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                    _connStr,
                    db => db.QueryAsync<string>(new CommandDefinition(
                        sql,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                    ct);

                var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in rawValues)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        continue;

                    var canon = AzMapRepository.NormalizeCity(raw);
                    if (!map.TryGetValue(canon, out var list))
                    {
                        list = new List<string>();
                        map[canon] = list;
                    }
                    if (!list.Contains(raw, StringComparer.Ordinal))
                        list.Add(raw);
                }

                if (OracleRepositoryBase.StaticCacheEnabled)
                {
                    _targetCityRawMap = map;
                    _targetCityRawMapExpiry = DateTime.UtcNow.AddHours(20);
                }

                return map;
            }
            finally
            {
                if (acquired)
                    _targetCityRawMapLock.Release();
            }
        }

        private async Task<List<string>?> ResolveTargetCitiesAsync(List<string>? requestedCities, CancellationToken ct)
        {
            if (requestedCities is null || requestedCities.Count == 0)
                return null;

            var cleaned = requestedCities
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .ToList();

            if (cleaned.Count == 0)
                return null;

            var rawMap = await GetTargetCityRawMapAsync(ct);
            var resolved = new List<string>();

            foreach (var city in cleaned)
            {
                var canon = AzMapRepository.NormalizeCity(city);
                if (rawMap.TryGetValue(canon, out var rawValues) && rawValues.Count > 0)
                    resolved.AddRange(rawValues);
                else
                    resolved.Add(city);
            }

            return resolved.Distinct(StringComparer.Ordinal).ToList();
        }

        private async Task<FilterBuilder> BuildDimensionFilterAsync(
            AcquiringDeviceFilter f,
            string alias = "m",
            bool includeDeviceTypes = true,
            CancellationToken ct = default)
        {
            await EnsureFbiMetadataLoadedAsync(ct);
            var resolvedTargetCities = await ResolveTargetCitiesAsync(f.TargetCities, ct);

            var fb = new FilterBuilder();
            if (includeDeviceTypes)
                fb.AddList($"{alias}.acquiring_device_type_calc", "DeviceTypes", NormalizeUpperList(f.AcquiringDeviceTypes));

            return fb
                .AddList(ColExpr(alias, "trans_group"), "TransGroups", f.TransGroups)
                .AddList(ColExpr(alias, "operation_type"), "OpTypes", f.OperationTypes)
                .AddList(ColExpr(alias, "token_status"), "TokenStat", f.TokenStatuses)
                .AddList($"CAST(SUBSTR(TO_CHAR({alias}.mcc), 1, 40) AS VARCHAR2(40 BYTE))", "Mcc", f.Mccs)
                .AddList(ColExpr(alias, "is_acquiring_category"), "AcqCat", f.AcquiringCategories)
                .AddList(ColExpr(alias, "target_bank_name"), "TgtBank", f.TargetBankNames)
                .AddList(ColExpr(alias, "source_bank_name"), "SrcBank", f.SourceBankNames)
                .AddList(ColExpr(alias, "target_city"), "TgtCity", resolvedTargetCities)
                .AddList(ColExpr(alias, "payment_system"), "PaySys", f.PaymentSystems)
                .AddList(ColExpr(alias, "is_contactless"), "Contactless", NormalizeContactlessList(f.ContactlessStatuses));
        }

        private async Task<FilterBuilder> BuildCommonFilterAsync(
            AcquiringDeviceFilter f,
            string alias = "m",
            bool includeDeviceTypes = true,
            CancellationToken ct = default)
            => (await BuildDimensionFilterAsync(f, alias, includeDeviceTypes, ct))
                .AddTimestampRange($"{alias}.report_date", "FromDate", "ToDate", f.FromDate, f.ToDate);

        private static decimal GetDivisor(string unit) => unit switch
        {
            // Frontend (Mln/Mlrd) artıq client tərəfdə bölür — ikiqat bölmənin qarşısını almaq üçün
            // yalnız kiçik hərfli birbaşa API çağırışlarında divisor tətbiq olunur.
            "mlrd" => 1_000_000_000m,
            "mln" => 1_000_000m,
            _ => 1m
        };

        private static string GetValueExpr(string? category) => (category?.Trim().ToLowerInvariant()) switch
        {
            "count" => "SUM(transaction_count)",
            "avg" or "average" => "CASE WHEN SUM(transaction_count) = 0 THEN 0 " +
                                  "ELSE SUM(local_amount) / NULLIF(SUM(transaction_count), 0) END",
            _ => "SUM(local_amount)"
        };

        private static bool IsCountCategory(string? category) =>
            string.Equals(category?.Trim(), "count", StringComparison.OrdinalIgnoreCase);

        private static bool IsAvgCategory(string? category) =>
            string.Equals(category?.Trim(), "avg", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(category?.Trim(), "average", StringComparison.OrdinalIgnoreCase);

        private static AcquiringFilterOptionsResponse? _cachedFilterOptions;
        private static DateTime _filterOptionsCacheExpiry = DateTime.MinValue;

        public static void ClearCache()
        {
            _filterOptionsCacheExpiry = DateTime.MinValue;
            Volatile.Write(ref _cachedFilterOptions, null);
            _targetCityRawMapExpiry = DateTime.MinValue;
            Volatile.Write(ref _targetCityRawMap, null);
            _fbiProbeCompleted = false;
            _fbiColumnExprs.Clear();
        }

        private sealed class FilterOptionRow
        {
            public string Col_Key { get; set; } = "";
            public string? Col_Val { get; set; }
            public DateTime? Min_Date { get; set; }
            public DateTime? Max_Date { get; set; }
        }

        // ─────────────────────────────────────────────
        // FILTER OPTIONS
        // ─────────────────────────────────────────────
        public async Task<AcquiringFilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default)
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedFilterOptions is not null && DateTime.UtcNow < _filterOptionsCacheExpiry)
                return _cachedFilterOptions;

            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await _filterOptionsLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled && _cachedFilterOptions is not null && DateTime.UtcNow < _filterOptionsCacheExpiry)
                    return _cachedFilterOptions;

                var baseHint = SelectHint("MATERIALIZE", ParallelHint("m"));
                var sql = $"""
                    WITH base AS (
                        SELECT {baseHint}
                            acquiring_device_type_calc,
                            trans_group,
                            operation_type,
                            token_status,
                            mcc,
                            is_acquiring_category,
                            target_bank_name,
                            source_bank_name,
                            payment_system,
                            is_contactless,
                            MIN(report_date) AS min_d,
                            MAX(report_date) AS max_d
                        FROM mv_acquiring_device_transaction m
                        GROUP BY
                            acquiring_device_type_calc,
                            trans_group,
                            operation_type,
                            token_status,
                            mcc,
                            is_acquiring_category,
                            target_bank_name,
                            source_bank_name,
                            payment_system,
                            is_contactless
                    )
                    SELECT
                        CASE
                            WHEN GROUPING(acquiring_device_type_calc) = 0 THEN 'device'
                            WHEN GROUPING(trans_group) = 0                THEN 'trans'
                            WHEN GROUPING(operation_type) = 0             THEN 'op'
                            WHEN GROUPING(token_status) = 0               THEN 'token'
                            WHEN GROUPING(mcc) = 0                        THEN 'mcc'
                            WHEN GROUPING(is_acquiring_category) = 0      THEN 'acq_cat'
                            WHEN GROUPING(target_bank_name) = 0           THEN 'tgt_bank'
                            WHEN GROUPING(source_bank_name) = 0           THEN 'src_bank'
                            WHEN GROUPING(payment_system) = 0             THEN 'pay_sys'
                            WHEN GROUPING(is_contactless) = 0             THEN 'contactless'
                            ELSE 'minmax'
                        END AS col_key,
                        CASE
                            WHEN GROUPING(acquiring_device_type_calc) = 0 THEN TO_CHAR(acquiring_device_type_calc)
                            WHEN GROUPING(trans_group) = 0                THEN TO_CHAR(trans_group)
                            WHEN GROUPING(operation_type) = 0             THEN TO_CHAR(operation_type)
                            WHEN GROUPING(token_status) = 0               THEN TO_CHAR(token_status)
                            WHEN GROUPING(mcc) = 0                        THEN TO_CHAR(mcc)
                            WHEN GROUPING(is_acquiring_category) = 0      THEN TO_CHAR(is_acquiring_category)
                            WHEN GROUPING(target_bank_name) = 0           THEN TO_CHAR(target_bank_name)
                            WHEN GROUPING(source_bank_name) = 0           THEN TO_CHAR(source_bank_name)
                            WHEN GROUPING(payment_system) = 0             THEN TO_CHAR(payment_system)
                            WHEN GROUPING(is_contactless) = 0             THEN TO_CHAR(is_contactless)
                            ELSE NULL
                        END AS col_val,
                        CASE WHEN GROUPING_ID(
                            acquiring_device_type_calc, trans_group, operation_type, token_status,
                            mcc, is_acquiring_category, target_bank_name, source_bank_name,
                            payment_system, is_contactless) = 1023 THEN MIN(min_d) END AS min_date,
                        CASE WHEN GROUPING_ID(
                            acquiring_device_type_calc, trans_group, operation_type, token_status,
                            mcc, is_acquiring_category, target_bank_name, source_bank_name,
                            payment_system, is_contactless) = 1023 THEN MAX(max_d) END AS max_date
                    FROM base
                    GROUP BY GROUPING SETS (
                        (acquiring_device_type_calc),
                        (trans_group),
                        (operation_type),
                        (token_status),
                        (mcc),
                        (is_acquiring_category),
                        (target_bank_name),
                        (source_bank_name),
                        (payment_system),
                        (is_contactless),
                        ()
                    )
                    """;

                var rows = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                    _connStr,
                    async db =>
                    {
                        await db.OpenAsync(ct);
                        return (await db.QueryAsync<FilterOptionRow>(new CommandDefinition(
                            sql,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct))).ToList();
                    },
                    ct));

                List<string> Pick(string key) => rows
                    .Where(r => r.Col_Key == key && !string.IsNullOrEmpty(r.Col_Val))
                    .Select(r => r.Col_Val!)
                    .Distinct()
                    .OrderBy(v => v, StringComparer.Ordinal)
                    .ToList();

                var minmax = rows.FirstOrDefault(r => r.Col_Key == "minmax");

                var response = new AcquiringFilterOptionsResponse
                {
                    AcquiringDeviceTypes = Pick("device"),
                    TransGroups          = Pick("trans"),
                    OperationTypes       = Pick("op"),
                    TokenStatuses        = Pick("token"),
                    Mccs                 = Pick("mcc"),
                    AcquiringCategories  = Pick("acq_cat"),
                    TargetBanks          = Pick("tgt_bank"),
                    SourceBanks          = Pick("src_bank"),
                    TargetCities         = new List<string>(),
                    PaymentSystems       = Pick("pay_sys"),
                    ContactlessStatuses  = Pick("contactless"),
                    MinDate              = minmax?.Min_Date ?? DateTime.MinValue,
                    MaxDate              = minmax?.Max_Date ?? DateTime.MinValue,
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
        // LATEST REPORT DATE
        // ─────────────────────────────────────────────
        public async Task<DateTime> GetLatestReportDateAsync(CancellationToken ct = default)
        {
            const string sql = "SELECT MAX(report_date) FROM mv_acquiring_device_transaction";
            return await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.ExecuteScalarAsync<DateTime>(new CommandDefinition(
                    sql,
                    commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                    cancellationToken: ct)),
                ct);
        }

        // ─────────────────────────────────────────────
        // DEVICE SUMMARY
        // ─────────────────────────────────────────────
        public async Task<List<DeviceSummaryRow>> GetDeviceSummaryAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        {
            var filter = await BuildCommonFilterAsync(f, ct: ct);
            var divisor = GetDivisor(f.AmountUnit);
            var dp = new DynamicParameters(filter.Parameters);
            dp.Add("Divisor", divisor);

            var hint = SelectHint(ParallelHint("m"));
            var sql = $"""
            SELECT {hint}
                acquiring_device_type_calc                                    AS DeviceType,
                ROUND(SUM(local_amount) / :Divisor, 2)                        AS Volume,
                SUM(transaction_count)                                        AS Count,
                ROUND(
                    CASE WHEN SUM(transaction_count) = 0 THEN 0
                         ELSE SUM(local_amount) / NULLIF(SUM(transaction_count), 0)
                    END, 2)                                                   AS AvgAmount
            FROM mv_acquiring_device_transaction m
            {filter.WhereClause}
            GROUP BY acquiring_device_type_calc
            ORDER BY Volume DESC
            """;

            return (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<DeviceSummaryRow>(new CommandDefinition(
                    sql, dp, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();
        }

        // ─────────────────────────────────────────────
        // PIE CHART
        // ─────────────────────────────────────────────
        public async Task<List<AcqPieItem>> GetPieChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        {
            var filter = await BuildCommonFilterAsync(f, ct: ct);
            var divisor = IsCountCategory(f.Category) ? 1m : GetDivisor(f.AmountUnit);
            var valExpr = GetValueExpr(f.Category);
            var dp = new DynamicParameters(filter.Parameters);
            dp.Add("Divisor", divisor);

            var sql = $"""
            WITH totals AS (
                SELECT
                    acquiring_device_type_calc AS label,
                    {valExpr}                  AS val,
                    SUM(transaction_count)     AS cnt
                FROM mv_acquiring_device_transaction m
                {filter.WhereClause}
                GROUP BY acquiring_device_type_calc
            ),
            grand AS (SELECT SUM(val) AS g FROM totals)
            SELECT
                label                                    AS Label,
                ROUND(val / :Divisor, 2)                 AS Value,
                cnt                                      AS Count,
                ROUND(val * 100.0 / NULLIF(g, 0), 2)     AS Percent
            FROM totals CROSS JOIN grand
            ORDER BY val DESC
            """;

            return (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<AcqPieItem>(new CommandDefinition(
                    sql, dp, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();
        }

        // ─────────────────────────────────────────────
        // TRANS GROUP CHART
        // ─────────────────────────────────────────────
        public async Task<List<TransGroupItem>> GetTransGroupChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        {
            var filter = await BuildCommonFilterAsync(f, ct: ct);
            var divisor = IsCountCategory(f.Category) ? 1m : GetDivisor(f.AmountUnit);
            var valExpr = GetValueExpr(f.Category);
            var dp = new DynamicParameters(filter.Parameters);
            dp.Add("Divisor", divisor);

            var sql = $"""
            WITH totals AS (
                SELECT
                    trans_group            AS label,
                    {valExpr}              AS val,
                    SUM(transaction_count) AS cnt
                FROM mv_acquiring_device_transaction m
                {filter.WhereClause}
                GROUP BY trans_group
            ),
            grand AS (SELECT SUM(val) AS g FROM totals)
            SELECT
                label                                    AS TransGroup,
                ROUND(val / :Divisor, 2)                 AS Value,
                cnt                                      AS Count,
                ROUND(val * 100.0 / NULLIF(g, 0), 2)     AS Percent
            FROM totals CROSS JOIN grand
            ORDER BY val DESC
            """;

            return (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<TransGroupItem>(new CommandDefinition(
                    sql, dp, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();
        }

        // ─────────────────────────────────────────────
        // PAYMENT SYSTEM CHART
        // ─────────────────────────────────────────────
        public async Task<List<PaymentSystemItem>> GetPaymentSystemChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        {
            var filter = await BuildCommonFilterAsync(f, ct: ct);
            var divisor = IsCountCategory(f.Category) ? 1m : GetDivisor(f.AmountUnit);
            var valExpr = GetValueExpr(f.Category);
            var dp = new DynamicParameters(filter.Parameters);
            dp.Add("Divisor", divisor);

            var sql = $"""
            WITH totals AS (
                SELECT
                    payment_system         AS label,
                    {valExpr}              AS val,
                    SUM(transaction_count) AS cnt
                FROM mv_acquiring_device_transaction m
                {filter.WhereClause}
                GROUP BY payment_system
            ),
            grand AS (SELECT SUM(val) AS g FROM totals)
            SELECT
                label                                    AS PaymentSystem,
                ROUND(val / :Divisor, 2)                 AS Value,
                cnt                                      AS Count,
                ROUND(val * 100.0 / NULLIF(g, 0), 2)     AS Percent
            FROM totals CROSS JOIN grand
            ORDER BY val DESC
            """;

            return (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<PaymentSystemItem>(new CommandDefinition(
                    sql, dp, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();
        }

        // ─────────────────────────────────────────────
        // TREND CHART + PROQNOZ
        // ─────────────────────────────────────────────
        public async Task<AcqTrendResponse> GetTrendAsync(AcquiringTrendRequest r, CancellationToken ct = default)
        {
            var isTotal = IsTotalDimension(r.Dimension);
            var dim = isTotal ? null : SafeDim(r.Dimension);
            var filter = await BuildCommonFilterAsync(r, ct: ct);

            if (!isTotal && r.DimValues?.Count > 0)
                filter.AddList($"m.{dim}", "DimValues", r.DimValues);

            var truncExpr = (r.Granularity?.Trim().ToLowerInvariant()) switch
            {
                "year"    => "TRUNC(period_month, 'YYYY')",
                "quarter" => "TRUNC(period_month, 'Q')",
                "day"     => "TRUNC(report_date, 'DD')",
                _         => "period_month"
            };

            var divisor = IsCountCategory(r.Category) ? 1m : GetDivisor(r.AmountUnit);
            var valExpr = GetValueExpr(r.Category);
            var dp = new DynamicParameters(filter.Parameters);
            dp.Add("Divisor", divisor);

            var selectDim = isTotal ? "'Total'" : dim!;
            var groupByClause = isTotal ? truncExpr : $"{dim}, {truncExpr}";
            var orderByClause = isTotal ? "period" : $"{dim}, period";

            var hint = SelectHint(ParallelHint("m"));
            var sql = $"""
            SELECT {hint}
                {selectDim}                        AS series_label,
                {truncExpr}                        AS period,
                ROUND({valExpr} / :Divisor, 2)     AS actual
            FROM mv_acquiring_device_transaction m
            {filter.WhereClause}
            GROUP BY {groupByClause}
            ORDER BY {orderByClause}
            """;

            var rows = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<AcqTrendDbRow>(new CommandDefinition(
                    sql, dp, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();

            var series = rows
                .GroupBy(x => x.Series_Label ?? "")
                .Select(g =>
                {
                    var points = g.Select(x => new AcqTrendPoint
                    {
                        Period = x.Period,
                        Actual = x.Actual
                    }).ToList();

                    return new AcqTrendSeries { Label = g.Key, Points = points };
                }).ToList();

            return new AcqTrendResponse { Series = series };
        }

        private static string GetConditionalValueExpr(string? category, string cond) => (category?.Trim().ToLowerInvariant()) switch
        {
            "count" => $"SUM(CASE WHEN {cond} THEN transaction_count END)",
            "avg" or "average" =>
                $"CASE WHEN COALESCE(SUM(CASE WHEN {cond} THEN transaction_count END), 0) = 0 THEN 0 " +
                $"ELSE SUM(CASE WHEN {cond} THEN local_amount END) / NULLIF(SUM(CASE WHEN {cond} THEN transaction_count END), 0) END",
            _ => $"SUM(CASE WHEN {cond} THEN local_amount END)"
        };

        public async Task<(AcqTrendResponse Trend, AcqTrendResponse History)> GetTrendWithHistoryAsync(
            AcquiringTrendRequest r, DateTime historyStart, DateTime historyEnd, CancellationToken ct = default)
        {
            var isTotal = IsTotalDimension(r.Dimension);
            var dim = isTotal ? null : SafeDim(r.Dimension);
            var unionFilter = await BuildDimensionFilterAsync(r, ct: ct);

            if (!isTotal && r.DimValues?.Count > 0)
                unionFilter.AddList($"m.{dim}", "DimValues", r.DimValues);

            var dp = new DynamicParameters(unionFilter.Parameters);
            var histFrom = historyStart.Date;
            var histToExcl = historyEnd.Date.AddDays(1);
            dp.Add("HistFromDate", histFrom, DbType.Date);
            dp.Add("HistToDate", histToExcl, DbType.Date);

            if (r.FromDate is not null)
            {
                var reqFrom = r.FromDate.Value.Date;
                var unionFrom = reqFrom < histFrom ? reqFrom : histFrom;
                unionFilter.AddDate("m.report_date >= :UnionFromDate", "UnionFromDate", unionFrom);
                dp.Add("UnionFromDate", unionFrom, DbType.Date);
                dp.Add("ReqFromDate", reqFrom, DbType.Date);
            }

            if (r.ToDate is not null)
            {
                var reqToExcl = r.ToDate.Value.Date.AddDays(1);
                var unionTo = reqToExcl > histToExcl ? reqToExcl : histToExcl;
                unionFilter.AddDate("m.report_date < :UnionToDate", "UnionToDate", unionTo);
                dp.Add("UnionToDate", unionTo, DbType.Date);
                dp.Add("ReqToDate", reqToExcl, DbType.Date);
            }

            var reqConds = new List<string>();
            if (r.FromDate is not null) reqConds.Add("m.report_date >= :ReqFromDate");
            if (r.ToDate is not null) reqConds.Add("m.report_date < :ReqToDate");
            var reqCond = reqConds.Count > 0 ? string.Join(" AND ", reqConds) : "1=1";
            const string histCond = "m.report_date >= :HistFromDate AND m.report_date < :HistToDate";

            var divisor = IsCountCategory(r.Category) ? 1m : GetDivisor(r.AmountUnit);
            dp.Add("Divisor", divisor);

            var reqValExpr = GetConditionalValueExpr(r.Category, reqCond);
            var histValExpr = GetConditionalValueExpr(r.Category, histCond);

            var selectDim = isTotal ? "'Total'" : dim!;
            var groupByClause = isTotal ? "period_month" : $"{dim}, period_month";
            var orderByClause = isTotal ? "period_month" : $"{dim}, period_month";

            var hint = SelectHint(ParallelHint("m"));
            var sql = $"""
            SELECT {hint}
                {selectDim}                           AS series_label,
                period_month                          AS period,
                COUNT(CASE WHEN {reqCond} THEN 1 END) AS req_cnt,
                ROUND({reqValExpr} / :Divisor, 2)     AS req_actual,
                COUNT(CASE WHEN {histCond} THEN 1 END) AS hist_cnt,
                ROUND({histValExpr} / :Divisor, 2)    AS hist_actual
            FROM mv_acquiring_device_transaction m
            {unionFilter.WhereClause}
            GROUP BY {groupByClause}
            ORDER BY {orderByClause}
            """;

            var rows = (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<AcqTrendWithHistoryDbRow>(new CommandDefinition(
                    sql, dp, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();

            var trendSeries = rows
                .Where(x => x.Req_Cnt > 0)
                .GroupBy(x => x.Series_Label ?? "")
                .Select(g => new AcqTrendSeries
                {
                    Label = g.Key,
                    Points = g.Select(x => new AcqTrendPoint
                    {
                        Period = x.Period,
                        Actual = x.Req_Actual ?? 0m
                    }).ToList()
                }).ToList();

            var historySeries = rows
                .Where(x => x.Hist_Cnt > 0)
                .GroupBy(x => x.Series_Label ?? "")
                .Select(g => new AcqTrendSeries
                {
                    Label = g.Key,
                    Points = g.Select(x => new AcqTrendPoint
                    {
                        Period = x.Period,
                        Actual = x.Hist_Actual ?? 0m
                    }).ToList()
                }).ToList();

            return (
                new AcqTrendResponse { Series = trendSeries },
                new AcqTrendResponse { Series = historySeries }
            );
        }

        public async Task<List<AcquiringMonthlyTrendRawRow>> GetMonthlyTrendRawAsync(
            AcquiringTrendRequest r,
            DateTime? effectiveFromDate,
            DateTime? effectiveToDate,
            CancellationToken ct = default)
        {
            var isTotal = IsTotalDimension(r.Dimension);
            var dim = isTotal ? null : SafeDim(r.Dimension);
            var filter = (await BuildDimensionFilterAsync(r, ct: ct))
                .AddTimestampRange("m.report_date", "FromDate", "ToDate", effectiveFromDate, effectiveToDate);

            if (!isTotal && r.DimValues?.Count > 0)
                filter.AddList($"m.{dim}", "DimValues", r.DimValues);

            var selectDim = isTotal ? "'Total'" : dim!;
            var groupByClause = isTotal ? "period_month" : $"{dim}, period_month";
            var orderByClause = isTotal ? "period_month" : $"{dim}, period_month";

            var hint = SelectHint(ParallelHint("m"));
            var sql = $"""
            SELECT {hint}
                {selectDim}            AS series_label,
                period_month           AS period,
                SUM(local_amount)      AS local_amount,
                SUM(transaction_count) AS tx_count
            FROM mv_acquiring_device_transaction m
            {filter.WhereClause}
            GROUP BY {groupByClause}
            ORDER BY {orderByClause}
            """;

            return (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<AcquiringMonthlyTrendRawRow>(new CommandDefinition(
                    sql, filter.Parameters, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();
        }

        private record AcqTrendWithHistoryDbRow
        {
            public string? Series_Label { get; set; }
            public DateTime Period { get; set; }
            public long Req_Cnt { get; set; }
            public decimal? Req_Actual { get; set; }
            public long Hist_Cnt { get; set; }
            public decimal? Hist_Actual { get; set; }
        }

        private record AcqTrendDbRow
        {
            public string? Series_Label { get; set; }
            public DateTime Period { get; set; }
            public decimal Actual { get; set; }
        }

     

        // ─────────────────────────────────────────────
        // BANK CHARTS
        // ─────────────────────────────────────────────
        public async Task<List<BankItem>> GetSourceBankChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
            => await GetBankChartInternalAsync(f, "source_bank_name", ct);

        public async Task<List<BankItem>> GetTargetBankChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
            => await GetBankChartInternalAsync(f, "target_bank_name", ct);

        private async Task<List<BankItem>> GetBankChartInternalAsync(
            AcquiringDeviceFilter f, string bankColumn, CancellationToken ct = default)
        {
            var filter = (await BuildCommonFilterAsync(f, ct: ct)).AddRaw($"{bankColumn} IS NOT NULL");
            var divisor = IsCountCategory(f.Category) ? 1m : GetDivisor(f.AmountUnit);
            var valExpr = GetValueExpr(f.Category);
            var dp = new DynamicParameters(filter.Parameters);
            dp.Add("Divisor", divisor);

            var sql = $"""
            WITH totals AS (
                SELECT
                    {bankColumn}           AS label,
                    {valExpr}              AS val,
                    SUM(transaction_count) AS cnt
                FROM mv_acquiring_device_transaction m
                {filter.WhereClause}
                GROUP BY {bankColumn}
            ),
            grand AS (SELECT SUM(val) AS g FROM totals)
            SELECT
                label                                    AS BankName,
                ROUND(val / :Divisor, 2)                 AS Value,
                cnt                                      AS Count,
                ROUND(val * 100.0 / NULLIF(g, 0), 2)     AS Percent
            FROM totals CROSS JOIN grand
            ORDER BY val DESC
            FETCH FIRST 20 ROWS ONLY
            """;

            return (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<BankItem>(new CommandDefinition(
                    sql, dp, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();
        }

        private sealed class DashboardAggRow
        {
            public string Group_Key { get; set; } = "";
            public string? Label { get; set; }
            public decimal Local_Amount { get; set; }
            public long Tx_Count { get; set; }
        }

        private static decimal ComputeMetricValue(decimal localAmount, long txCount, string? category, decimal divisor)
        {
            decimal raw = IsCountCategory(category)
                ? txCount
                : IsAvgCategory(category)
                    ? (txCount == 0 ? 0m : localAmount / txCount)
                    : localAmount;
            return Math.Round(raw / divisor, 2);
        }

        // ─────────────────────────────────────────────
        // DASHBOARD — pre-aggregation + tək-keçidli GROUPING SETS sorğusu
        // ─────────────────────────────────────────────
        public async Task<List<AcquiringDashboardRawRow>> GetDeviceSummaryRawAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        {
            var filter = await BuildCommonFilterAsync(f, includeDeviceTypes: false, ct: ct);
            var hint = SelectHint(ParallelHint("m"));

            var sql = $"""
                SELECT {hint}
                    'device'                           AS group_key,
                    TO_CHAR(acquiring_device_type_calc) AS label,
                    SUM(local_amount)                  AS local_amount,
                    SUM(transaction_count)             AS tx_count
                FROM mv_acquiring_device_transaction m
                {filter.WhereClause}
                GROUP BY acquiring_device_type_calc
                """;

            return (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<AcquiringDashboardRawRow>(new CommandDefinition(
                    sql, filter.Parameters, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();
        }

        public async Task<List<AcquiringDashboardRawRow>> GetDashboardRawRowsAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        {
            var filter = await BuildCommonFilterAsync(f, ct: ct);
            var baseHint = SelectHint("NO_MERGE", ParallelHint("m"));

            var mainSql = $"""
                WITH base AS (
                    SELECT {baseHint}
                        acquiring_device_type_calc,
                        trans_group,
                        payment_system,
                        source_bank_name,
                        target_bank_name,
                        SUM(local_amount)      AS local_amount,
                        SUM(transaction_count) AS tx_count
                    FROM mv_acquiring_device_transaction m
                    {filter.WhereClause}
                    GROUP BY
                        acquiring_device_type_calc,
                        trans_group,
                        payment_system,
                        source_bank_name,
                        target_bank_name
                )
                SELECT
                    CASE
                        WHEN GROUPING(acquiring_device_type_calc) = 0 THEN 'device'
                        WHEN GROUPING(trans_group) = 0                THEN 'trans'
                        WHEN GROUPING(payment_system) = 0             THEN 'pay_sys'
                        WHEN GROUPING(source_bank_name) = 0           THEN 'src_bank'
                        WHEN GROUPING(target_bank_name) = 0           THEN 'tgt_bank'
                    END AS group_key,
                    CASE
                        WHEN GROUPING(acquiring_device_type_calc) = 0 THEN TO_CHAR(acquiring_device_type_calc)
                        WHEN GROUPING(trans_group) = 0                THEN TO_CHAR(trans_group)
                        WHEN GROUPING(payment_system) = 0             THEN TO_CHAR(payment_system)
                        WHEN GROUPING(source_bank_name) = 0           THEN TO_CHAR(source_bank_name)
                        WHEN GROUPING(target_bank_name) = 0           THEN TO_CHAR(target_bank_name)
                    END AS label,
                    SUM(local_amount) AS local_amount,
                    SUM(tx_count)     AS tx_count
                FROM base
                GROUP BY GROUPING SETS (
                    (acquiring_device_type_calc),
                    (trans_group),
                    (payment_system),
                    (source_bank_name),
                    (target_bank_name)
                )
                """;

            return (await OracleConnectionFactory.ExecuteReadWithRetryAsync(
                _connStr,
                db => db.QueryAsync<AcquiringDashboardRawRow>(new CommandDefinition(
                    mainSql, filter.Parameters, commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds, cancellationToken: ct)),
                ct)).ToList();
        }

        public async Task<AcquiringDashboardResponse> GetDashboardAsync(AcquiringDeviceFilter f, CancellationToken ct = default)
        {
            var divisor = IsCountCategory(f.Category) ? 1m : GetDivisor(f.AmountUnit);

            Task<List<DeviceSummaryRow>>? allDevicesSummaryTask = null;
            if (f.AcquiringDeviceTypes is { Count: > 0 })
            {
                var noDeviceFilter = new AcquiringDeviceFilter
                {
                    FromDate = f.FromDate,
                    ToDate = f.ToDate,
                    Category = f.Category,
                    AmountUnit = f.AmountUnit,
                    AcquiringDeviceTypes = null,
                    TransGroups = f.TransGroups,
                    OperationTypes = f.OperationTypes,
                    TokenStatuses = f.TokenStatuses,
                    Mccs = f.Mccs,
                    AcquiringCategories = f.AcquiringCategories,
                    TargetBankNames = f.TargetBankNames,
                    SourceBankNames = f.SourceBankNames,
                    TargetCities = f.TargetCities,
                    PaymentSystems = f.PaymentSystems,
                    ContactlessStatuses = f.ContactlessStatuses,
                };
                allDevicesSummaryTask = GetDeviceSummaryAsync(noDeviceFilter, ct);
            }

            var mainTask = GetDashboardRawRowsAsync(f, ct);

            if (allDevicesSummaryTask is not null)
                await Task.WhenAll(mainTask, allDevicesSummaryTask);
            else
                await mainTask;

            var rows = await mainTask;
            var unitDivisor = GetDivisor(f.AmountUnit);

            List<(string Label, decimal Val, long Cnt)> BuildBucket(string key, bool skipNullLabel = false)
            {
                return rows
                    .Where(r => r.Group_Key == key && (!skipNullLabel || !string.IsNullOrWhiteSpace(r.Label)))
                    .Select(r => (
                        Label: r.Label ?? "",
                        Val: ComputeMetricValue(r.Local_Amount, r.Tx_Count, f.Category, divisor),
                        Cnt: r.Tx_Count))
                    .OrderByDescending(x => x.Val)
                    .ToList();
            }

            var deviceSummary = allDevicesSummaryTask is not null
                ? await allDevicesSummaryTask
                : rows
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
    }
}

