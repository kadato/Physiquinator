using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using SQLite;
using System.Collections.Concurrent;
using System.Globalization;

namespace Physiquinator.Core.Services;

/// <summary>
/// Weekly training schedule used to keep streaks alive on rest days.
/// An empty schedule keeps the legacy calendar-day streak behavior.
/// Persisted in the SQLite database and cached in memory.
/// Fallback migration from IAppPreferences is performed on startup.
/// </summary>
public sealed class WorkoutScheduleService(
    IAppPreferences preferences,
    UserProfileService userProfileService,
    AppDatabase database,
    TimeProvider? timeProvider = null,
    SyncChangeNotifier? changeNotifier = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SyncChangeNotifier? _changeNotifier = changeNotifier;
    private const string DateFormat = "yyyy-MM-dd";

    private static readonly IReadOnlySet<DayOfWeek> EmptySchedule = new HashSet<DayOfWeek>();
    private static readonly ConcurrentDictionary<int, IReadOnlySet<DayOfWeek>> s_unmaskCache = new();

    private sealed record ScheduleEntry(DateOnly EffectiveFrom, int DaysBitmask);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private SQLiteAsyncConnection? _lastConnection;
    private List<WorkoutScheduleHistoryEntity> _cache = [];
    private List<ScheduleEntry> _entries = [];

    private string PreferenceKey
    {
        get
        {
            UserProfile activeProfile = userProfileService.GetActiveProfile();
            return ProfilePreferenceKeys.For(PreferenceKeys.WorkoutScheduleDays, activeProfile);
        }
    }

    public event Action? Changed;

    /// <summary>
    /// Synchronously warm up cache. In unit tests, this is run synchronously.
    /// In the app, it is called on startup.
    /// </summary>
    public async Task EnsureLoadedAsync()
    {
        var currentConn = database.Database;
        if (_lastConnection == currentConn)
            return;

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_lastConnection == currentConn)
                return;

            await database.EnsureInitializedAsync().ConfigureAwait(false);
            var list = await database.Database.Table<WorkoutScheduleHistoryEntity>()
                .OrderBy(x => x.EffectiveFrom)
                .ToListAsync()
                .ConfigureAwait(false);

            if (list.Count == 0)
            {
                // Fallback migration from preference
                var mask = GetPreferenceMask();
                if (mask > 0)
                {
                    var entity = new WorkoutScheduleHistoryEntity
                    {
                        DaysBitmask = mask,
                        EffectiveFrom = "0001-01-01"
                    };
                    await database.Database.InsertAsync(entity).ConfigureAwait(false);
                    list.Add(entity);
                }
            }

            _cache = list;
            RebuildEntries();
            _lastConnection = currentConn;
        }
        finally
        {
            _lock.Release();
        }
    }

    private int GetPreferenceMask()
    {
        var raw = preferences.Get(PreferenceKey, string.Empty);
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mask))
            return mask;
        return 0;
    }

    public async Task ResetCacheAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            _cache = [];
            _entries = [];
            _lastConnection = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Scheduled training days for Today. Empty when no schedule is configured.</summary>
    public IReadOnlySet<DayOfWeek> Days => GetScheduleForDate(DateOnly.FromDateTime(DateTime.Today));

    public bool IsSet => Days.Count > 0;

    public async Task SetDaysAsync(IEnumerable<DayOfWeek> days)
    {
        await EnsureLoadedAsync().ConfigureAwait(false);

        var mask = 0;
        foreach (DayOfWeek day in days)
            mask |= 1 << (int)day;

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cache.Count == 0)
            {
                var entity = new WorkoutScheduleHistoryEntity
                {
                    DaysBitmask = mask,
                    EffectiveFrom = "0001-01-01"
                };
                await database.Database.InsertAsync(entity).ConfigureAwait(false);
                _cache = [.. _cache, entity];
                RebuildEntries();

                // Sync with preferences for legacy fallback compatibility
                preferences.Set(PreferenceKey, mask.ToString(CultureInfo.InvariantCulture));
                Changed?.Invoke();
                return;
            }
        }
        finally
        {
            _lock.Release();
        }

        // A schedule already exists, so record the change from today and leave
        // earlier dates on the old schedule.
        await SetDaysAsync(days, DateOnly.FromDateTime(DateTime.Today)).ConfigureAwait(false);
    }

    public async Task SetDaysAsync(IEnumerable<DayOfWeek> days, DateOnly effectiveFrom)
    {
        var mask = 0;
        foreach (DayOfWeek day in days)
            mask |= 1 << (int)day;

        await EnsureLoadedAsync().ConfigureAwait(false);

        var dateStr = effectiveFrom.ToString(DateFormat);

        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var existing = _cache.FirstOrDefault(x => x.EffectiveFrom == dateStr);
            if (existing != null)
            {
                existing.DaysBitmask = mask;
                existing.UpdatedAtUtc = nowUtc;
                await database.Database.UpdateAsync(existing).ConfigureAwait(false);
                RebuildEntries();
            }
            else
            {
                var entity = new WorkoutScheduleHistoryEntity
                {
                    DaysBitmask = mask,
                    EffectiveFrom = dateStr,
                    UpdatedAtUtc = nowUtc
                };
                await database.Database.InsertAsync(entity).ConfigureAwait(false);
                _cache = [.. _cache, entity];
                _cache = [.. _cache.OrderBy(x => x.EffectiveFrom)];
                RebuildEntries();
            }

            // Sync with preferences for legacy fallback compatibility
            preferences.Set(PreferenceKey, mask.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            _lock.Release();
        }

        Changed?.Invoke();
        _changeNotifier?.NotifyDataChanged();
    }

    public bool IsScheduled(DateOnly date) => GetScheduleForDate(date).Contains(date.DayOfWeek);

    /// <summary>
    /// Retrieves the schedule that was active on the specified date.
    /// Sync fast path returns the cached value and never blocks. Call
    /// <see cref="EnsureLoadedAsync"/> first on startup, or use
    /// <see cref="GetScheduleForDateAsync"/> when the fresh value is needed.
    /// </summary>
    public IReadOnlySet<DayOfWeek> GetScheduleForDate(DateOnly date)
    {
        if (!ReferenceEquals(_lastConnection, database.Database))
        {
            // Never block the Blazor sync context here. Kick off a background
            // load and return empty rather than stale data from another database.
            // Callers that need the fresh value await EnsureLoadedAsync first
            // or use GetScheduleForDateAsync.
            _ = EnsureLoadedAsync();
            return EmptySchedule;
        }

        return GetCachedScheduleForDate(date);
    }

    public async Task<IReadOnlySet<DayOfWeek>> GetScheduleForDateAsync(DateOnly date)
    {
        await EnsureLoadedAsync().ConfigureAwait(false);
        return GetCachedScheduleForDate(date);
    }

    private void RebuildEntries()
    {
        var entries = new List<ScheduleEntry>(_cache.Count);
        foreach (WorkoutScheduleHistoryEntity item in _cache)
        {
            var effectiveDate = DateOnly.TryParseExact(item.EffectiveFrom, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed)
                ? parsed
                : DateOnly.MinValue;
            entries.Add(new ScheduleEntry(effectiveDate, item.DaysBitmask));
        }
        _entries = entries;
    }

    private IReadOnlySet<DayOfWeek> GetCachedScheduleForDate(DateOnly date)
    {
        List<ScheduleEntry> entries = _entries;
        if (entries.Count == 0)
            return EmptySchedule;

        ScheduleEntry? activeEntry = null;
        for (var i = 0; i < entries.Count; i++)
        {
            ScheduleEntry item = entries[i];
            if (item.EffectiveFrom <= date)
            {
                activeEntry = item;
            }
            else
            {
                break;
            }
        }

        return activeEntry == null ? EmptySchedule : Unmask(activeEntry.DaysBitmask);
    }

    private static IReadOnlySet<DayOfWeek> Unmask(int mask)
    {
        return s_unmaskCache.GetOrAdd(mask, static m =>
        {
            var days = new HashSet<DayOfWeek>();
            for (DayOfWeek day = DayOfWeek.Sunday; day <= DayOfWeek.Saturday; day++)
            {
                if ((m & (1 << (int)day)) != 0)
                    days.Add(day);
            }
            return (IReadOnlySet<DayOfWeek>)days;
        });
    }

    /// <summary>Next scheduled day on or after <paramref name="from"/>. Null when no schedule is configured.</summary>
    public DateOnly? NextWorkoutDay(DateOnly from)
    {
        for (var i = 0; i < 7; i++)
        {
            DateOnly candidate = from.AddDays(i);
            IReadOnlySet<DayOfWeek> days = GetScheduleForDate(candidate);
            if (days.Count == 0)
                continue;

            if (days.Contains(candidate.DayOfWeek))
                return candidate;
        }

        return null;
    }
}
