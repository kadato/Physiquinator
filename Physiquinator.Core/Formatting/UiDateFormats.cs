using System.Globalization;

namespace Physiquinator.Core.Formatting;

/// <summary>
/// Short date strings for dense mobile layouts. Month and day as M/d,
/// with a two-digit year joining in (M/d/yy) when the date is not in the
/// current year, and clock time alone for today.
/// </summary>
public static class UiDateFormats
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string LocalDateTimeCompact(DateTime utc) =>
        LocalDateTimeCompact(utc, DateOnly.FromDateTime(TimeProvider.System.GetLocalNow().DateTime));

    public static string LocalDateTimeCompact(DateTime utc, DateOnly todayLocal)
    {
        DateTime l = utc.ToLocalTime();
        var time = l.ToString("HH:mm", Invariant);
        if (DateOnly.FromDateTime(l) == todayLocal)
            return time;
        return $"{FormatDay(DateOnly.FromDateTime(l), todayLocal.Year)} {time}";
    }

    /// <summary>Clock time only (local), for tables where session date is shown elsewhere.</summary>
    public static string LocalTimeOnly(DateTime utc) =>
        utc.ToLocalTime().ToString("HH:mm", Invariant);

    public static string LocalDateCompact(DateTime utc) =>
        FormatDay(DateOnly.FromDateTime(utc.ToLocalTime()), TimeProvider.System.GetLocalNow().Year);

    /// <summary>Month and day as M/d, a two-digit year joins in for other years.</summary>
    public static string DateOnlyCompact(DateOnly date) => FormatDay(date, TimeProvider.System.GetLocalNow().Year);

    /// <summary>Minimal date for chart X-axis (month and day as M/d).</summary>
    public static string LocalDateChartAxis(DateTime utc) =>
        utc.ToLocalTime().ToString("M/d", Invariant);

    private static string FormatDay(DateOnly value, int currentYear) =>
        value.ToString(ValueFormat(value.Year, currentYear), Invariant);

    private static string ValueFormat(int year, int currentYear) =>
        year == currentYear ? "M/d" : "M/d/yy";
}
