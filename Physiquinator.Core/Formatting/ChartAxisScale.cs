namespace Physiquinator.Core.Formatting;

/// <summary>Suggested Y-axis bounds for progression charts.</summary>
/// <remarks>
/// Maxima are rounded up to a multiple of a 1/2/2.5/3/4/5-decade step so the
/// chart's four interpolated divisions land on round numbers (0 / 2.5k / 5k /
/// 7.5k / 10k, never 3024). Minima round down symmetrically for best-weight
/// charts whose floor sits above zero.
/// </remarks>
public static class ChartAxisScale
{
    private static readonly double[] Steps = [1, 2, 2.5, 3, 4, 5];

    /// <summary>Tick step plus an axis max that is an exact multiple of four steps,
    /// so charts render labels like 0 / 2.5k / 5k instead of 960 / 1280.</summary>
    public readonly record struct Scale(double TickStep, double Max);

    /// <summary>Tighter [Min, Max] window split into <c>divisions</c> equal round steps
    /// for series whose baseline sits well above zero, such as bodyweight and best weight.</summary>
    public readonly record struct RangeScale(double Min, double Max, double TickStep);

    public static RangeScale SuggestYAxisRange(double minValue, double maxValue, int divisions = 4)
    {
        divisions = Math.Clamp(divisions, 2, 8);
        if (maxValue <= 0)
            return new RangeScale(0, 10, 2.5);

        var span = maxValue - minValue;
        double padLow;
        double padHigh;
        if (span <= 0)
        {
            var pad = Math.Max(1, Math.Round(maxValue * 0.04, 1, MidpointRounding.AwayFromZero));
            padLow = pad;
            padHigh = pad;
        }
        else
        {
            padLow = Math.Max(0.5, span * 0.15);
            padHigh = Math.Max(0.5, span * 0.15);
        }

        var targetLow = Math.Max(0, minValue - padLow);
        var targetHigh = maxValue + padHigh;
        var roughStep = (targetHigh - targetLow) / divisions;
        var step = NiceStepCeiling(roughStep);

        var snappedMin = Math.Max(0, Math.Floor(targetLow / step) * step);
        var snappedMax = snappedMin + step * divisions;
        while (snappedMax < maxValue)
        {
            step = NiceStepCeiling(step * 1.01);
            snappedMin = Math.Max(0, Math.Floor(targetLow / step) * step);
            snappedMax = snappedMin + step * divisions;
        }

        return new RangeScale(
            Math.Round(snappedMin, 4, MidpointRounding.AwayFromZero),
            Math.Round(snappedMax, 4, MidpointRounding.AwayFromZero),
            Math.Round(step, 4, MidpointRounding.AwayFromZero));
    }

    public static Scale SuggestYAxis(double maxValue)
    {
        var target = maxValue <= 0 ? 10 : maxValue * 1.05;
        // Integer steps keep MudBlazor's int-typed YAxisTicks exact.
        var step = Math.Max(1, Math.Ceiling(NiceStepCeiling(target / 4)));
        var max = Math.Ceiling(target / (4 * step)) * 4 * step;
        return new Scale(step, max);
    }

    public static double SuggestYAxisMax(double maxValue)
    {
        if (maxValue <= 0)
            return 10;

        var target = maxValue * 1.05;
        var step = NiceStepCeiling(target / 4);
        return Math.Ceiling(target / (4 * step)) * 4 * step;
    }

    public static double SuggestYAxisMin(double minValue)
    {
        if (minValue <= 0)
            return 0;

        var padded = minValue * 0.92;
        return Math.Floor(padded / 10) * 10;
    }

    private static double NiceStepCeiling(double roughStep)
    {
        if (roughStep <= 0)
            return 1;

        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
        foreach (var multiplier in Steps)
        {
            var candidate = multiplier * magnitude;
            if (candidate >= roughStep)
                return candidate;
        }

        return 10 * magnitude;
    }

    /// <summary>Formats axis tick values compactly. A value of 2500 becomes 2.5k
    /// and 4000 becomes 4k. Y-axis labels stay short and readable on narrow
    /// mobile screens.</summary>
    public static string FormatCompactTick(double value)
    {
        if (Math.Abs(value) >= 1000)
        {
            var k = value / 1000.0;
            return k.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "k";
        }
        return value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
    }
}

