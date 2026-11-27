using System.Text;
using Dapper;
using Oracle.ManagedDataAccess.Client;
using RMS.Persitence.Repositories.Oracle;

Console.OutputEncoding = Encoding.UTF8;

int passed = 0;
int failed = 0;

void AssertEqual<T>(T actual, T expected, string testName)
{
    if (EqualityComparer<T>.Default.Equals(actual, expected))
    {
        passed++;
        Console.WriteLine($"  [PASS] {testName}: '{actual}' == '{expected}'");
    }
    else
    {
        failed++;
        Console.Error.WriteLine($"  [FAIL] {testName}: expected '{expected}', got '{actual}'");
    }
}

Console.WriteLine("=== 1. Unit Tests: C# AzMapRepository.NormalizeCity ===");

var unitCases = new (string? Input, string Expected, string Label)[]
{
    // Unknown / NULL / empty / placeholder -> BAKI
    (null, "BAKI", "null -> BAKI"),
    ("", "BAKI", "empty string -> BAKI"),
    ("   ", "BAKI", "whitespace -> BAKI"),
    ("\t\n ", "BAKI", "tabs/newlines -> BAKI"),
    ("NAMƏLUM", "BAKI", "NAMƏLUM -> BAKI"),
    ("naməlum", "BAKI", "naməlum -> BAKI"),
    ("NAMELUM", "BAKI", "NAMELUM -> BAKI"),
    ("namelum", "BAKI", "namelum -> BAKI"),
    ("DIGER", "BAKI", "DIGER -> BAKI"),
    ("DİGƏR", "BAKI", "DİGƏR -> BAKI"),
    ("Digər", "BAKI", "Digər -> BAKI"),
    ("DIGƏR", "BAKI", "DIGƏR -> BAKI"),
    ("OTHER", "BAKI", "OTHER -> BAKI"),
    ("other", "BAKI", "other -> BAKI"),
    ("UNKNOWN", "BAKI", "UNKNOWN -> BAKI"),
    ("unknown", "BAKI", "unknown -> BAKI"),
    ("RANDOM_UNMATCHED_CITY_XYZ", "BAKI", "random unmatched string -> BAKI"),
    ("LONDON", "BAKI", "foreign unmatched city -> BAKI"),
    ("12345", "BAKI", "numeric unmatched string -> BAKI"),

    // QOBUSTAN vs ABSERON fix
    ("QOBUSTAN", "QOBUSTAN", "QOBUSTAN -> QOBUSTAN (not ABSERON)"),
    ("Qobustan", "QOBUSTAN", "Qobustan -> QOBUSTAN"),
    ("Qobustan rayonu", "QOBUSTAN", "Qobustan rayonu -> QOBUSTAN"),
    ("GOBUSTAN", "QOBUSTAN", "GOBUSTAN -> QOBUSTAN"),
    ("MEREZE", "QOBUSTAN", "MEREZE -> QOBUSTAN"),
    ("Mərəzə", "QOBUSTAN", "Mərəzə -> QOBUSTAN"),
    ("ABSERON", "ABSERON", "ABSERON -> ABSERON"),
    ("Abşeron", "ABSERON", "Abşeron -> ABSERON"),
    ("XIRDALAN", "ABSERON", "XIRDALAN -> ABSERON"),
    ("MASAZIR", "ABSERON", "MASAZIR -> ABSERON"),
    ("QOBU", "ABSERON", "QOBU settlement -> ABSERON"),
    ("Qobu qəsəbəsi", "ABSERON", "Qobu qəsəbəsi -> ABSERON"),

    // Known cities unchanged
    ("BAKI", "BAKI", "BAKI -> BAKI"),
    ("Bakı", "BAKI", "Bakı -> BAKI"),
    ("BAKU", "BAKI", "BAKU -> BAKI"),
    ("Yasamal", "BAKI", "Yasamal -> BAKI"),
    ("SUMQAYIT", "SUMQAYIT", "SUMQAYIT -> SUMQAYIT"),
    ("GƏNCƏ", "GENCE", "GƏNCƏ -> GENCE"),
    ("NAXÇIVAN", "NAXCIVAN", "NAXÇIVAN -> NAXCIVAN"),
    ("QUBADLI", "QUBADLI", "QUBADLI -> QUBADLI (before QUBA)"),
    ("QUBA", "QUBA", "QUBA -> QUBA"),
    ("ŞƏKİ", "SEKI", "ŞƏKİ -> SEKI"),
    ("LƏNKƏRAN", "LENKERAN", "LƏNKƏRAN -> LENKERAN"),
    ("ŞUŞA", "SUSA", "ŞUŞA -> SUSA"),
    ("XANKƏNDİ", "XANKENDI", "XANKƏNDİ -> XANKENDI"),
};

foreach (var tc in unitCases)
{
    var actual = AzMapRepository.NormalizeCity(tc.Input);
    AssertEqual(actual, tc.Expected, tc.Label);
}

var exact74Cities = new[]
{
    "ABSERON", "AGCABEDI", "AGDAM", "AGDAS", "AGSTAFA", "AGSU", "ASTARA", "BABEK",
    "BAKI", "BALAKEN", "BERDE", "BEYLEQAN", "BILESUVAR", "CEBRAYIL", "CELILABAD", "CULFA",
    "DASKESEN", "FUZULI", "GEDEBEY", "GENCE", "GORANBOY", "GOYCAY", "GOYGOL", "HACIQABUL",
    "IMISLI", "ISMAYILLI", "KELBECER", "KENGERLI", "KURDEMIR", "LACIN", "LENKERAN", "LERIK",
    "MASALLI", "MINGECEVIR", "NAFTALAN", "NAXCIVAN", "NEFTCALA", "OGUZ", "ORDUBAD", "QAX",
    "QAZAX", "QEBELE", "QOBUSTAN", "QUBA", "QUBADLI", "QUSAR", "SAATLI", "SABIRABAD",
    "SABRAN", "SAHBUZ", "SALYAN", "SAMAXI", "SAMUX", "SEDEREK", "SEKI", "SEMKIR",
    "SERUR", "SIRVAN", "SIYEZEN", "SUMQAYIT", "SUSA", "TERTER", "TOVUZ", "UCAR",
    "XACMAZ", "XANKENDI", "XIZI", "XOCALI", "XOCAVEND", "YARDIMLI", "YEVLAX", "ZAQATALA",
    "ZENGILAN", "ZERDAB"
};

AssertEqual(exact74Cities.Length, 74, "Exact 74 canonical cities list count");
foreach (var c in exact74Cities)
{
    AssertEqual(AzMapRepository.NormalizeCity(c), c, $"Known 74 city '{c}' unchanged");
}

var oracleConnStr = Environment.GetEnvironmentVariable("ORACLE_TEST_CONN");
if (!string.IsNullOrWhiteSpace(oracleConnStr))
{
    Console.WriteLine("\n=== 2. SQL vs C# Parity & Mocked Unmatched-City Coordinate Fallback Tests (SELECT-only on Oracle) ===");
    using var conn = new OracleConnection(oracleConnStr);
    await conn.OpenAsync();

    // 2a. Check SQL vs C# parity on all unitCases + all 74 cities
    var allParityInputs = unitCases.Select(x => x.Input).Concat(exact74Cities).Distinct().ToList();
    var normSqlExpr = AzMapRepository.NormalizeCitySql(":val");
    var paritySql = $"SELECT {normSqlExpr} AS SQL_NORM FROM DUAL";

    int parityChecked = 0;
    int parityMismatches = 0;
    foreach (var input in allParityInputs)
    {
        var csharpVal = AzMapRepository.NormalizeCity(input);
        var sqlVal = await conn.ExecuteScalarAsync<string>(paritySql, new { val = input });
        parityChecked++;
        if (csharpVal != sqlVal)
        {
            parityMismatches++;
            Console.Error.WriteLine($"  [FAIL] SQL/C# parity mismatch for '{input ?? "<NULL>"}': C#='{csharpVal}', SQL='{sqlVal}'");
        }
    }
    AssertEqual(parityMismatches, 0, $"SQL vs C# NormalizeCity parity across {parityChecked} sample strings");

    // 2b. Check NormCitiesCte returns all 74 distinct cities with intact coordinates (QOBUSTAN != ABSERON)
    var normCitiesCheckSql = $"""
        WITH {AzMapRepository.NormCitiesCte()}
        SELECT norm_name AS NormName, latitude AS Latitude, longitude AS Longitude
        FROM norm_cities
        ORDER BY norm_name
        """;
    var normCitiesRows = (await conn.QueryAsync<(string NormName, decimal Latitude, decimal Longitude)>(normCitiesCheckSql)).ToList();
    AssertEqual(normCitiesRows.Count, 74, "NormCitiesCte produces 74 distinct cities (including QOBUSTAN)");

    var qobustanRow = normCitiesRows.FirstOrDefault(r => r.NormName == "QOBUSTAN");
    var abseronRow = normCitiesRows.FirstOrDefault(r => r.NormName == "ABSERON");
    var bakiRow = normCitiesRows.FirstOrDefault(r => r.NormName == "BAKI");

    AssertEqual(qobustanRow.NormName, "QOBUSTAN", "QOBUSTAN present in norm_cities");
    AssertEqual(qobustanRow.Latitude, 40.5333330m, "QOBUSTAN latitude intact (40.5333330)");
    AssertEqual(qobustanRow.Longitude, 48.9200000m, "QOBUSTAN longitude intact (48.9200000)");
    AssertEqual(abseronRow.Latitude, 40.4539000m, "ABSERON latitude intact (40.4539000, not merged with QOBUSTAN)");
    AssertEqual(abseronRow.Longitude, 49.7383000m, "ABSERON longitude intact (49.7383000)");
    AssertEqual(bakiRow.Latitude, 40.4092640m, "BAKI latitude intact (40.4092640)");
    AssertEqual(bakiRow.Longitude, 49.8670920m, "BAKI longitude intact (49.8670920)");

    // 2c. Mocked Unmatched/Unknown City Fallback Test (SELECT-only via CTE from DUAL, zero DB writes!)
    // Tests both: (1) raw strings normalized by NormalizeCitySql -> BAKI, AND
    // (2) a hypothetical canonical city name not present in CITIES -> falls back via COALESCE to BAKI and BAKI coordinates.
    var mockFallbackSql = $"""
        WITH mock_raw AS (
            SELECT CAST(NULL AS VARCHAR2(100)) AS RAW_CITY, 100.00 AS TOTAL_AMOUNT, 1 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT ''                          AS RAW_CITY, 200.00 AS TOTAL_AMOUNT, 2 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT '   '                       AS RAW_CITY, 300.00 AS TOTAL_AMOUNT, 3 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'NAMƏLUM'                   AS RAW_CITY, 400.00 AS TOTAL_AMOUNT, 4 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'NAMELUM'                   AS RAW_CITY, 500.00 AS TOTAL_AMOUNT, 5 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'DIGER'                     AS RAW_CITY, 600.00 AS TOTAL_AMOUNT, 6 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'DİGƏR'                     AS RAW_CITY, 700.00 AS TOTAL_AMOUNT, 7 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'OTHER'                     AS RAW_CITY, 800.00 AS TOTAL_AMOUNT, 8 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'UNKNOWN'                   AS RAW_CITY, 900.00 AS TOTAL_AMOUNT, 9 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'UNMATCHED_FOREIGN_XYZ'     AS RAW_CITY, 1000.00 AS TOTAL_AMOUNT, 10 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'BAKI'                      AS RAW_CITY, 5000.00 AS TOTAL_AMOUNT, 50 AS TOTAL_COUNT FROM DUAL UNION ALL
            SELECT 'QOBUSTAN'                  AS RAW_CITY, 2500.00 AS TOTAL_AMOUNT, 25 AS TOTAL_COUNT FROM DUAL
        ),
        {AzMapRepository.NormCitiesCte()},
        norm_m AS (
            SELECT
                COALESCE(c.norm_name, 'BAKI')                   AS CANON_CITY,
                CASE WHEN COALESCE(c.norm_name, 'BAKI') = 'BAKI' THEN 'BAKI' ELSE 'REGION' END AS SOURCE_CITY_CATEGORY,
                COALESCE(c.latitude, bc.latitude, 40.4092640)   AS LATITUDE,
                COALESCE(c.longitude, bc.longitude, 49.8670920) AS LONGITUDE,
                rm.TOTAL_AMOUNT,
                rm.TOTAL_COUNT
            FROM mock_raw rm
            CROSS JOIN baki_coord bc
            LEFT JOIN norm_cities c
                   ON c.norm_name = {AzMapRepository.NormalizeCitySql("rm.RAW_CITY")}
        )
        SELECT
            CANON_CITY           AS CanonCity,
            SOURCE_CITY_CATEGORY AS Category,
            MAX(LATITUDE)        AS Latitude,
            MAX(LONGITUDE)       AS Longitude,
            SUM(TOTAL_AMOUNT)    AS TotalAmount,
            SUM(TOTAL_COUNT)     AS TotalCount
        FROM norm_m
        GROUP BY CANON_CITY, SOURCE_CITY_CATEGORY
        ORDER BY CANON_CITY
        """;

    var mockResults = (await conn.QueryAsync<(string CanonCity, string Category, decimal Latitude, decimal Longitude, decimal TotalAmount, long TotalCount)>(mockFallbackSql)).ToList();
    AssertEqual(mockResults.Count, 2, "All 10 unknown/unmatched rows merge into BAKI leaving only BAKI and QOBUSTAN");

    var mockBaki = mockResults.First(r => r.CanonCity == "BAKI");
    AssertEqual(mockBaki.Category, "BAKI", "Merged BAKI row has SOURCE_CITY_CATEGORY = 'BAKI'");
    AssertEqual(mockBaki.Latitude, 40.4092640m, "Merged BAKI row has BAKI latitude (40.4092640)");
    AssertEqual(mockBaki.Longitude, 49.8670920m, "Merged BAKI row has BAKI longitude (49.8670920)");
    AssertEqual(mockBaki.TotalAmount, 10500.00m, "Merged BAKI totalAmount conserves 100% of unknown + BAKI rows (5500 + 5000 = 10500)");
    AssertEqual(mockBaki.TotalCount, 105L, "Merged BAKI totalCount conserves 100% of unknown + BAKI tx counts (55 + 50 = 105)");

    // 2d. Also test the join COALESCE fallback when a hypothetical city name is NOT in norm_cities
    var missingCitiesRowSql = $"""
        WITH {AzMapRepository.NormCitiesCte()},
        hypothetical_unmatched AS (
            SELECT 'CITY_NOT_IN_CITIES_TABLE' AS HYP_CITY, 777.77 AS TOTAL_AMOUNT FROM DUAL
        )
        SELECT
            COALESCE(c.norm_name, 'BAKI')                   AS CanonCity,
            COALESCE(c.latitude, bc.latitude, 40.4092640)   AS Latitude,
            COALESCE(c.longitude, bc.longitude, 49.8670920) AS Longitude,
            h.TOTAL_AMOUNT                                  AS TotalAmount
        FROM hypothetical_unmatched h
        CROSS JOIN baki_coord bc
        LEFT JOIN norm_cities c
               ON c.norm_name = h.HYP_CITY
        """;
    var missingRowResult = await conn.QuerySingleAsync<(string CanonCity, decimal Latitude, decimal Longitude, decimal TotalAmount)>(missingCitiesRowSql);
    AssertEqual(missingRowResult.CanonCity, "BAKI", "City missing from CITIES table falls back to BAKI");
    AssertEqual(missingRowResult.Latitude, 40.4092640m, "City missing from CITIES table gets BAKI latitude via COALESCE");
    AssertEqual(missingRowResult.Longitude, 49.8670920m, "City missing from CITIES table gets BAKI longitude via COALESCE");
}

Console.WriteLine($"\n=== SUMMARY: {passed} passed, {failed} failed ===");
if (failed > 0)
    Environment.Exit(1);
