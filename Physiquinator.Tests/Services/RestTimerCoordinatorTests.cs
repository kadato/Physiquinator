using Microsoft.Extensions.DependencyInjection;
using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Tests.TestDoubles;
using Xunit;

namespace Physiquinator.Tests.Services;

/// <summary>
/// Guards the rest-timer coordinator: persisted snapshot round-trip, restore
/// after process death, expired-snapshot cleanup and alarm handling.
/// </summary>
public class RestTimerCoordinatorTests
{
    private sealed class FakeNotificationService : INotificationService
    {
        public List<WorkoutTimerState> ShownStates { get; } = [];

        public List<DateTime> ScheduledAlarms { get; } = [];

        public List<string> ScheduledAlarmDescriptions { get; } = [];

        public List<string> CompleteDescriptions { get; } = [];

        public int HideUiCalls { get; private set; }

        public int CancelAlarmCalls { get; private set; }

        public int ShowCompleteCalls { get; private set; }

        public Task EnsurePermissionAsync() => Task.CompletedTask;

        public bool SupportsNotifications => false;

        public bool SupportsOverlay => false;

        public bool HasOverlayPermission() => true;

        public Task RequestOverlayPermissionAsync() => Task.CompletedTask;

        public void CancelAllRestNotifications()
        {
        }

        public Task ShowRestCompleteNowAsync(string description)
        {
            ShowCompleteCalls++;
            CompleteDescriptions.Add(description);
            return Task.CompletedTask;
        }

        public Task ShowWorkoutTimerUiAsync(WorkoutTimerState state)
        {
            ShownStates.Add(state);
            return Task.CompletedTask;
        }

        public Task HideWorkoutTimerUiAsync()
        {
            HideUiCalls++;
            return Task.CompletedTask;
        }

        public Task ScheduleRestEndAlarmAsync(DateTime restEndsAtUtc, string title, string description)
        {
            ScheduledAlarms.Add(restEndsAtUtc);
            ScheduledAlarmDescriptions.Add(description);
            return Task.CompletedTask;
        }

        public Task CancelRestEndAlarmAsync()
        {
            CancelAlarmCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed record Fixture(
        ManualTimeProvider Clock,
        WorkoutSessionService Session,
        FakeNotificationService Notifications,
        RestTimerCoordinator Coordinator,
        InMemoryPreferences Preferences);

    private static Fixture Build(DateTime startUtc, bool alertsEnabled = true)
    {
        var clock = new ManualTimeProvider();
        clock.SetUtcNow(new DateTimeOffset(startUtc, TimeSpan.Zero));

        var preferences = new InMemoryPreferences();
        if (!alertsEnabled)
            preferences.Set("rest_alerts_enabled", false);

        var session = new WorkoutSessionService(clock);
        var notifications = new FakeNotificationService();

        var coordinator = new RestTimerCoordinator(session, notifications, CreateSettings(preferences), preferences, clock);
        session.StartWorkout(SamplePlan());

        return new Fixture(clock, session, notifications, coordinator, preferences);
    }

    private static RestAlertSettingsService CreateSettings(InMemoryPreferences preferences)
    {
        var services = new ServiceCollection();
        ServiceProvider provider = services.BuildServiceProvider();
        return new RestAlertSettingsService(preferences, CreateUserProfileService(preferences), provider);
    }

    private static UserProfileService CreateUserProfileService(InMemoryPreferences preferences)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiq-coord-test-{Guid.NewGuid():N}.db3");
        return new UserProfileService(
            new AppDatabase(dbPath),
            new WorkoutSessionService(TimeProvider.System),
            preferences,
            new TempDbPathProvider(dbPath),
            TimeProvider.System);
    }

    private static WorkoutPlan SamplePlan() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Test",
        Exercises =
        [
            new ExercisePlan { Name = "Squat", SetCount = 2, Order = 0, RestIntervalSeconds = 60 }
        ]
    };

    /// <summary>Simulates a process restart with only the persisted snapshot carried over.</summary>
    private static Fixture Restart(Fixture original, DateTime newNowUtc)
    {
        var clock = new ManualTimeProvider();
        clock.SetUtcNow(new DateTimeOffset(newNowUtc, TimeSpan.Zero));

        var preferences = new InMemoryPreferences();
        preferences.Set(PreferenceKeys.RestTimerSnapshot, original.Preferences.Get(PreferenceKeys.RestTimerSnapshot, string.Empty));

        var session = new WorkoutSessionService(clock);
        var notifications = new FakeNotificationService();
        var coordinator = new RestTimerCoordinator(session, notifications, CreateSettings(preferences), preferences, clock);

        return new Fixture(clock, session, notifications, coordinator, preferences);
    }

    [Fact]
    public void StartWorkout_shows_ready_state_without_alarm()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));

        WorkoutTimerState state = Assert.Single(fix.Notifications.ShownStates);
        Assert.Equal("Test", state.PlanName);
        Assert.Equal("Squat", state.NextExerciseName);
        Assert.Equal(1, state.NextSetNumber);
        Assert.Equal(2, state.NextSetKindTotal);
        Assert.Null(state.RestEndsAtUtc);
        Assert.Empty(fix.Notifications.ScheduledAlarms);
    }

    [Fact]
    public void StartRest_shows_timer_ui_and_schedules_alarm()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartRest(90);

        WorkoutTimerState state = fix.Notifications.ShownStates[^1];
        Assert.Equal(90, state.RestRemainingSeconds);
        Assert.NotNull(state.RestEndsAtUtc);
        Assert.Equal("Test", state.PlanName);

        DateTime alarm = Assert.Single(fix.Notifications.ScheduledAlarms);
        Assert.Equal(fix.Clock.GetUtcNow().UtcDateTime.AddSeconds(90), alarm);
    }

    [Fact]
    public void SkipRest_shows_ready_state_and_cancels_alarm()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartRest(90);

        fix.Session.SkipRest();

        // Workout is still active, so the ready state is re-shown instead of hidden.
        Assert.Equal(0, fix.Notifications.HideUiCalls);
        Assert.True(fix.Notifications.CancelAlarmCalls > 0);

        WorkoutTimerState state = fix.Notifications.ShownStates[^1];
        Assert.Null(state.RestEndsAtUtc);
        Assert.Equal("Squat", state.NextExerciseName);
        Assert.Equal(1, state.NextSetNumber);
    }

    [Fact]
    public void EndWorkout_hides_ui_cancels_alarm_and_clears_snapshot()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartRest(90);
        var hidesBefore = fix.Notifications.HideUiCalls;

        fix.Session.EndWorkout();

        Assert.True(fix.Notifications.HideUiCalls > hidesBefore);
        Assert.True(fix.Notifications.CancelAlarmCalls > 0);

        // No snapshot left to restore.
        Assert.False(fix.Coordinator.RestoreRestIfPending());
    }

    [Fact]
    public void RestoreRestIfPending_restores_running_rest_from_snapshot()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartRest(90);

        // 40 seconds later the process restarts. Only the snapshot survives.
        // The page flow: capture, load the workout, restore.
        Fixture restarted = Restart(fix, new DateTime(2026, 1, 1, 12, 0, 40, DateTimeKind.Utc));
        var captured = restarted.Coordinator.CapturePendingSnapshot();
        restarted.Session.StartWorkout(SamplePlan());

        Assert.True(restarted.Coordinator.RestoreRestIfPending(captured));
        Assert.True(restarted.Session.IsResting);
        Assert.Equal(50, restarted.Session.RestSecondsRemaining);

        // Ready state was shown on load, rest state after the restore.
        Assert.Equal(2, restarted.Notifications.ShownStates.Count);
        Assert.Equal("Test", restarted.Notifications.ShownStates[^1].PlanName);
        Assert.Equal(50, restarted.Notifications.ShownStates[^1].RestRemainingSeconds);
        Assert.Single(restarted.Notifications.ScheduledAlarms);
    }

    [Fact]
    public void RestoreRestIfPending_returns_false_and_clears_expired_snapshot()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartRest(10);

        // Rest expired while the process was dead.
        Fixture restarted = Restart(fix, new DateTime(2026, 1, 1, 12, 0, 30, DateTimeKind.Utc));

        Assert.False(restarted.Coordinator.RestoreRestIfPending());
        Assert.False(restarted.Session.IsResting);

        // Snapshot was consumed: a second call finds nothing.
        Assert.False(restarted.Coordinator.RestoreRestIfPending());
    }

    [Fact]
    public void HandleRestEndAlarmFired_completes_rest_and_clears_snapshot_on_cold_start()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartRest(10);

        // Fresh process. The OS-held alarm fires after the rest already ended.
        Fixture restarted = Restart(fix, new DateTime(2026, 1, 1, 12, 0, 30, DateTimeKind.Utc));
        restarted.Coordinator.HandleRestEndAlarmFired();

        Assert.Equal(1, restarted.Notifications.ShowCompleteCalls);
        Assert.False(restarted.Session.IsResting);

        // Snapshot consumed: restoring later finds nothing.
        Assert.False(restarted.Coordinator.RestoreRestIfPending());
    }

    [Fact]
    public void Cold_start_page_load_resume_workout_keeps_pending_snapshot()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartRest(90);

        // Process restarts. The user opens the workout page. The page captures
        // the snapshot, loads the in-progress workout (ResumeWorkout) and only
        // then restores the rest.
        Fixture restarted = Restart(fix, new DateTime(2026, 1, 1, 12, 0, 40, DateTimeKind.Utc));
        var captured = restarted.Coordinator.CapturePendingSnapshot();
        Assert.NotNull(captured);

        restarted.Session.ResumeWorkout(SamplePlan(), []);
        Assert.True(restarted.Coordinator.RestoreRestIfPending(captured));
        Assert.True(restarted.Session.IsResting);
        Assert.Equal(50, restarted.Session.RestSecondsRemaining);
    }

    [Fact]
    public void RestoreRestIfPending_falls_back_to_persisted_snapshot()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartRest(90);

        Fixture restarted = Restart(fix, new DateTime(2026, 1, 1, 12, 0, 40, DateTimeKind.Utc));
        Assert.True(restarted.Coordinator.RestoreRestIfPending());
        Assert.Equal(50, restarted.Session.RestSecondsRemaining);
    }

    [Fact]
    public void UpNextOverride_flows_to_shown_state_and_resyncs_mid_rest()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartWorkout(new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Test",
            Exercises =
            [
                new ExercisePlan { Name = "Squat", SetCount = 2, Order = 0, RestIntervalSeconds = 60 },
                new ExercisePlan { Name = "Bench", SetCount = 2, Order = 1, RestIntervalSeconds = 60 }
            ]
        });
        fix.Session.StartRest(60);
        Assert.Equal("Squat", fix.Notifications.ShownStates[^1].NextExerciseName);

        // Changing the up-next pick mid-rest re-syncs even though the
        // countdown itself did not change.
        var shownBefore = fix.Notifications.ShownStates.Count;
        fix.Session.SetNextExerciseOverride(1);

        Assert.True(fix.Notifications.ShownStates.Count > shownBefore);
        WorkoutTimerState state = fix.Notifications.ShownStates[^1];
        Assert.Equal("Bench", state.NextExerciseName);
        Assert.Equal(1, state.NextExerciseIndex);
        Assert.Equal(1, state.NextSetNumber);
        Assert.Equal(2, state.NextSetKindTotal);
        Assert.NotNull(state.RestEndsAtUtc);
    }

    [Fact]
    public void Warmup_up_next_is_flagged_in_state_and_rest_complete_description()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        fix.Session.StartWorkout(new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Test",
            Exercises =
            [
                new ExercisePlan { Name = "Squat", SetCount = 2, WarmupSetCount = 1, Order = 0, RestIntervalSeconds = 60 }
            ]
        });

        WorkoutTimerState ready = fix.Notifications.ShownStates[^1];
        Assert.True(ready.NextSetIsWarmup);
        Assert.Equal(1, ready.NextSetNumber);
        Assert.Equal(1, ready.NextSetKindTotal);

        fix.Session.StartRest(60);
        Assert.Equal("Next up: Squat · Warm-up 1/1", fix.Notifications.ScheduledAlarmDescriptions[^1]);

        // After the warm-up set is logged, the rest-complete alert names the first working set.
        fix.Session.CompleteSet(0, 0);
        fix.Clock.Advance(TimeSpan.FromSeconds(1));
        fix.Session.StartRest(60);

        WorkoutTimerState working = fix.Notifications.ShownStates[^1];
        Assert.False(working.NextSetIsWarmup);
        Assert.Equal(1, working.NextSetNumber);
        Assert.Equal(2, working.NextSetKindTotal);
        Assert.Equal("Next up: Squat · Set 1/2", fix.Notifications.ScheduledAlarmDescriptions[^1]);
    }

    [Fact]
    public void AlertsDisabled_hides_ui_but_keeps_snapshot_for_restore()
    {
        Fixture fix = Build(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), alertsEnabled: false);
        fix.Session.StartRest(90);

        Assert.Empty(fix.Notifications.ShownStates);
        Assert.Empty(fix.Notifications.ScheduledAlarms);
        Assert.True(fix.Notifications.HideUiCalls > 0);

        // Rest state is still persisted so it survives process death.
        Fixture restarted = Restart(fix, new DateTime(2026, 1, 1, 12, 0, 10, DateTimeKind.Utc));
        Assert.True(restarted.Coordinator.RestoreRestIfPending());
        Assert.True(restarted.Session.IsResting);
    }
}
