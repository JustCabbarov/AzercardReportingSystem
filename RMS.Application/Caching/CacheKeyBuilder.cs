using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace RMS.Application.Caching;

/// <summary>
/// Builds deterministic, collision-resistant cache keys from endpoint prefixes and filter objects.
/// </summary>
public static class CacheKeyBuilder
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> _propsCache = new();

    public static string Build(string prefix, object? filter = null, params (string Key, object? Value)[] extras)
    {
        var sb = new StringBuilder(128);
        sb.Append(prefix);

        if (filter is not null)
        {
            var props = _propsCache.GetOrAdd(filter.GetType(), t =>
                t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                 .Where(p => p.CanRead)
                 .OrderBy(p => p.Name, StringComparer.Ordinal)
                 .ToArray());

            foreach (var prop in props)
            {
                var val = prop.GetValue(filter);
                AppendPart(sb, prop.Name, val);
            }
        }

        if (extras is { Length: > 0 })
        {
            foreach (var (key, value) in extras.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                AppendPart(sb, key, value);
            }
        }

        var raw = sb.ToString();
        if (raw.Length <= 220)
            return raw;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return $"{prefix}:sha256:{hash}";
    }

    private static void AppendPart(StringBuilder sb, string key, object? val)
    {
        if (val is null) return;

        switch (val)
        {
            case string s:
                if (string.IsNullOrWhiteSpace(s)) return;
                sb.Append('|').Append(key).Append('=').Append(s.Trim());
                break;

            case DateTime dt:
                if (dt == default) return;
                sb.Append('|').Append(key).Append('=').Append(dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
                break;

            case DateTimeOffset dto:
                sb.Append('|').Append(key).Append('=').Append(dto.ToString("O", CultureInfo.InvariantCulture));
                break;

            case bool b:
                sb.Append('|').Append(key).Append('=').Append(b ? '1' : '0');
                break;

            case Enum e:
                sb.Append('|').Append(key).Append('=').Append(Convert.ToInt64(e, CultureInfo.InvariantCulture));
                break;

            case IEnumerable enumerable:
                var items = new List<string>();
                foreach (var item in enumerable)
                {
                    if (item is null) continue;
                    var str = Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim();
                    if (!string.IsNullOrEmpty(str))
                        items.Add(str);
                }
                if (items.Count == 0) return;
                items.Sort(StringComparer.Ordinal);
                sb.Append('|').Append(key).Append('=').Append(string.Join(",", items));
                break;

            default:
                var formatted = Convert.ToString(val, CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(formatted))
                    sb.Append('|').Append(key).Append('=').Append(formatted);
                break;
        }
    }
}
