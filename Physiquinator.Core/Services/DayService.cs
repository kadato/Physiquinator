namespace Physiquinator.Core.Services;

/// <summary>
/// Single source of truth for local day boundaries across MAUI, Blazor Server,
/// WASM, AI tools, and MCP. Wraps <see cref="TimeProvider"/> so every caller
/// agrees on "today" instead of calling <c>DateTime.Today</c> directly.
/// </summary>
public sealed class DayService(TimeProvider timeProvider)
{
    private readonly TimeProvider _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    /// <summary>Current UTC instant.</summary>
    public DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>Current local date and time with offset.</summary>
    public DateTimeOffset LocalNow => _time.GetLocalNow();

    /// <summary>Current local calendar date.</summary>
    public DateOnly TodayLocal => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    /// <summary>Current local UTC offset.</summary>
    public TimeSpan LocalOffset => _time.GetLocalNow().Offset;

    /// <summary>Active time zone identifier (IANA on Unix/mobile, Windows ID on Windows).</summary>
    public string TimeZoneId => _time.LocalTimeZone.Id;

    /// <summary>Converts a UTC instant to a local calendar date using the configured time zone.</summary>
    public DateOnly ToLocalDate(DateTime utc)
    {
        var utcOffset = utc.Kind == DateTimeKind.Utc
            ? new DateTimeOffset(utc, TimeSpan.Zero)
            : new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcOffset, _time.LocalTimeZone).DateTime);
    }

    /// <summary>Formats a local date in ISO <c>yyyy-MM-dd</c> form for storage and indexing.</summary>
    public static string ToIsoDate(DateOnly date) =>
        date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
