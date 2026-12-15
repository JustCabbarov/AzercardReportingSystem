namespace RMS.Application.Forecasting;

/// <summary>
/// Əvvəlki ilin ardıcıl ayları arası artım faizinə əsaslanan,
/// outlier/sıçrayış qorumalı və güvən aralığı hesablayan proqnoz mühərriki.
/// </summary>
public static class GrowthRateForecastEngine
{
    private const decimal MinMonthlyRatio = 0.78m;
    private const decimal MaxMonthlyRatio = 1.22m;

    /// <summary>
    /// <paramref name="endDate"/>-dən sonrakı <paramref name="horizonMonths"/> ay üçün proqnoz hesablayır.
    /// </summary>
    public static List<GrowthForecastPoint> Compute(
        IList<(DateTime Month, decimal Value)> actuals,
        DateTime endDate,
        int horizonMonths = 12)
    {
        var result = new List<GrowthForecastPoint>(horizonMonths);

        if (actuals == null || actuals.Count < 2 || horizonMonths <= 0)
            return result;

        var ordered = actuals
            .GroupBy(a => new DateTime(a.Month.Year, a.Month.Month, 1))
            .Select(g => (Month: g.Key, Value: Math.Max(0m, g.Last().Value)))
            .OrderBy(x => x.Month)
            .ToList();

        if (ordered.Count < 2)
            return result;

        var lookup = ordered.ToDictionary(x => x.Month, x => x.Value);
        var requestedEndMonth = new DateTime(endDate.Year, endDate.Month, 1);

        // Proqnoz son real məlumat ayından davam edir (boşluq və ya gələcək sıçrayış yaranmasın).
        var basePoint = ordered.LastOrDefault(x => x.Month <= requestedEndMonth);
        var baseMonth = basePoint.Month != default ? basePoint.Month : ordered[0].Month;

        var window = ordered
            .Where(x => x.Month <= baseMonth)
            .TakeLast(24)
            .ToList();

        if (window.Count < 2)
            window = ordered.Take(2).ToList();

        var positiveValues = window.Select(x => x.Value).Where(v => v > 0m).ToList();
        if (positiveValues.Count == 0)
        {
            for (int i = 1; i <= horizonMonths; i++)
            {
                result.Add(new GrowthForecastPoint
                {
                    Month = baseMonth.AddMonths(i),
                    Forecast = 0m,
                    Lower = 0m,
                    Upper = 0m,
                    GrowthRate = 1m,
                    IsForecast = true
                });
            }
            return result;
        }

        decimal histMax = positiveValues.Max();
        decimal histMin = positiveValues.Min();
        decimal histMedian = Median(positiveValues);
        decimal minReliablePrev = Math.Max(1m, histMedian * 0.15m);

        var recentRatios = new List<decimal>();
        for (int k = 1; k < window.Count; k++)
        {
            var prevVal = window[k - 1].Value;
            var curVal = window[k].Value;
            if (prevVal >= minReliablePrev && curVal > 0m)
            {
                recentRatios.Add(Math.Clamp(curVal / prevVal, 0.75m, 1.25m));
            }
        }

        decimal medianRecentRate = recentRatios.Count > 0 ? Median(recentRatios) : 1m;
        decimal sigma = ComputeVolatility(recentRatios);

        decimal lastRawValue = lookup.TryGetValue(baseMonth, out var bv) ? bv : window[^1].Value;
        decimal anchorValue = lastRawValue;

        // Son ay yarımçıq aydırsa (əvvəlki 3 ayın medianından kəskin aşağıdırsa), bazanı stabil səviyyəyə bağla.
        if (window.Count >= 4)
        {
            var trailing3 = window.Skip(window.Count - 4).Take(3).Select(x => x.Value).Where(v => v > 0m).ToList();
            if (trailing3.Count > 0)
            {
                decimal trailing3Median = Median(trailing3);
                if (lastRawValue < trailing3Median * 0.45m)
                {
                    anchorValue = trailing3Median;
                }
            }
        }

        if (anchorValue <= 0m)
            anchorValue = histMedian;

        decimal lastKnownValue = anchorValue;

        for (int i = 1; i <= horizonMonths; i++)
        {
            var forecastMonth = baseMonth.AddMonths(i);
            var prevYearThisMonth = forecastMonth.AddYears(-1);
            var prevYearPrevMonth = prevYearThisMonth.AddMonths(-1);

            decimal rawRatio = medianRecentRate;
            if (lookup.TryGetValue(prevYearThisMonth, out decimal vThis) &&
                lookup.TryGetValue(prevYearPrevMonth, out decimal vPrev) &&
                vPrev >= minReliablePrev &&
                vThis > 0m)
            {
                rawRatio = vThis / vPrev;
            }

            decimal clampedRatio = Math.Clamp(rawRatio, MinMonthlyRatio, MaxMonthlyRatio);
            decimal damping = Math.Max(0.35m, 0.85m - 0.04m * (i - 1));
            decimal growthRate = 1m + (clampedRatio - 1m) * damping;

            decimal rawForecast = lastKnownValue * growthRate;
            decimal upperCap = Math.Max(histMax * 1.45m, anchorValue * (1m + 0.045m * i));
            decimal lowerFloor = Math.Max(0m, Math.Min(histMin * 0.55m, anchorValue * Math.Max(0.40m, 1m - 0.05m * i)));
            decimal forecastValue = Math.Clamp(rawForecast, lowerFloor, upperCap);

            decimal halfBandPct = Math.Min(0.35m, sigma * (decimal)Math.Sqrt(i) * 1.28m);
            decimal halfBand = forecastValue * halfBandPct;
            decimal lower = Math.Round(Math.Max(0m, forecastValue - halfBand), 2);
            decimal upper = Math.Round(forecastValue + halfBand, 2);

            result.Add(new GrowthForecastPoint
            {
                Month = forecastMonth,
                Forecast = Math.Round(forecastValue, 2),
                Lower = lower,
                Upper = upper,
                GrowthRate = Math.Round(growthRate, 6),
                IsForecast = true
            });

            lastKnownValue = forecastValue;
        }

        return result;
    }

    private static decimal Median(IReadOnlyList<decimal> values)
    {
        if (values.Count == 0) return 0m;
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1
            ? sorted[mid]
            : (sorted[mid - 1] + sorted[mid]) / 2m;
    }

    private static decimal ComputeVolatility(IReadOnlyList<decimal> ratios)
    {
        if (ratios.Count < 2) return 0.08m;
        var changes = ratios.Select(r => (double)(r - 1m)).ToList();
        double mean = changes.Average();
        double variance = changes.Sum(c => (c - mean) * (c - mean)) / (changes.Count - 1);
        decimal std = (decimal)Math.Sqrt(variance);
        return Math.Clamp(std, 0.04m, 0.22m);
    }
}

/// <summary>Growth-Rate mühərriki tərəfindən qaytarılan proqnoz nöqtəsi.</summary>
public sealed class GrowthForecastPoint
{
    /// <summary>Proqnoz ayı (ayın 1-i).</summary>
    public DateTime Month { get; init; }

    /// <summary>Hesablanmış proqnoz dəyəri.</summary>
    public decimal Forecast { get; init; }

    /// <summary>Güvən aralığının aşağı həddi.</summary>
    public decimal Lower { get; init; }

    /// <summary>Güvən aralığının yuxarı həddi.</summary>
    public decimal Upper { get; init; }

    /// <summary>Tətbiq edilən artım faizi (1.05 = 5% artım).</summary>
    public decimal GrowthRate { get; init; }

    /// <summary>Həmişə true — proqnoz nöqtəsini real datadan ayırd etmək üçün.</summary>
    public bool IsForecast { get; init; } = true;
}
