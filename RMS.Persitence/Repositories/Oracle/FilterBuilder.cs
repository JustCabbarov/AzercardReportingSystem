using System.Collections.Generic;
using System.Data;
using Dapper;

namespace RMS.Persitence.Repositories.Oracle
{
    public class FilterBuilder
    {
        private readonly List<string> _conditions = [];
        private readonly DynamicParameters _param = new();

        /// <summary>
        /// Ümumi tip üçün — null (və ya boş string) olduqda şərt əlavə edilmir.
        /// String üçün AddString istifadə et.
        /// </summary>
        public FilterBuilder Add(string condition, string paramName, object? value)
        {
            if (value is null) return this;
            if (value is string s)
            {
                if (string.IsNullOrWhiteSpace(s)) return this;
                _conditions.Add(condition);
                _param.Add(paramName, s.Trim());
                return this;
            }
            _conditions.Add(condition);
            _param.Add(paramName, value);
            return this;
        }

        /// <summary>
        /// String sahələr üçün — null və ya boş olduqda şərt əlavə edilmir.
        /// </summary>
        public FilterBuilder AddString(string condition, string paramName, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return this;
            _conditions.Add(condition);
            _param.Add(paramName, value.Trim());
            return this;
        }

        /// <summary>
        /// Case-insensitive və boşluqdan təmizlənmiş string bərabərliyi üçün (200 CHAR məhdudu ilə ORA-01450 qorumalı FBI uyğun).
        /// </summary>
        public FilterBuilder AddNormalizedString(string column, string paramName, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return this;
            _conditions.Add($"CAST(SUBSTR(UPPER(TRIM({column})), 1, 200) AS VARCHAR2(200 CHAR)) = UPPER(:{paramName})");
            _param.Add(paramName, value.Trim());
            return this;
        }

        /// <summary>
        /// Boolean sahələr üçün — null olduqda şərt əlavə edilmir.
        /// Oracle-da həm VARCHAR2 ('1'/'0'), həm də NUMBER(1) (1/0) sütunlarda indeksin işləməsi üçün string ötürülür.
        /// </summary>
        public FilterBuilder AddBool(string column, string paramName, bool? value)
        {
            if (value is null) return this;
            _conditions.Add($"{column} = :{paramName}");
            _param.Add(paramName, value.Value ? "1" : "0");
            return this;
        }

        public FilterBuilder AddList(string column, string paramName, List<string>? values)
        {
            if (values is null || values.Count == 0) return this;

            var cleaned = values
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (cleaned.Count == 0) return this;

            AddChunkedInClause(column, paramName, cleaned);
            return this;
        }

        /// <summary>
        /// Case-insensitive və TRIM olunmuş siyahı filtri (Oracle ORA-01795 üçün 999-luq chunk-larla).
        /// </summary>
        public FilterBuilder AddNormalizedList(string column, string paramName, List<string>? values)
        {
            if (values is null || values.Count == 0) return this;

            var cleaned = values
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (cleaned.Count == 0) return this;

            AddChunkedInClause($"CAST(SUBSTR(UPPER(TRIM({column})), 1, 200) AS VARCHAR2(200 CHAR))", paramName, cleaned);
            return this;
        }

        private void AddChunkedInClause(string columnExpr, string paramName, List<string> values)
        {
            const int maxChunk = 999;
            var chunks = new List<string>();
            int idx = 0;

            for (int start = 0; start < values.Count; start += maxChunk)
            {
                var count = Math.Min(maxChunk, values.Count - start);
                var bindNames = new List<string>(count);
                for (int i = 0; i < count; i++)
                {
                    var pName = $"{paramName}_{idx++}";
                    _param.Add(pName, values[start + i]);
                    bindNames.Add($":{pName}");
                }
                chunks.Add($"{columnExpr} IN ({string.Join(", ", bindNames)})");
            }

            _conditions.Add(chunks.Count == 1 ? chunks[0] : $"({string.Join(" OR ", chunks)})");
        }

        /// <summary>
        /// Oracle DATE sütununa yalnız tarix hissəsi (00:00:00) ilə DbType.Date parametri əlavə edir.
        /// </summary>
        public FilterBuilder AddDate(string condition, string paramName, DateTime? value)
        {
            if (value is null) return this;
            _conditions.Add(condition);
            _param.Add(paramName, value.Value.Date, DbType.Date);
            return this;
        }

        /// <summary>
        /// Oracle DATE ay sütunu üçün DbType.Date parametri əlavə edir (ayın 1-i 00:00:00).
        /// </summary>
        public FilterBuilder AddDateMonth(string column, string paramName, DateTime? value)
        {
            if (value is null) return this;
            var monthStart = new DateTime(value.Value.Year, value.Value.Month, 1);
            _conditions.Add($"{column} = :{paramName}");
            _param.Add(paramName, monthStart, DbType.Date);
            return this;
        }

        /// <summary>
        /// Ay əsaslı tarix filteri üçün — MV-lərdə ay sütunları artıq TRUNC(..., 'MM') olduğu üçün
        /// indeksin işləməsi məqsədilə sütuna TRUNC tətbiq edilmir.
        /// </summary>
        public FilterBuilder AddMonth(string column, string paramName, DateTime? value)
        {
            if (value is null) return this;
            var monthStart = new DateTime(value.Value.Year, value.Value.Month, 1);
            _conditions.Add($"{column} = :{paramName}");
            _param.Add(paramName, monthStart);
            return this;
        }

        /// <summary>
        /// Hazır SQL şərti birbaşa əlavə etmək üçün.
        /// </summary>
        public FilterBuilder AddRaw(string? rawSql)
        {
            if (!string.IsNullOrEmpty(rawSql))
                _conditions.Add(rawSql);
            return this;
        }

        /// <summary>
        /// Tarix aralığı filteri üçün — from və/və ya to null ola bilər.
        /// </summary>
        public FilterBuilder AddRange(string column,
            string fromParam, string toParam,
            DateTime? from, DateTime? to)
        {
            if (from is not null)
            {
                _conditions.Add($"{column} >= :{fromParam}");
                _param.Add(fromParam, from.Value.Date);
            }
            if (to is not null)
            {
                _conditions.Add($"{column} <= :{toParam}");
                _param.Add(toParam, to.Value.Date);
            }
            return this;
        }

        /// <summary>
        /// Saat komponenti ola bilən tarix sütunları üçün — son günün 23:59:59-a qədər tam daxil edilməsi.
        /// </summary>
        public FilterBuilder AddTimestampRange(string column,
            string fromParam, string toParam,
            DateTime? from, DateTime? to)
        {
            if (from is not null)
            {
                _conditions.Add($"{column} >= :{fromParam}");
                _param.Add(fromParam, from.Value.Date, DbType.Date);
            }
            if (to is not null)
            {
                _conditions.Add($"{column} < :{toParam}");
                _param.Add(toParam, to.Value.Date.AddDays(1), DbType.Date);
            }
            return this;
        }

        /// <summary>
        /// Ay/Rüb/İl kimi TRUNC olunmuş dövr sütunları üçün — tarixləri dövrün başlanğıcına normallaşdırır.
        /// </summary>
        public FilterBuilder AddPeriodRange(string column,
            string fromParam, string toParam,
            DateTime? from, DateTime? to,
            Func<DateTime, DateTime> normalizePeriodStart)
        {
            if (from is not null)
            {
                _conditions.Add($"{column} >= :{fromParam}");
                _param.Add(fromParam, normalizePeriodStart(from.Value.Date), DbType.Date);
            }
            if (to is not null)
            {
                _conditions.Add($"{column} <= :{toParam}");
                _param.Add(toParam, normalizePeriodStart(to.Value.Date), DbType.Date);
            }
            return this;
        }

        public string WhereClause => _conditions.Count > 0
            ? "WHERE " + string.Join(" AND ", _conditions)
            : "";

        public DynamicParameters Parameters => _param;
    }
}
