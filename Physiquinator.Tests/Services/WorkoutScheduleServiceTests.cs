using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Tests.TestDoubles;
using Xunit;

namespace Physiquinator.Tests.Services;

public class WorkoutScheduleServiceTests
{
    [Fact]
    public void Default_NoSchedule_DaysEmptyAndNextWorkoutDayNull()
    {
        WorkoutScheduleService schedule = CreateFixture();

        Assert.Empty(schedule.Days);
        Assert.False(schedule.IsSet);
        Assert.Null(schedule.NextWorkoutDay(new DateOnly(2026, 5, 18)));
        Assert.False(schedule.IsScheduled(new DateOnly(2026, 5, 18)));
    }

    [Fact]
    public async Task SetDays_StoresAndReadsBack_DayOfWeekSet()
    {
        WorkoutScheduleService schedule = CreateFixture();

        await schedule.SetDaysAsync([DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday]);

        Assert.True(schedule.IsSet);
        Assert.Equal(
            new HashSet<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday },
            schedule.Days);
    }

    [Fact]
    public async Task SetDays_EmptySet_ClearsSchedule()
    {
        WorkoutScheduleService schedule = CreateFixture();
        await schedule.SetDaysAsync([DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday]);

        await schedule.SetDaysAsync([]);

        Assert.False(schedule.IsSet);
        Assert.Empty(schedule.Days);
    }

    [Fact]
    public async Task SetDays_SecondChange_KeepsPastSchedule()
    {
        WorkoutScheduleService schedule = CreateFixture();
        await schedule.SetDaysAsync([DayOfWeek.Monday]);
        await schedule.SetDaysAsync([DayOfWeek.Tuesday]);

        DateOnly yesterday = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        IReadOnlySet<DayOfWeek> past = await schedule.GetScheduleForDateAsync(yesterday);
        Assert.Equal(DayOfWeek.Monday, Assert.Single(past));
        Assert.Equal(DayOfWeek.Tuesday, Assert.Single(schedule.Days));
    }

    [Fact]
    public async Task IsScheduled_MatchesConfiguredWeekdays()
    {
        WorkoutScheduleService schedule = CreateFixture();
        await schedule.SetDaysAsync([DayOfWeek.Tuesday, DayOfWeek.Saturday]);

        Assert.True(schedule.IsScheduled(new DateOnly(2026, 5, 19)));  // Tuesday
        Assert.True(schedule.IsScheduled(new DateOnly(2026, 5, 23)));  // Saturday
        Assert.False(schedule.IsScheduled(new DateOnly(2026, 5, 18))); // Monday
    }

    [Fact]
    public async Task NextWorkoutDay_ReturnsNextOccurrence_IncludingSameDay()
    {
        WorkoutScheduleService schedule = CreateFixture();
        await schedule.SetDaysAsync([DayOfWeek.Monday, DayOfWeek.Thursday]);

        Assert.Equal(new DateOnly(2026, 5, 18), schedule.NextWorkoutDay(new DateOnly(2026, 5, 18))); // Mon
        Assert.Equal(new DateOnly(2026, 5, 21), schedule.NextWorkoutDay(new DateOnly(2026, 5, 19))); // Tue -> Thu
        Assert.Equal(new DateOnly(2026, 5, 25), schedule.NextWorkoutDay(new DateOnly(2026, 5, 22))); // Fri -> next Mon
    }

    [Fact]
    public async Task ChangedEvent_FiresOnSetDays()
    {
        WorkoutScheduleService schedule = CreateFixture();
        var fired = 0;
        schedule.Changed += () => fired++;

        await schedule.SetDaysAsync([DayOfWeek.Monday]);
        await schedule.SetDaysAsync([]);

        Assert.Equal(2, fired);
    }

    [Fact]
    public async Task Schedule_IsIsolatedPerProfile()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiq-sched-test-{Guid.NewGuid():N}.db3");
        UserProfile? alice = null;
        try
        {
            var db = new AppDatabase(dbPath);
            var preferences = new InMemoryPreferences();
            var profiles = new UserProfileService(db, new WorkoutSessionService(TimeProvider.System), preferences, new TempDbPathProvider(dbPath), TimeProvider.System);

            // The default (demo) profile owns the base key.
            var schedule = new WorkoutScheduleService(preferences, profiles, db);
            await schedule.SetDaysAsync([DayOfWeek.Monday]);

            // A new profile reads and writes its own key.
            profiles.CreateProfile("Alice");
            alice = profiles.GetProfiles().First(p => p.Name == "Alice");
            await profiles.SwitchProfileAsync(alice.Id);
            await schedule.EnsureLoadedAsync();

            Assert.Empty(schedule.Days);
            await schedule.SetDaysAsync([DayOfWeek.Wednesday]);
            Assert.Equal(DayOfWeek.Wednesday, Assert.Single(schedule.Days));

            // Back on the demo profile, the Monday schedule is intact.
            await profiles.SwitchProfileAsync(UserProfileService.DemoProfileId);
            await schedule.EnsureLoadedAsync();
            Assert.Equal(DayOfWeek.Monday, Assert.Single(schedule.Days));

            await db.Database.CloseAsync();
        }
        finally
        {
            var aliceDbPath = alice != null ? Path.ChangeExtension(dbPath, $".{alice.Id:N}.db3") : null;
            await DeleteTempDatabasesAsync(dbPath, aliceDbPath);
        }
    }

    [Fact]
    public async Task GetScheduleForDate_ReturnsHistoricalSchedulesCorrectly()
    {
        WorkoutScheduleService schedule = CreateFixture();

        Assert.Empty(await schedule.GetScheduleForDateAsync(new DateOnly(2026, 5, 1)));

        await schedule.SetDaysAsync([DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday], new DateOnly(2026, 5, 1));

        await schedule.SetDaysAsync([DayOfWeek.Tuesday, DayOfWeek.Thursday], new DateOnly(2026, 5, 10));

        Assert.Empty(await schedule.GetScheduleForDateAsync(new DateOnly(2026, 4, 30)));

        var sched1 = await schedule.GetScheduleForDateAsync(new DateOnly(2026, 5, 5));
        Assert.Equal(3, sched1.Count);
        Assert.Contains(DayOfWeek.Monday, sched1);
        Assert.Contains(DayOfWeek.Wednesday, sched1);
        Assert.Contains(DayOfWeek.Friday, sched1);

        var sched2 = await schedule.GetScheduleForDateAsync(new DateOnly(2026, 5, 10));
        Assert.Equal(2, sched2.Count);
        Assert.Contains(DayOfWeek.Tuesday, sched2);
        Assert.Contains(DayOfWeek.Thursday, sched2);

        var sched3 = await schedule.GetScheduleForDateAsync(new DateOnly(2026, 5, 20));
        Assert.Equal(2, sched3.Count);
        Assert.Contains(DayOfWeek.Tuesday, sched3);
        Assert.Contains(DayOfWeek.Thursday, sched3);
    }

    [Fact]
    public async Task Initialize_MigratesExistingPreferences()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiq-sched-test-{Guid.NewGuid():N}.db3");
        try
        {
            var db = new AppDatabase(dbPath);
            var preferences = new InMemoryPreferences();
            var profiles = new UserProfileService(db, new WorkoutSessionService(TimeProvider.System), preferences, new TempDbPathProvider(dbPath), TimeProvider.System);

            var schedule = new WorkoutScheduleService(preferences, profiles, db);
            preferences.Set("physiquinator-workout-schedule-days", "42"); // 1<<Monday(1) | 1<<Wednesday(3) | 1<<Friday(5) = 2 | 8 | 32 = 42

            await schedule.EnsureLoadedAsync();

            var days = await schedule.GetScheduleForDateAsync(new DateOnly(2026, 1, 1));
            Assert.Contains(DayOfWeek.Monday, days);
            Assert.Contains(DayOfWeek.Wednesday, days);
            Assert.Contains(DayOfWeek.Friday, days);

            await db.Database.CloseAsync();
        }
        finally
        {
            await DeleteTempDatabasesAsync(dbPath);
        }
    }

    private static async Task DeleteTempDatabasesAsync(string dbPath, string? secondPath = null)
    {
        for (var i = 0; i < 10; i++)
        {
            try
            {
                if (File.Exists(dbPath))
                    File.Delete(dbPath);
                if (secondPath != null && File.Exists(secondPath))
                    File.Delete(secondPath);
                break;
            }
            catch (IOException)
            {
                await Task.Delay(50);
            }
        }
    }

    private static WorkoutScheduleService CreateFixture()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiq-sched-test-{Guid.NewGuid():N}.db3");
        var preferences = new InMemoryPreferences();
        var database = new AppDatabase(dbPath);
        var profiles = new UserProfileService(database, new WorkoutSessionService(TimeProvider.System), preferences, new TempDbPathProvider(dbPath), TimeProvider.System);
        return new WorkoutScheduleService(preferences, profiles, database);
    }
}
