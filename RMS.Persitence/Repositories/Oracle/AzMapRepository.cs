using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Configuration;
using Oracle.ManagedDataAccess.Client;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Persitence.Repositories.Oracle
{
    public class AzMapRepository : OracleRepositoryBase, IAzMapRepository
    {
        private static List<string>? _cachedCities;
        private static DateTime _citiesExpiry = DateTime.MinValue;
        private static readonly SemaphoreSlim _citiesLock = new(1, 1);

        private static List<string>? _cachedBanks;
        private static DateTime _banksExpiry = DateTime.MinValue;
        private static readonly SemaphoreSlim _banksLock = new(1, 1);

        private static readonly ConcurrentDictionary<string, (List<string> Values, DateTime Expiry)> _columnCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim _columnWarmLock = new(1, 1);
        private static volatile bool _groupingSetsSupported = true;

        private static readonly string[] FilterColumnsOrder =
        [
            "ACQUIRING_DEVICE_TYPE",
            "TRANS_GROUP",
            "OPERATION_TYPE",
            "TOKEN_STATUS",
            "MCC",
            "IS_ACQUIRING_CATEGORY",
            "TARGET_BANK_NAME",
            "SOURCE_BANK_NAME",
            "TARGET_CITY",
            "PAYMENT_SYSTEM",
        ];

        private static readonly HashSet<string> AllowedFilterColumns = new(FilterColumnsOrder, StringComparer.OrdinalIgnoreCase);

        public static void ClearCache()
        {
            _citiesExpiry = DateTime.MinValue;
            Volatile.Write(ref _cachedCities, null);
            _banksExpiry = DateTime.MinValue;
            Volatile.Write(ref _cachedBanks, null);
            _columnCache.Clear();
        }

        public AzMapRepository(IConfiguration configuration) : base(configuration) { }

        private FilterBuilder BuildRawFilter(AzMapTransaction f, bool includeCityCategory = true)
        {
            var fb = new FilterBuilder()
                .AddString("m.BANK_NAME             = :BankName", "BankName", f.BankName);

            if (includeCityCategory)
                fb.AddString("m.SOURCE_CITY_CATEGORY  = :CityCategory", "CityCategory", f.SourceCityCategory);

            fb.AddString("m.ACQUIRING_DEVICE_TYPE = :AcquiringDeviceType", "AcquiringDeviceType", f.AcquiringDeviceType)
                .AddString("m.TRANS_GROUP           = :TransGroup", "TransGroup", f.TransGroup)
                .AddString("m.OPERATION_TYPE        = :OperationType", "OperationType", f.OperationType)
                .AddString("m.TOKEN_STATUS          = :TokenStatus", "TokenStatus", f.TokenStatus)
                .AddString("TO_CHAR(m.MCC)        = :Mcc", "Mcc", f.Mcc)
                .AddString("m.IS_ACQUIRING_CATEGORY = :IsAcquiringCategory", "IsAcquiringCategory", f.IsAcquiringCategory)
                .AddString("m.TARGET_BANK_NAME      = :TargetBankName", "TargetBankName", f.TargetBankName)
                .AddString("m.SOURCE_BANK_NAME      = :SourceBankName", "SourceBankName", f.SourceBankName)
                .AddString("m.PAYMENT_SYSTEM        = :PaymentSystem", "PaymentSystem", f.PaymentSystem)
                .AddDateMonth("m.REPORT_MONTH", "Month",
                    f.ReportMonth == default ? null : f.ReportMonth);

            if (f.StartDate is not null)
                fb.AddDate("m.REPORT_MONTH >= :StartDate", "StartDate",
                    new DateTime(f.StartDate.Value.Year, f.StartDate.Value.Month, 1));

            if (f.EndDate is not null)
                fb.AddDate("m.REPORT_MONTH <= :EndDate", "EndDate",
                    new DateTime(f.EndDate.Value.Year, f.EndDate.Value.Month, 1));

            return fb;
        }

        private (FilterBuilder Filter, List<string> PrefixCtes) BuildPagedFilter(AzMapTransaction f)
        {
            var fb = BuildRawFilter(f, includeCityCategory: false);
            var ctes = new List<string>();
            var hasSrc = !string.IsNullOrWhiteSpace(f.SourceCity);
            var hasSrcClean = !string.IsNullOrWhiteSpace(f.SourceCityClean);
            var hasCityCat = !string.IsNullOrWhiteSpace(f.SourceCityCategory);
            var hasTgt = !string.IsNullOrWhiteSpace(f.TargetCity);
            var normSourceCity = !string.IsNullOrWhiteSpace(f.SourceCity) ? NormalizeCity(f.SourceCity) : null;
            var normSourceCityClean = !string.IsNullOrWhiteSpace(f.SourceCityClean) ? NormalizeCity(f.SourceCityClean) : null;
            var normTargetCity = !string.IsNullOrWhiteSpace(f.TargetCity) ? NormalizeCity(f.TargetCity) : null;

            if (hasSrc || hasSrcClean || hasCityCat)
            {
                ctes.Add($"""
                    {NormCitiesCte()},
                    src_city_raw AS (
                        SELECT DISTINCT COALESCE(SOURCE_CITY_CLEAN, SOURCE_CITY) AS raw_val
                        FROM pg_mv_req4_az_map
                    ),
                    src_city_map AS (
                        SELECT
                            NVL(sr.raw_val, CHR(0))       AS match_key,
                            COALESCE(nc.norm_name, 'BAKI') AS canon_val
                        FROM src_city_raw sr
                        LEFT JOIN norm_cities nc
                               ON nc.norm_name = {NormalizeCitySql("sr.raw_val")}
                        WHERE ROWNUM > 0
                    )
                    """);

                fb.AddString("NVL(COALESCE(m.SOURCE_CITY_CLEAN, m.SOURCE_CITY), CHR(0)) IN (SELECT match_key FROM src_city_map WHERE canon_val = :SourceCity AND ROWNUM > 0)", "SourceCity", normSourceCity);
                fb.AddString("NVL(COALESCE(m.SOURCE_CITY_CLEAN, m.SOURCE_CITY), CHR(0)) IN (SELECT match_key FROM src_city_map WHERE canon_val = :SourceCityClean AND ROWNUM > 0)", "SourceCityClean", normSourceCityClean);
                fb.AddString("NVL(COALESCE(m.SOURCE_CITY_CLEAN, m.SOURCE_CITY), CHR(0)) IN (SELECT match_key FROM src_city_map WHERE (CASE WHEN canon_val = 'BAKI' THEN 'BAKI' ELSE 'REGION' END) = UPPER(:CityCategory) AND ROWNUM > 0)", "CityCategory", f.SourceCityCategory);
            }

            if (hasTgt)
            {
                var normCitiesPrefix = (hasSrc || hasSrcClean || hasCityCat) ? string.Empty : $"{NormCitiesCte()},\n                    ";
                ctes.Add($"""
                    {normCitiesPrefix}tgt_city_raw AS (
                        SELECT DISTINCT TARGET_CITY AS raw_val
                        FROM pg_mv_req4_az_map
                    ),
                    tgt_city_map AS (
                        SELECT
                            NVL(tr.raw_val, CHR(0))       AS match_key,
                            COALESCE(nc.norm_name, 'BAKI') AS canon_val
                        FROM tgt_city_raw tr
                        LEFT JOIN norm_cities nc
                               ON nc.norm_name = {NormalizeCitySql("tr.raw_val")}
                        WHERE ROWNUM > 0
                    )
                    """);

                fb.AddString("NVL(m.TARGET_CITY, CHR(0)) IN (SELECT match_key FROM tgt_city_map WHERE canon_val = :TargetCity AND ROWNUM > 0)", "TargetCity", normTargetCity);
            }

            return (fb, ctes);
        }

        public static string NormalizeCitySql(string expr)
        {
            var u = $"TRANSLATE(REPLACE(UPPER(TRIM({expr})), CHR(775), ''), 'ƏĞİÖŞÜÇəğıöşüç', 'EGIOSUCEGIOSUC')";
            return $"""
                CASE
                    WHEN {u} IS NULL OR TRIM({u}) = '' OR {u} IN ('NAMELUM', 'DIGER', 'OTHER', 'UNKNOWN') THEN 'BAKI'
                    -- Naxcivan rayonlari (NAXCIVAN-dan evvel yoxlanilir)
                    WHEN {u} LIKE '%ORDUBAD%' THEN 'ORDUBAD'
                    WHEN {u} LIKE '%CULFA%' OR {u} LIKE '%JULFA%' THEN 'CULFA'
                    WHEN {u} LIKE '%SERUR%' OR {u} LIKE '%SHARUR%' THEN 'SERUR'
                    WHEN {u} LIKE '%SAHBUZ%' OR {u} LIKE '%SHAHBUZ%' THEN 'SAHBUZ'
                    WHEN {u} LIKE '%BABEK%' THEN 'BABEK'
                    WHEN {u} LIKE '%KENGERLI%' OR {u} LIKE '%KANGARLI%' THEN 'KENGERLI'
                    WHEN {u} LIKE '%SEDEREK%' OR {u} LIKE '%SADARAK%' THEN 'SEDEREK'
                    WHEN {u} LIKE '%NAXCIVAN%' OR {u} LIKE '%NAKHCHIVAN%' OR {u} LIKE '%NAKHICHEVAN%' OR {u} LIKE '%NAXCHIVAN%' THEN 'NAXCIVAN'
                    -- Qubadli Quba-dan evvel yoxlanilir
                    WHEN {u} LIKE '%QUBADLI%' OR {u} LIKE '%GUBADLY%' THEN 'QUBADLI'
                    WHEN {u} LIKE '%QUBA%' OR {u} LIKE '%GUBA%' THEN 'QUBA'
                    WHEN {u} LIKE '%QUSAR%' OR {u} LIKE '%GUSAR%' THEN 'QUSAR'
                    WHEN {u} LIKE '%XACMAZ%' OR {u} LIKE '%KHACHMAZ%' OR {u} LIKE '%XACHMAZ%' OR {u} LIKE '%XUDAT%' OR {u} LIKE '%NABRAN%' THEN 'XACMAZ'
                    WHEN {u} LIKE '%SABRAN%' OR {u} LIKE '%SHABRAN%' OR {u} LIKE '%DEVECI%' OR {u} LIKE '%DEVECHI%' THEN 'SABRAN'
                    WHEN {u} LIKE '%SIYEZEN%' OR {u} LIKE '%SIYAZAN%' THEN 'SIYEZEN'
                    WHEN {u} LIKE '%XIZI%' OR {u} LIKE '%KHIZI%' THEN 'XIZI'
                    -- Sumqayit & Abseron (QOBUSTAN ABSERON '%QOBU%' yoxlamasindan evvel olmalidir)
                    WHEN {u} LIKE '%SUMQAYIT%' OR {u} LIKE '%SUMGAYIT%' OR {u} LIKE '%SUMGAIT%' OR {u} LIKE '%SUMQAYT%' OR {u} LIKE '%CORAT%' OR REGEXP_LIKE({u}, '(^|[^A-Z0-9])AZ\s*50[0-9][0-9]([^0-9]|$)') THEN 'SUMQAYIT'
                    WHEN {u} LIKE '%QOBUSTAN%' OR {u} LIKE '%GOBUSTAN%' OR {u} LIKE '%MEREZE%' THEN 'QOBUSTAN'
                    WHEN {u} LIKE '%ABSERON%' OR {u} LIKE '%ABSHERON%' OR {u} LIKE '%XIRDALAN%' OR {u} LIKE '%KHIRDALAN%' OR {u} LIKE '%MASAZIR%' OR {u} LIKE '%HOKMELI%' OR {u} LIKE '%QOBU%' THEN 'ABSERON'
                    -- Gence & Qerb bolgesi (GENCE NIZAMI-den evvel yoxlanilir)
                    WHEN {u} LIKE '%GENCE%' OR {u} LIKE '%GANJA%' OR {u} LIKE '%GANCA%' OR {u} LIKE '%KEPEZ%' OR {u} LIKE '%KAPAZ%' OR REGEXP_LIKE({u}, '(^|[^A-Z0-9])AZ\s*20[0-9][0-9]([^0-9]|$)') THEN 'GENCE'
                    WHEN {u} LIKE '%NAFTALAN%' THEN 'NAFTALAN'
                    WHEN {u} LIKE '%GORANBOY%' THEN 'GORANBOY'
                    WHEN {u} LIKE '%GOYGOL%' OR {u} LIKE '%GOYGEL%' OR {u} LIKE '%XANLAR%' OR {u} LIKE '%KHANLAR%' THEN 'GOYGOL'
                    WHEN {u} LIKE '%SAMUX%' OR {u} LIKE '%SAMUKH%' THEN 'SAMUX'
                    WHEN {u} LIKE '%DASKESEN%' OR {u} LIKE '%DASHKESEN%' OR {u} LIKE '%DASHKASAN%' THEN 'DASKESEN'
                    WHEN {u} LIKE '%GEDEBEY%' OR {u} LIKE '%GADABAY%' OR {u} LIKE '%GADABEY%' THEN 'GEDEBEY'
                    WHEN {u} LIKE '%SEMKIR%' OR {u} LIKE '%SHAMKIR%' OR {u} LIKE '%SAMKIR%' THEN 'SEMKIR'
                    WHEN {u} LIKE '%TOVUZ%' THEN 'TOVUZ'
                    WHEN {u} LIKE '%AGSTAFA%' OR {u} LIKE '%AGHSTAFA%' OR {u} LIKE '%ASTAFA%' THEN 'AGSTAFA'
                    WHEN {u} LIKE '%QAZAX%' OR {u} LIKE '%GAZAKH%' OR {u} LIKE '%KAZAKH%' THEN 'QAZAX'
                    -- Baki & Baki rayonlari / qesebeleri
                    WHEN {u} LIKE '%BAKI%' OR {u} LIKE '%BAKU%'
                      OR {u} LIKE '%BINAQADI%' OR {u} LIKE '%BINAGADI%'
                      OR {u} LIKE '%YASAMAL%' OR {u} LIKE '%XETAI%' OR {u} LIKE '%KHATAI%' OR {u} LIKE '%XATAI%'
                      OR {u} LIKE '%SABUNCU%' OR {u} LIKE '%SABUNCHU%'
                      OR {u} LIKE '%SURAXANI%' OR {u} LIKE '%SURAKHANI%'
                      OR {u} LIKE '%NERIMANOV%' OR {u} LIKE '%NARIMANOV%'
                      OR {u} LIKE '%NESIMI%' OR {u} LIKE '%NASIMI%'
                      OR {u} LIKE '%NIZAMI%'
                      OR {u} LIKE '%SEBAIL%' OR {u} LIKE '%SABAIL%'
                      OR {u} LIKE '%QARADAG%' OR {u} LIKE '%GARADAG%'
                      OR {u} LIKE '%XEZER%' OR {u} LIKE '%KHAZAR%' OR {u} LIKE '%XAZAR%'
                      OR {u} LIKE '%PIRALLAHI%'
                      OR {u} LIKE '%BAKIXANOV%' OR {u} LIKE '%EHMEDLI%' OR {u} LIKE '%AHMADLI%' OR {u} LIKE '%AHMEDLI%'
                      OR {u} LIKE '%GUNESLI%' OR {u} LIKE '%GUNASHLI%' OR {u} LIKE '%HOVSAN%'
                      OR {u} LIKE '%LOKBATAN%' OR {u} LIKE '%MERDEKAN%' OR {u} LIKE '%MARDAKAN%'
                      OR {u} LIKE '%BUZOVNA%' OR {u} LIKE '%BILGEH%' OR {u} LIKE '%NARDARAN%'
                      OR {u} LIKE '%MASTAGA%' OR {u} LIKE '%MASHTAGA%' OR {u} LIKE '%ZABRAT%'
                      OR {u} LIKE '%RAMANA%' OR {u} LIKE '%BADAMDAR%' OR {u} LIKE '%BAYIL%'
                      OR {u} LIKE '%KESLE%' OR {u} LIKE '%KESHLA%' OR {u} LIKE '%BILECERI%' OR {u} LIKE '%BILAJARI%'
                      OR {u} LIKE '%QARACUXUR%' OR {u} LIKE '%EMIRCAN%' OR {u} LIKE '%BULBULE%'
                      OR {u} LIKE '%SULUTEPE%' OR {u} LIKE '%MEHEMMEDI%' OR {u} LIKE '%MEHDIABAD%'
                      OR {u} LIKE '%TURKAN%' OR {u} LIKE '%ZIRE%' OR {u} LIKE '%SANGACAL%'
                      OR REGEXP_LIKE({u}, '(^|[^A-Z0-9])AZ\s*1[01][0-9][0-9]([^0-9]|$)') THEN 'BAKI'
                    -- Simal-Qerb
                    WHEN {u} LIKE '%SEKI%' OR {u} LIKE '%SHAKI%' OR {u} LIKE '%SAKI%' OR {u} LIKE '%SHEKI%' OR {u} LIKE '%NUXA%' OR {u} LIKE '%GOYNUK%' THEN 'SEKI'
                    WHEN {u} LIKE '%QAX%' OR {u} LIKE '%GAKH%' OR {u} LIKE '%QAKH%' THEN 'QAX'
                    WHEN {u} LIKE '%ZAQATALA%' OR {u} LIKE '%ZAGATALA%' THEN 'ZAQATALA'
                    WHEN {u} LIKE '%BALAKEN%' OR {u} LIKE '%BALAKAN%' THEN 'BALAKEN'
                    WHEN {u} LIKE '%QEBELE%' OR {u} LIKE '%GABALA%' OR {u} LIKE '%QABALA%' OR {u} LIKE '%QUTQASEN%' THEN 'QEBELE'
                    WHEN {u} LIKE '%OGUZ%' OR {u} LIKE '%OGHUZ%' OR {u} LIKE '%VARTASEN%' THEN 'OGUZ'
                    -- Dagliq Sirvan
                    WHEN {u} LIKE '%ISMAYILLI%' OR {u} LIKE '%ISMAYILI%' OR {u} LIKE '%ISMAILI%' THEN 'ISMAYILLI'
                    WHEN {u} LIKE '%SAMAXI%' OR {u} LIKE '%SHAMAKHI%' OR {u} LIKE '%SHAMAKHA%' OR {u} LIKE '%SAMAKHI%' OR {u} LIKE '%GOYLER%' THEN 'SAMAXI'
                    WHEN {u} LIKE '%AGSU%' OR {u} LIKE '%AGHSU%' THEN 'AGSU'
                    -- Merkezi Aran & Mil-Mugan & Sirvan
                    WHEN {u} LIKE '%MINGECEVIR%' OR {u} LIKE '%MINGACHEVIR%' OR {u} LIKE '%MINGACEVIR%' OR {u} LIKE '%MINGECHEVIR%' THEN 'MINGECEVIR'
                    WHEN {u} LIKE '%YEVLAX%' OR {u} LIKE '%YEVLAKH%' THEN 'YEVLAX'
                    WHEN {u} LIKE '%GOYCAY%' OR {u} LIKE '%GOYCHAY%' THEN 'GOYCAY'
                    WHEN {u} LIKE '%UCAR%' OR {u} LIKE '%UJAR%' THEN 'UCAR'
                    WHEN {u} LIKE '%KURDEMIR%' OR {u} LIKE '%KYURDAMIR%' OR {u} LIKE '%KURDAMIR%' THEN 'KURDEMIR'
                    WHEN {u} LIKE '%ZERDAB%' OR {u} LIKE '%ZARDAB%' THEN 'ZERDAB'
                    WHEN {u} LIKE '%AGDAS%' OR {u} LIKE '%AGHDASH%' OR {u} LIKE '%AGDASH%' THEN 'AGDAS'
                    WHEN {u} LIKE '%BERDE%' OR {u} LIKE '%BARDA%' THEN 'BERDE'
                    WHEN {u} LIKE '%TERTER%' OR {u} LIKE '%TARTAR%' OR {u} LIKE '%MIRBESIR%' THEN 'TERTER'
                    WHEN {u} LIKE '%AGDAM%' OR {u} LIKE '%AGHDAM%' OR {u} LIKE '%QUZANLI%' THEN 'AGDAM'
                    WHEN {u} LIKE '%AGCABEDI%' OR {u} LIKE '%AGJABADI%' OR {u} LIKE '%AGCABADI%' OR {u} LIKE '%AGHCABEDI%' THEN 'AGCABEDI'
                    WHEN {u} LIKE '%BEYLEQAN%' OR {u} LIKE '%BEYLAGAN%' OR {u} LIKE '%JDANOV%' THEN 'BEYLEQAN'
                    WHEN {u} LIKE '%IMISLI%' OR {u} LIKE '%IMISHLI%' THEN 'IMISLI'
                    WHEN {u} LIKE '%SAATLI%' THEN 'SAATLI'
                    WHEN {u} LIKE '%SABIRABAD%' THEN 'SABIRABAD'
                    WHEN {u} LIKE '%HACIQABUL%' OR {u} LIKE '%HAJIGABUL%' OR {u} LIKE '%QAZI-MEMMED%' OR {u} LIKE '%QAZIMEMMED%' THEN 'HACIQABUL'
                    WHEN {u} LIKE '%SIRVAN%' OR {u} LIKE '%SHIRVAN%' OR {u} LIKE '%ELI-BAYRAMLI%' OR {u} LIKE '%ELIBAYRAMLI%' OR {u} LIKE '%ALI-BAYRAMLI%' OR {u} LIKE '%ALIBAYRAMLI%' THEN 'SIRVAN'
                    WHEN {u} LIKE '%SALYAN%' THEN 'SALYAN'
                    WHEN {u} LIKE '%NEFTCALA%' OR {u} LIKE '%NEFTCHALA%' THEN 'NEFTCALA'
                    WHEN {u} LIKE '%BILESUVAR%' OR {u} LIKE '%BILASUVAR%' THEN 'BILESUVAR'
                    -- Cenub bolgesi
                    WHEN {u} LIKE '%CELILABAD%' OR {u} LIKE '%JALILABAD%' OR {u} LIKE '%ASTRAXAN-BAZAR%' THEN 'CELILABAD'
                    WHEN {u} LIKE '%MASALLI%' THEN 'MASALLI'
                    WHEN {u} LIKE '%YARDIMLI%' THEN 'YARDIMLI'
                    WHEN {u} LIKE '%LERIK%' THEN 'LERIK'
                    WHEN {u} LIKE '%LENKERAN%' OR {u} LIKE '%LANKARAN%' OR {u} LIKE '%LENKORAN%' OR {u} LIKE '%PORT-ILIC%' OR {u} LIKE '%LIMAN%' THEN 'LENKERAN'
                    WHEN {u} LIKE '%ASTARA%' THEN 'ASTARA'
                    -- Qarabag & Serqi Zengezur
                    WHEN {u} LIKE '%SUSA%' OR {u} LIKE '%SHUSHA%' THEN 'SUSA'
                    WHEN {u} LIKE '%XANKENDI%' OR {u} LIKE '%KHANKENDI%' THEN 'XANKENDI'
                    WHEN {u} LIKE '%XOCALI%' OR {u} LIKE '%KHOJALY%' THEN 'XOCALI'
                    WHEN {u} LIKE '%XOCAVEND%' OR {u} LIKE '%XOCAVAND%' OR {u} LIKE '%KHOJAVEND%' THEN 'XOCAVEND'
                    WHEN {u} LIKE '%KELBECER%' OR {u} LIKE '%KALBAJAR%' THEN 'KELBECER'
                    WHEN {u} LIKE '%LACIN%' OR {u} LIKE '%LACHIN%' THEN 'LACIN'
                    WHEN {u} LIKE '%ZENGILAN%' OR {u} LIKE '%ZANGILAN%' THEN 'ZENGILAN'
                    WHEN {u} LIKE '%CEBRAYIL%' OR {u} LIKE '%JABRAYIL%' THEN 'CEBRAYIL'
                    WHEN {u} LIKE '%FUZULI%' OR {u} LIKE '%FIZULI%' OR {u} LIKE '%FUZUL %' OR {u} LIKE '%HORADIZ%' THEN 'FUZULI'
                    ELSE 'BAKI'
                END
                """;
        }

        public static string NormCitiesCte()
        {
            var normalizedCity = NormalizeCitySql("city_name");
            return $"""
                norm_cities AS (
                    SELECT
                        norm_name,
                        latitude,
                        longitude
                    FROM (
                        SELECT
                            {normalizedCity} AS norm_name,
                            latitude,
                            longitude,
                            ROW_NUMBER() OVER (
                                PARTITION BY {normalizedCity}
                                ORDER BY CASE WHEN UPPER(TRIM(city_name)) = {normalizedCity} THEN 0 ELSE 1 END,
                                         city_name
                            ) AS rn
                        FROM cities
                        WHERE latitude IS NOT NULL AND longitude IS NOT NULL
                    )
                    WHERE rn = 1
                ),
                baki_coord AS (
                    SELECT
                        COALESCE(MAX(latitude), 40.4092640)  AS latitude,
                        COALESCE(MAX(longitude), 49.8670920) AS longitude
                    FROM norm_cities
                    WHERE norm_name = 'BAKI'
                )
                """;
        }

        public async Task<PagedResult<AzMapTransaction>> FilterAsync(
            AzMapTransaction f,
            PageRequest? pageReq = null,
            CancellationToken ct = default)
        {
            if (pageReq is null)
            {
                var rawFilter = BuildRawFilter(f, includeCityCategory: false);
                var normSourceCity = !string.IsNullOrWhiteSpace(f.SourceCity) ? NormalizeCity(f.SourceCity) : null;
                var normSourceCityClean = !string.IsNullOrWhiteSpace(f.SourceCityClean) ? NormalizeCity(f.SourceCityClean) : null;
                var normTargetCity = !string.IsNullOrWhiteSpace(f.TargetCity) ? NormalizeCity(f.TargetCity) : null;

                var postFilter = new FilterBuilder()
                    .AddString("CANON_CITY = :SourceCity", "SourceCity", normSourceCity)
                    .AddString("CANON_CITY = :SourceCityClean", "SourceCityClean", normSourceCityClean)
                    .AddString("SOURCE_CITY_CATEGORY = UPPER(:CityCategory)", "CityCategory", f.SourceCityCategory);

                var hasTargetCity = !string.IsNullOrWhiteSpace(normTargetCity);
                if (hasTargetCity)
                    postFilter.AddString("CANON_TARGET_CITY = :TargetCity", "TargetCity", normTargetCity);

                var allParams = new DynamicParameters(rawFilter.Parameters);
                allParams.AddDynamicParams(postFilter.Parameters);

                var targetCitySelect = hasTargetCity ? "m.TARGET_CITY AS RAW_TARGET_CITY," : string.Empty;
                var targetCityGroupBy = hasTargetCity ? ",\n                            m.TARGET_CITY" : string.Empty;
                var targetCityNorm = hasTargetCity ? "COALESCE(tc.norm_name, 'BAKI') AS CANON_TARGET_CITY," : string.Empty;
                var targetCityJoin = hasTargetCity
                    ? $"\n                        LEFT JOIN norm_cities tc\n                               ON tc.norm_name = {NormalizeCitySql("rm.RAW_TARGET_CITY")}"
                    : string.Empty;

                var postWhere = string.IsNullOrEmpty(postFilter.WhereClause)
                    ? "WHERE ROWNUM > 0"
                    : $"{postFilter.WhereClause} AND ROWNUM > 0";

                // Pre-aggregate MV rows before running NormalizeCitySql (~100-1000 rows instead of millions).
                // WHERE ROWNUM > 0 prevents Oracle CBO view merging and predicate pushdown into raw_m.
                var aggSql = $"""
                    WITH raw_m AS (
                        SELECT
                            MAX(m.REPORT_MONTH)                          AS REPORT_MONTH,
                            m.BANK_NAME                                  AS BANK_NAME,
                            COALESCE(m.SOURCE_CITY_CLEAN, m.SOURCE_CITY) AS RAW_CITY,
                            {targetCitySelect}
                            SUM(m.TOTAL_AMOUNT)                          AS TOTAL_AMOUNT,
                            SUM(m.TOTAL_COUNT)                           AS TOTAL_COUNT
                        FROM pg_mv_req4_az_map m
                        {rawFilter.WhereClause}
                        GROUP BY
                            m.BANK_NAME,
                            COALESCE(m.SOURCE_CITY_CLEAN, m.SOURCE_CITY){targetCityGroupBy}
                    ),
                    {NormCitiesCte()},
                    norm_m AS (
                        SELECT
                            rm.REPORT_MONTH,
                            rm.BANK_NAME,
                            COALESCE(c.norm_name, 'BAKI') AS CANON_CITY,
                            {targetCityNorm}
                            CASE WHEN COALESCE(c.norm_name, 'BAKI') = 'BAKI' THEN 'BAKI' ELSE 'REGION' END AS SOURCE_CITY_CATEGORY,
                            COALESCE(c.latitude, bc.latitude, 40.4092640)   AS LATITUDE,
                            COALESCE(c.longitude, bc.longitude, 49.8670920) AS LONGITUDE,
                            rm.TOTAL_AMOUNT,
                            rm.TOTAL_COUNT
                        FROM raw_m rm
                        CROSS JOIN baki_coord bc
                        LEFT JOIN norm_cities c
                               ON c.norm_name = {NormalizeCitySql("rm.RAW_CITY")}{targetCityJoin}
                        WHERE ROWNUM > 0
                    ),
                    agg_m AS (
                        SELECT
                            MAX(REPORT_MONTH)      AS REPORT_MONTH,
                            BANK_NAME,
                            CANON_CITY             AS SOURCE_CITY,
                            CANON_CITY             AS SOURCE_CITY_CLEAN,
                            SOURCE_CITY_CATEGORY,
                            MAX(LATITUDE)          AS LATITUDE,
                            MAX(LONGITUDE)         AS LONGITUDE,
                            SUM(TOTAL_AMOUNT)      AS TOTAL_AMOUNT,
                            SUM(TOTAL_COUNT)       AS TOTAL_COUNT
                        FROM norm_m
                        {postWhere}
                        GROUP BY
                            BANK_NAME,
                            CANON_CITY,
                            SOURCE_CITY_CATEGORY
                    )
                    SELECT
                        am.REPORT_MONTH         AS ReportMonth,
                        am.BANK_NAME            AS BankName,
                        am.SOURCE_CITY          AS SourceCity,
                        am.SOURCE_CITY_CLEAN    AS SourceCityClean,
                        am.SOURCE_CITY_CATEGORY AS SourceCityCategory,
                        am.TOTAL_AMOUNT         AS TotalAmount,
                        am.TOTAL_COUNT          AS TotalCount,
                        am.LATITUDE             AS Latitude,
                        am.LONGITUDE            AS Longitude
                    FROM agg_m am
                    ORDER BY am.TOTAL_AMOUNT DESC
                    """;

                var allItems = (await ExecuteReadWithRetryAsync(
                    aggConn => aggConn.QueryAsync<AzMapTransaction>(
                        new CommandDefinition(
                            aggSql,
                            allParams,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct)),
                    ct)).ToList();

                return new PagedResult<AzMapTransaction>
                {
                    Items = allItems,
                    TotalCount = allItems.Count,
                    Page = 1,
                    PageSize = allItems.Count > 0 ? allItems.Count : 1
                };
            }

            var (filter, prefixCtes) = BuildPagedFilter(f);
            var ctePrefix = prefixCtes.Count > 0 ? string.Join(",\n", prefixCtes) + ",\n" : $"{NormCitiesCte()},\n";
            var countPrefix = prefixCtes.Count > 0 ? "WITH " + string.Join(",\n", prefixCtes) + "\n" : string.Empty;
            var cityKeyFromMv = NormalizeCitySql("COALESCE(pm.SOURCE_CITY_CLEAN, pm.SOURCE_CITY)");
            var pagedSql = $"""
                WITH {ctePrefix}paged_m AS (
                    SELECT
                        m.REPORT_MONTH,
                        m.BANK_NAME,
                        m.SOURCE_CITY,
                        m.SOURCE_CITY_CLEAN,
                        m.SOURCE_CITY_CATEGORY,
                        m.TOTAL_AMOUNT,
                        m.TOTAL_COUNT
                    FROM pg_mv_req4_az_map m
                    {filter.WhereClause}
                    ORDER BY m.REPORT_MONTH DESC, m.TOTAL_AMOUNT DESC
                    OFFSET :Offset ROWS FETCH NEXT :PageSize ROWS ONLY
                )
                SELECT
                    pm.REPORT_MONTH         AS ReportMonth,
                    pm.BANK_NAME            AS BankName,
                    COALESCE(c.norm_name, 'BAKI') AS SourceCity,
                    COALESCE(c.norm_name, 'BAKI') AS SourceCityClean,
                    CASE WHEN COALESCE(c.norm_name, 'BAKI') = 'BAKI' THEN 'BAKI' ELSE 'REGION' END AS SourceCityCategory,
                    pm.TOTAL_AMOUNT         AS TotalAmount,
                    pm.TOTAL_COUNT          AS TotalCount,
                    COALESCE(c.latitude, bc.latitude, 40.4092640)   AS Latitude,
                    COALESCE(c.longitude, bc.longitude, 49.8670920) AS Longitude
                FROM paged_m pm
                CROSS JOIN baki_coord bc
                LEFT JOIN norm_cities c
                       ON c.norm_name = {cityKeyFromMv}
                ORDER BY pm.REPORT_MONTH DESC, pm.TOTAL_AMOUNT DESC
                """;

            var countSql = $"{countPrefix}SELECT COUNT(*) FROM pg_mv_req4_az_map m {filter.WhereClause}";

            var dynParam = new DynamicParameters(filter.Parameters);
            dynParam.Add("Offset", (pageReq.Page - 1) * pageReq.PageSize);
            dynParam.Add("PageSize", pageReq.PageSize);

            var countTask = ExecuteReadWithRetryAsync(
                countConn => countConn.ExecuteScalarAsync<int>(
                    new CommandDefinition(
                        countSql,
                        filter.Parameters,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);

            var itemsTask = ExecuteReadWithRetryAsync(
                pageConn => pageConn.QueryAsync<AzMapTransaction>(
                    new CommandDefinition(
                        pagedSql,
                        dynParam,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);

            await Task.WhenAll(countTask, itemsTask);

            return new PagedResult<AzMapTransaction>
            {
                Items = await itemsTask,
                TotalCount = await countTask,
                Page = pageReq.Page,
                PageSize = pageReq.PageSize
            };
        }

        public async Task<IEnumerable<AzMapTransaction>> GetHeatmapDataAsync(
            string? bankName,
            string? sourceCity,
            DateTime? month,
            CancellationToken ct = default)
        {
            var rawFilter = new FilterBuilder()
                .AddString("m.BANK_NAME = :BankName", "BankName", bankName)
                .AddDateMonth("m.REPORT_MONTH", "Month", month);

            var hasSourceCity = !string.IsNullOrWhiteSpace(sourceCity);
            var allParams = new DynamicParameters(rawFilter.Parameters);
            if (hasSourceCity)
                allParams.Add("SourceCity", NormalizeCity(sourceCity));

            var cityAggWhere = hasSourceCity
                ? "WHERE CANON_CITY = :SourceCity AND ROWNUM > 0"
                : "WHERE ROWNUM > 0";

            // Collapse raw MV rows first (~100 rows), then run NormalizeCitySql and join cities.
            // WHERE ROWNUM > 0 prevents Oracle CBO view merging and predicate pushdown into raw_m.
            var sql = $"""
                WITH raw_m AS (
                    SELECT
                        COALESCE(m.SOURCE_CITY_CLEAN, m.SOURCE_CITY) AS RAW_CITY,
                        SUM(m.TOTAL_AMOUNT)                          AS TOTAL_AMOUNT,
                        SUM(m.TOTAL_COUNT)                           AS TOTAL_COUNT
                    FROM pg_mv_req4_az_map m
                    {rawFilter.WhereClause}
                    GROUP BY COALESCE(m.SOURCE_CITY_CLEAN, m.SOURCE_CITY)
                ),
                {NormCitiesCte()},
                norm_m AS (
                    SELECT
                        COALESCE(c.norm_name, 'BAKI')                   AS CANON_CITY,
                        COALESCE(c.latitude, bc.latitude, 40.4092640)   AS LATITUDE,
                        COALESCE(c.longitude, bc.longitude, 49.8670920) AS LONGITUDE,
                        rm.TOTAL_AMOUNT,
                        rm.TOTAL_COUNT
                    FROM raw_m rm
                    CROSS JOIN baki_coord bc
                    LEFT JOIN norm_cities c
                           ON c.norm_name = {NormalizeCitySql("rm.RAW_CITY")}
                    WHERE ROWNUM > 0
                ),
                city_agg AS (
                    SELECT
                        CANON_CITY        AS SOURCE_CITY_CLEAN,
                        MAX(LATITUDE)     AS LATITUDE,
                        MAX(LONGITUDE)    AS LONGITUDE,
                        SUM(TOTAL_AMOUNT) AS TOTAL_AMOUNT,
                        SUM(TOTAL_COUNT)  AS TOTAL_COUNT
                    FROM norm_m
                    {cityAggWhere}
                    GROUP BY CANON_CITY
                )
                SELECT
                    ca.SOURCE_CITY_CLEAN AS SourceCityClean,
                    ca.TOTAL_AMOUNT      AS TotalAmount,
                    ca.TOTAL_COUNT       AS TotalCount,
                    ca.LATITUDE          AS Latitude,
                    ca.LONGITUDE         AS Longitude
                FROM city_agg ca
                """;

            return await ExecuteReadWithRetryAsync(
                conn => conn.QueryAsync<AzMapTransaction>(
                    new CommandDefinition(
                        sql,
                        allParams,
                        commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                        cancellationToken: ct)),
                ct);
        }

        public async Task<IEnumerable<string>> GetDistinctCitiesAsync(
            CancellationToken ct = default)
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedCities is not null && DateTime.UtcNow < _citiesExpiry)
                return _cachedCities;

            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await _citiesLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled && _cachedCities is not null && DateTime.UtcNow < _citiesExpiry)
                    return _cachedCities;

                const string sql = """
                    SELECT DISTINCT COALESCE(SOURCE_CITY_CLEAN, SOURCE_CITY) AS RAW_CITY
                    FROM pg_mv_req4_az_map
                    WHERE COALESCE(SOURCE_CITY_CLEAN, SOURCE_CITY) IS NOT NULL
                    """;
                var rawCities = await ExecuteReadWithRetryAsync(
                    conn => conn.QueryAsync<string>(
                        new CommandDefinition(
                            sql,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct)),
                    ct);

                var list = rawCities
                    .Select(NormalizeCity)
                    .Where(IsKnownCityValue)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToList();

                if (OracleRepositoryBase.StaticCacheEnabled)
                {
                    _cachedCities = list;
                    _citiesExpiry = DateTime.UtcNow.AddHours(20);
                }
                return list;
            }
            finally
            {
                if (acquired)
                    _citiesLock.Release();
            }
        }

        public Task<IEnumerable<string>> GetDistinctRegionsAsync(
            CancellationToken ct = default)
            => GetDistinctCitiesAsync(ct);

        public async Task<IEnumerable<string>> GetDistinctBanksAsync(
            CancellationToken ct = default)
        {
            if (OracleRepositoryBase.StaticCacheEnabled && _cachedBanks is not null && DateTime.UtcNow < _banksExpiry)
                return _cachedBanks;

            // Bounded 10s lock wait; on timeout falls through unguarded (bounded by CommandTimeout 90s & MaxPoolSize 100).
            var acquired = await _banksLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
            try
            {
                if (OracleRepositoryBase.StaticCacheEnabled && _cachedBanks is not null && DateTime.UtcNow < _banksExpiry)
                    return _cachedBanks;

                const string sql = """
                    SELECT DISTINCT BANK_NAME
                    FROM pg_mv_req4_az_map
                    WHERE BANK_NAME IS NOT NULL
                    ORDER BY BANK_NAME
                    """;
                var list = (await ExecuteReadWithRetryAsync(
                    conn => conn.QueryAsync<string>(
                        new CommandDefinition(
                            sql,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct)),
                    ct)).ToList();

                if (OracleRepositoryBase.StaticCacheEnabled)
                {
                    _cachedBanks = list;
                    _banksExpiry = DateTime.UtcNow.AddHours(20);
                }
                return list;
            }
            finally
            {
                if (acquired)
                    _banksLock.Release();
            }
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
                var allCached = FilterColumnsOrder.All(col =>
                    _columnCache.TryGetValue(col == "TARGET_CITY" ? "TARGET_CITY:True" : $"{col}:False", out var entry) &&
                    now < entry.Expiry);
                if (allCached)
                {
                    foreach (var col in FilterColumnsOrder)
                    {
                        var key = col == "TARGET_CITY" ? "TARGET_CITY:True" : $"{col}:False";
                        result[col] = _columnCache[key].Values;
                    }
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
                            var allCached = FilterColumnsOrder.All(col =>
                                _columnCache.TryGetValue(col == "TARGET_CITY" ? "TARGET_CITY:True" : $"{col}:False", out var entry) &&
                                now < entry.Expiry);
                            if (allCached)
                            {
                                foreach (var col in FilterColumnsOrder)
                                {
                                    var key = col == "TARGET_CITY" ? "TARGET_CITY:True" : $"{col}:False";
                                    result[col] = _columnCache[key].Values;
                                }
                                return result;
                            }
                        }

                        const string sql = """
                            SELECT col_key, col_val
                            FROM (
                                SELECT
                                    CASE
                                        WHEN GROUPING(ACQUIRING_DEVICE_TYPE) = 0 THEN 'ACQUIRING_DEVICE_TYPE'
                                        WHEN GROUPING(TRANS_GROUP) = 0           THEN 'TRANS_GROUP'
                                        WHEN GROUPING(OPERATION_TYPE) = 0        THEN 'OPERATION_TYPE'
                                        WHEN GROUPING(TOKEN_STATUS) = 0          THEN 'TOKEN_STATUS'
                                        WHEN GROUPING(MCC) = 0                   THEN 'MCC'
                                        WHEN GROUPING(IS_ACQUIRING_CATEGORY) = 0 THEN 'IS_ACQUIRING_CATEGORY'
                                        WHEN GROUPING(TARGET_BANK_NAME) = 0      THEN 'TARGET_BANK_NAME'
                                        WHEN GROUPING(SOURCE_BANK_NAME) = 0      THEN 'SOURCE_BANK_NAME'
                                        WHEN GROUPING(TARGET_CITY) = 0           THEN 'TARGET_CITY'
                                        WHEN GROUPING(PAYMENT_SYSTEM) = 0        THEN 'PAYMENT_SYSTEM'
                                    END AS Col_Key,
                                    CASE
                                        WHEN GROUPING(ACQUIRING_DEVICE_TYPE) = 0 THEN TO_CHAR(ACQUIRING_DEVICE_TYPE)
                                        WHEN GROUPING(TRANS_GROUP) = 0           THEN TO_CHAR(TRANS_GROUP)
                                        WHEN GROUPING(OPERATION_TYPE) = 0        THEN TO_CHAR(OPERATION_TYPE)
                                        WHEN GROUPING(TOKEN_STATUS) = 0          THEN TO_CHAR(TOKEN_STATUS)
                                        WHEN GROUPING(MCC) = 0                   THEN TO_CHAR(MCC)
                                        WHEN GROUPING(IS_ACQUIRING_CATEGORY) = 0 THEN TO_CHAR(IS_ACQUIRING_CATEGORY)
                                        WHEN GROUPING(TARGET_BANK_NAME) = 0      THEN TO_CHAR(TARGET_BANK_NAME)
                                        WHEN GROUPING(SOURCE_BANK_NAME) = 0      THEN TO_CHAR(SOURCE_BANK_NAME)
                                        WHEN GROUPING(TARGET_CITY) = 0           THEN TO_CHAR(TARGET_CITY)
                                        WHEN GROUPING(PAYMENT_SYSTEM) = 0        THEN TO_CHAR(PAYMENT_SYSTEM)
                                    END AS Col_Val
                                FROM pg_mv_req4_az_map
                                GROUP BY GROUPING SETS (
                                    (ACQUIRING_DEVICE_TYPE),
                                    (TRANS_GROUP),
                                    (OPERATION_TYPE),
                                    (TOKEN_STATUS),
                                    (MCC),
                                    (IS_ACQUIRING_CATEGORY),
                                    (TARGET_BANK_NAME),
                                    (SOURCE_BANK_NAME),
                                    (TARGET_CITY),
                                    (PAYMENT_SYSTEM)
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
                            var rawList = grouped.TryGetValue(col, out var list) ? list : new List<string>();
                            if (col == "TARGET_CITY")
                            {
                                var normCities = rawList
                                    .Select(NormalizeCity)
                                    .Where(IsKnownCityValue)
                                    .Distinct(StringComparer.Ordinal)
                                    .OrderBy(x => x, StringComparer.Ordinal)
                                    .ToList();
                                result[col] = normCities;
                                if (OracleRepositoryBase.StaticCacheEnabled)
                                {
                                    _columnCache["TARGET_CITY:False"] = (rawList, expiry);
                                    _columnCache["TARGET_CITY:True"] = (normCities, expiry);
                                }
                            }
                            else
                            {
                                result[col] = rawList;
                                if (OracleRepositoryBase.StaticCacheEnabled)
                                    _columnCache[$"{col}:False"] = (rawList, expiry);
                            }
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
                result[col] = (await GetDistinctColumnValuesAsync(col, col == "TARGET_CITY", ct)).ToList();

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
                var allCached = FilterColumnsOrder.All(col =>
                    _columnCache.TryGetValue($"{col}:False", out var entry) && now < entry.Expiry);
                if (allCached && _columnCache.TryGetValue("TARGET_CITY:True", out var cityEntry) && now < cityEntry.Expiry)
                    return true;

                const string sql = """
                    SELECT
                        CASE
                            WHEN GROUPING(ACQUIRING_DEVICE_TYPE) = 0 THEN 'ACQUIRING_DEVICE_TYPE'
                            WHEN GROUPING(TRANS_GROUP) = 0           THEN 'TRANS_GROUP'
                            WHEN GROUPING(OPERATION_TYPE) = 0        THEN 'OPERATION_TYPE'
                            WHEN GROUPING(TOKEN_STATUS) = 0          THEN 'TOKEN_STATUS'
                            WHEN GROUPING(MCC) = 0                   THEN 'MCC'
                            WHEN GROUPING(IS_ACQUIRING_CATEGORY) = 0 THEN 'IS_ACQUIRING_CATEGORY'
                            WHEN GROUPING(TARGET_BANK_NAME) = 0      THEN 'TARGET_BANK_NAME'
                            WHEN GROUPING(SOURCE_BANK_NAME) = 0      THEN 'SOURCE_BANK_NAME'
                            WHEN GROUPING(TARGET_CITY) = 0           THEN 'TARGET_CITY'
                            WHEN GROUPING(PAYMENT_SYSTEM) = 0        THEN 'PAYMENT_SYSTEM'
                        END AS Col_Key,
                        CASE
                            WHEN GROUPING(ACQUIRING_DEVICE_TYPE) = 0 THEN TO_CHAR(ACQUIRING_DEVICE_TYPE)
                            WHEN GROUPING(TRANS_GROUP) = 0           THEN TO_CHAR(TRANS_GROUP)
                            WHEN GROUPING(OPERATION_TYPE) = 0        THEN TO_CHAR(OPERATION_TYPE)
                            WHEN GROUPING(TOKEN_STATUS) = 0          THEN TO_CHAR(TOKEN_STATUS)
                            WHEN GROUPING(MCC) = 0                   THEN TO_CHAR(MCC)
                            WHEN GROUPING(IS_ACQUIRING_CATEGORY) = 0 THEN TO_CHAR(IS_ACQUIRING_CATEGORY)
                            WHEN GROUPING(TARGET_BANK_NAME) = 0      THEN TO_CHAR(TARGET_BANK_NAME)
                            WHEN GROUPING(SOURCE_BANK_NAME) = 0      THEN TO_CHAR(SOURCE_BANK_NAME)
                            WHEN GROUPING(TARGET_CITY) = 0           THEN TO_CHAR(TARGET_CITY)
                            WHEN GROUPING(PAYMENT_SYSTEM) = 0        THEN TO_CHAR(PAYMENT_SYSTEM)
                        END AS Col_Val
                    FROM pg_mv_req4_az_map
                    GROUP BY GROUPING SETS (
                        (ACQUIRING_DEVICE_TYPE),
                        (TRANS_GROUP),
                        (OPERATION_TYPE),
                        (TOKEN_STATUS),
                        (MCC),
                        (IS_ACQUIRING_CATEGORY),
                        (TARGET_BANK_NAME),
                        (SOURCE_BANK_NAME),
                        (TARGET_CITY),
                        (PAYMENT_SYSTEM)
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
                    var vals = grouped.TryGetValue(col, out var list) ? list : new List<string>();
                    _columnCache[$"{col}:False"] = (vals, expiry);
                }

                var rawTargetCities = grouped.TryGetValue("TARGET_CITY", out var tc) ? tc : new List<string>();
                var normCities = rawTargetCities
                    .Select(NormalizeCity)
                    .Where(IsKnownCityValue)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToList();
                _columnCache["TARGET_CITY:True"] = (normCities, expiry);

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

        private static bool IsKnownCityValue(string? value)
            => !string.IsNullOrWhiteSpace(value)
               && !value.Equals("DIGER", StringComparison.OrdinalIgnoreCase)
               && !value.Equals("DİGƏR", StringComparison.OrdinalIgnoreCase)
               && !value.Equals("NAMELUM", StringComparison.OrdinalIgnoreCase)
               && !value.Equals("NAMƏLUM", StringComparison.OrdinalIgnoreCase)
               && !value.Equals("OTHER", StringComparison.OrdinalIgnoreCase)
               && !value.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase);

        public static string NormalizeCity(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "BAKI";

            var trimmed = raw.Trim().Replace("\u0307", "");
            var chars = new char[trimmed.Length];
            for (int i = 0; i < trimmed.Length; i++)
            {
                chars[i] = trimmed[i] switch
                {
                    'Ə' or 'ə' => 'E',
                    'Ğ' or 'ğ' => 'G',
                    'İ' or 'ı' => 'I',
                    'Ö' or 'ö' => 'O',
                    'Ş' or 'ş' => 'S',
                    'Ü' or 'ü' => 'U',
                    'Ç' or 'ç' => 'C',
                    var c => char.ToUpperInvariant(c)
                };
            }
            var u = new string(chars).Trim();
            if (string.IsNullOrEmpty(u) || u is "NAMELUM" or "DIGER" or "OTHER" or "UNKNOWN") return "BAKI";

            if (u.Contains("ORDUBAD")) return "ORDUBAD";
            if (u.Contains("CULFA") || u.Contains("JULFA")) return "CULFA";
            if (u.Contains("SERUR") || u.Contains("SHARUR")) return "SERUR";
            if (u.Contains("SAHBUZ") || u.Contains("SHAHBUZ")) return "SAHBUZ";
            if (u.Contains("BABEK")) return "BABEK";
            if (u.Contains("KENGERLI") || u.Contains("KANGARLI")) return "KENGERLI";
            if (u.Contains("SEDEREK") || u.Contains("SADARAK")) return "SEDEREK";
            if (u.Contains("NAXCIVAN") || u.Contains("NAKHCHIVAN") || u.Contains("NAKHICHEVAN") || u.Contains("NAXCHIVAN")) return "NAXCIVAN";

            if (u.Contains("QUBADLI") || u.Contains("GUBADLY")) return "QUBADLI";
            if (u.Contains("QUBA") || u.Contains("GUBA")) return "QUBA";
            if (u.Contains("QUSAR") || u.Contains("GUSAR")) return "QUSAR";
            if (u.Contains("XACMAZ") || u.Contains("KHACHMAZ") || u.Contains("XACHMAZ") || u.Contains("XUDAT") || u.Contains("NABRAN")) return "XACMAZ";
            if (u.Contains("SABRAN") || u.Contains("SHABRAN") || u.Contains("DEVECI") || u.Contains("DEVECHI")) return "SABRAN";
            if (u.Contains("SIYEZEN") || u.Contains("SIYAZAN")) return "SIYEZEN";
            if (u.Contains("XIZI") || u.Contains("KHIZI")) return "XIZI";

            if (u.Contains("SUMQAYIT") || u.Contains("SUMGAYIT") || u.Contains("SUMGAIT") || u.Contains("SUMQAYT") || u.Contains("CORAT") ||
                Regex.IsMatch(u, @"(^|[^A-Z0-9])AZ\s*50[0-9][0-9]([^0-9]|$)")) return "SUMQAYIT";
            if (u.Contains("QOBUSTAN") || u.Contains("GOBUSTAN") || u.Contains("MEREZE")) return "QOBUSTAN";
            if (u.Contains("ABSERON") || u.Contains("ABSHERON") || u.Contains("XIRDALAN") || u.Contains("KHIRDALAN") || u.Contains("MASAZIR") || u.Contains("HOKMELI") || u.Contains("QOBU")) return "ABSERON";

            if (u.Contains("GENCE") || u.Contains("GANJA") || u.Contains("GANCA") || u.Contains("KEPEZ") || u.Contains("KAPAZ") ||
                Regex.IsMatch(u, @"(^|[^A-Z0-9])AZ\s*20[0-9][0-9]([^0-9]|$)")) return "GENCE";
            if (u.Contains("NAFTALAN")) return "NAFTALAN";
            if (u.Contains("GORANBOY")) return "GORANBOY";
            if (u.Contains("GOYGOL") || u.Contains("GOYGEL") || u.Contains("XANLAR") || u.Contains("KHANLAR")) return "GOYGOL";
            if (u.Contains("SAMUX") || u.Contains("SAMUKH")) return "SAMUX";
            if (u.Contains("DASKESEN") || u.Contains("DASHKESEN") || u.Contains("DASHKASAN")) return "DASKESEN";
            if (u.Contains("GEDEBEY") || u.Contains("GADABAY") || u.Contains("GADABEY")) return "GEDEBEY";
            if (u.Contains("SEMKIR") || u.Contains("SHAMKIR") || u.Contains("SAMKIR")) return "SEMKIR";
            if (u.Contains("TOVUZ")) return "TOVUZ";
            if (u.Contains("AGSTAFA") || u.Contains("AGHSTAFA") || u.Contains("ASTAFA")) return "AGSTAFA";
            if (u.Contains("QAZAX") || u.Contains("GAZAKH") || u.Contains("KAZAKH")) return "QAZAX";

            if (u.Contains("BAKI") || u.Contains("BAKU") ||
                u.Contains("BINAQADI") || u.Contains("BINAGADI") ||
                u.Contains("YASAMAL") || u.Contains("XETAI") || u.Contains("KHATAI") || u.Contains("XATAI") ||
                u.Contains("SABUNCU") || u.Contains("SABUNCHU") ||
                u.Contains("SURAXANI") || u.Contains("SURAKHANI") ||
                u.Contains("NERIMANOV") || u.Contains("NARIMANOV") ||
                u.Contains("NESIMI") || u.Contains("NASIMI") ||
                u.Contains("NIZAMI") ||
                u.Contains("SEBAIL") || u.Contains("SABAIL") ||
                u.Contains("QARADAG") || u.Contains("GARADAG") ||
                u.Contains("XEZER") || u.Contains("KHAZAR") || u.Contains("XAZAR") ||
                u.Contains("PIRALLAHI") ||
                u.Contains("BAKIXANOV") || u.Contains("EHMEDLI") || u.Contains("AHMADLI") || u.Contains("AHMEDLI") ||
                u.Contains("GUNESLI") || u.Contains("GUNASHLI") || u.Contains("HOVSAN") ||
                u.Contains("LOKBATAN") || u.Contains("MERDEKAN") || u.Contains("MARDAKAN") ||
                u.Contains("BUZOVNA") || u.Contains("BILGEH") || u.Contains("NARDARAN") ||
                u.Contains("MASTAGA") || u.Contains("MASHTAGA") || u.Contains("ZABRAT") ||
                u.Contains("RAMANA") || u.Contains("BADAMDAR") || u.Contains("BAYIL") ||
                u.Contains("KESLE") || u.Contains("KESHLA") || u.Contains("BILECERI") || u.Contains("BILAJARI") ||
                u.Contains("QARACUXUR") || u.Contains("EMIRCAN") || u.Contains("BULBULE") ||
                u.Contains("SULUTEPE") || u.Contains("MEHEMMEDI") || u.Contains("MEHDIABAD") ||
                u.Contains("TURKAN") || u.Contains("ZIRE") || u.Contains("SANGACAL") ||
                Regex.IsMatch(u, @"(^|[^A-Z0-9])AZ\s*1[01][0-9][0-9]([^0-9]|$)")) return "BAKI";

            if (u.Contains("SEKI") || u.Contains("SHAKI") || u.Contains("SAKI") || u.Contains("SHEKI") || u.Contains("NUXA") || u.Contains("GOYNUK")) return "SEKI";
            if (u.Contains("QAX") || u.Contains("GAKH") || u.Contains("QAKH")) return "QAX";
            if (u.Contains("ZAQATALA") || u.Contains("ZAGATALA")) return "ZAQATALA";
            if (u.Contains("BALAKEN") || u.Contains("BALAKAN")) return "BALAKEN";
            if (u.Contains("QEBELE") || u.Contains("GABALA") || u.Contains("QABALA") || u.Contains("QUTQASEN")) return "QEBELE";
            if (u.Contains("OGUZ") || u.Contains("OGHUZ") || u.Contains("VARTASEN")) return "OGUZ";

            if (u.Contains("ISMAYILLI") || u.Contains("ISMAYILI") || u.Contains("ISMAILI")) return "ISMAYILLI";
            if (u.Contains("SAMAXI") || u.Contains("SHAMAKHI") || u.Contains("SHAMAKHA") || u.Contains("SAMAKHI") || u.Contains("GOYLER")) return "SAMAXI";
            if (u.Contains("AGSU") || u.Contains("AGHSU")) return "AGSU";

            if (u.Contains("MINGECEVIR") || u.Contains("MINGACHEVIR") || u.Contains("MINGACEVIR") || u.Contains("MINGECHEVIR")) return "MINGECEVIR";
            if (u.Contains("YEVLAX") || u.Contains("YEVLAKH")) return "YEVLAX";
            if (u.Contains("GOYCAY") || u.Contains("GOYCHAY")) return "GOYCAY";
            if (u.Contains("UCAR") || u.Contains("UJAR")) return "UCAR";
            if (u.Contains("KURDEMIR") || u.Contains("KYURDAMIR") || u.Contains("KURDAMIR")) return "KURDEMIR";
            if (u.Contains("ZERDAB") || u.Contains("ZARDAB")) return "ZERDAB";
            if (u.Contains("AGDAS") || u.Contains("AGHDASH") || u.Contains("AGDASH")) return "AGDAS";
            if (u.Contains("BERDE") || u.Contains("BARDA")) return "BERDE";
            if (u.Contains("TERTER") || u.Contains("TARTAR") || u.Contains("MIRBESIR")) return "TERTER";
            if (u.Contains("AGDAM") || u.Contains("AGHDAM") || u.Contains("QUZANLI")) return "AGDAM";
            if (u.Contains("AGCABEDI") || u.Contains("AGJABADI") || u.Contains("AGCABADI") || u.Contains("AGHCABEDI")) return "AGCABEDI";
            if (u.Contains("BEYLEQAN") || u.Contains("BEYLAGAN") || u.Contains("JDANOV")) return "BEYLEQAN";
            if (u.Contains("IMISLI") || u.Contains("IMISHLI")) return "IMISLI";
            if (u.Contains("SAATLI")) return "SAATLI";
            if (u.Contains("SABIRABAD")) return "SABIRABAD";
            if (u.Contains("HACIQABUL") || u.Contains("HAJIGABUL") || u.Contains("QAZI-MEMMED") || u.Contains("QAZIMEMMED")) return "HACIQABUL";
            if (u.Contains("SIRVAN") || u.Contains("SHIRVAN") || u.Contains("ELI-BAYRAMLI") || u.Contains("ELIBAYRAMLI") || u.Contains("ALI-BAYRAMLI") || u.Contains("ALIBAYRAMLI")) return "SIRVAN";
            if (u.Contains("SALYAN")) return "SALYAN";
            if (u.Contains("NEFTCALA") || u.Contains("NEFTCHALA")) return "NEFTCALA";
            if (u.Contains("BILESUVAR") || u.Contains("BILASUVAR")) return "BILESUVAR";

            if (u.Contains("CELILABAD") || u.Contains("JALILABAD") || u.Contains("ASTRAXAN-BAZAR")) return "CELILABAD";
            if (u.Contains("MASALLI")) return "MASALLI";
            if (u.Contains("YARDIMLI")) return "YARDIMLI";
            if (u.Contains("LERIK")) return "LERIK";
            if (u.Contains("LENKERAN") || u.Contains("LANKARAN") || u.Contains("LENKORAN") || u.Contains("PORT-ILIC") || u.Contains("LIMAN")) return "LENKERAN";
            if (u.Contains("ASTARA")) return "ASTARA";

            if (u.Contains("SUSA") || u.Contains("SHUSHA")) return "SUSA";
            if (u.Contains("XANKENDI") || u.Contains("KHANKENDI")) return "XANKENDI";
            if (u.Contains("XOCALI") || u.Contains("KHOJALY")) return "XOCALI";
            if (u.Contains("XOCAVEND") || u.Contains("XOCAVAND") || u.Contains("KHOJAVEND")) return "XOCAVEND";
            if (u.Contains("KELBECER") || u.Contains("KALBAJAR")) return "KELBECER";
            if (u.Contains("LACIN") || u.Contains("LACHIN")) return "LACIN";
            if (u.Contains("ZENGILAN") || u.Contains("ZANGILAN")) return "ZENGILAN";
            if (u.Contains("CEBRAYIL") || u.Contains("JABRAYIL")) return "CEBRAYIL";
            if (u.Contains("FUZULI") || u.Contains("FIZULI") || u.Contains("FUZUL ") || u.Contains("HORADIZ")) return "FUZULI";

            return "BAKI";
        }

        public async Task<IEnumerable<string>> GetDistinctColumnValuesAsync(
            string columnName,
            bool normalizeCity = false,
            CancellationToken ct = default)
        {
            if (!AllowedFilterColumns.Contains(columnName))
                return Array.Empty<string>();

            var cacheKey = $"{columnName}:{normalizeCity}";
            if (OracleRepositoryBase.StaticCacheEnabled && _columnCache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow < cached.Expiry)
                return cached.Values;

            if (OracleRepositoryBase.StaticCacheEnabled &&
                await TryWarmAllColumnsAsync(ct) &&
                _columnCache.TryGetValue(cacheKey, out cached) &&
                DateTime.UtcNow < cached.Expiry)
            {
                return cached.Values;
            }

            var sql = $"""
                SELECT DISTINCT TO_CHAR({columnName}) AS VAL
                FROM pg_mv_req4_az_map
                WHERE {columnName} IS NOT NULL
                ORDER BY VAL
                """;

            try
            {
                var rawValues = await ExecuteReadWithRetryAsync(
                    conn => conn.QueryAsync<string>(
                        new CommandDefinition(
                            sql,
                            commandTimeout: OracleConnectionFactory.DefaultCommandTimeoutSeconds,
                            cancellationToken: ct)),
                    ct);

                var list = normalizeCity
                    ? rawValues
                        .Select(NormalizeCity)
                        .Where(IsKnownCityValue)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(x => x, StringComparer.Ordinal)
                        .ToList()
                    : rawValues
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .ToList();

                if (OracleRepositoryBase.StaticCacheEnabled)
                    _columnCache[cacheKey] = (list, DateTime.UtcNow.AddHours(20));
                return list;
            }
            catch (OracleException ex) when (ex.Number == 904)
            {
                var empty = new List<string>();
                if (OracleRepositoryBase.StaticCacheEnabled)
                    _columnCache[cacheKey] = (empty, DateTime.UtcNow.AddHours(20));
                return empty;
            }
        }
    }
}