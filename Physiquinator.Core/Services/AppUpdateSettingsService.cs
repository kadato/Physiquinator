using System.Globalization;

namespace Physiquinator.Core.Services;

/// <summary>Persisted preference for the automatic startup update check.</summary>
public sealed class AppUpdateSettingsService(IAppPreferences preferences, TimeProvider? time = null)
{
    /// <summary>Minimum gap between automatic update checks.</summary>
    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);

    private TimeProvider Clock => time ?? TimeProvider.System;

    /// <summary>True when the app should check for a newer release on startup.</summary>
    public bool AutoCheckEnabled => preferences.Get(PreferenceKeys.AutoUpdateCheckEnabled, true);

    /// <summary>When the last check started, from any source, or null if none has run.</summary>
    public DateTimeOffset? LastCheckUtc
    {
        get
        {
            var stored = preferences.Get(PreferenceKeys.AutoUpdateCheckUtc, string.Empty);
            return DateTimeOffset.TryParse(
                stored,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var value)
                ? value
                : null;
        }
    }

    /// <summary>
    /// True when no check has started inside <see cref="AutoCheckInterval"/>.
    /// A failed or offline check still counts, so a cold start without a network
    /// does not retry on every launch.
    /// </summary>
    public bool IsAutoCheckDue
    {
        get
        {
            var last = LastCheckUtc;
            return last is null || Clock.GetUtcNow() - last.Value >= AutoCheckInterval;
        }
    }

    public void SetAutoCheckEnabled(bool enabled) => preferences.Set(PreferenceKeys.AutoUpdateCheckEnabled, enabled);

    /// <summary>Records the start of a check so the automatic check backs off.</summary>
    public void RecordCheck() =>
        preferences.Set(PreferenceKeys.AutoUpdateCheckUtc, Clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
}
