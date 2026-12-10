using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Xunit;

namespace Physiquinator.Tests.Services;

/// <summary>
/// Guards background set logging from the notification quick actions and the
/// floating overlay: defaults, explicit metrics, duration exercises, the
/// last-set completion and undo.
/// </summary>
public class WorkoutQuickActionServiceTests : IAsyncLifetime
{
    private AppDatabase _db = null!;
    private WorkoutHistoryRepository _history = null!;

    static WorkoutQuickActionServiceTests() => SQLitePCL.Batteries_V2.Init();

    public async Task InitializeAsync()
    {
        _db = new AppDatabase(":memory:");
        await _db.EnsureInitializedAsync();
        _history = new WorkoutHistoryRepository(_db, TimeProvider.System);
    }

    public async Task DisposeAsync() => await _db.Database.CloseAsync();

    private async Task<(WorkoutSessionService Session, WorkoutQuickActionService Actions, string SessionId)> BuildAsync(WorkoutPlan plan)
    {
        var session = new WorkoutSessionService(TimeProvider.System);
        session.StartWorkout(plan);
        var sessionId = await _history.BeginSessionAsync(plan.Id, plan.Name);
        return (session, new WorkoutQuickActionService(session, _history), sessionId);
    }

    private static WorkoutPlan SamplePlan() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Push",
        Exercises =
        [
            new ExercisePlan { Name = "Bench press", SetCount = 3, Order = 0, RestIntervalSeconds = 90, DefaultWeightKg = 60, DefaultReps = 8 },
            new ExercisePlan { Name = "Dips", SetCount = 2, Order = 1, RestIntervalSeconds = 60 }
        ]
    };

    [Fact]
    public async Task LogNextSetAsync_logs_first_set_with_exercise_defaults_and_starts_rest()
    {
        (WorkoutSessionService? session, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(SamplePlan());

        QuickActionResult result = await actions.LogNextSetAsync();

        Assert.Equal(QuickActionStatus.Logged, result.Status);
        Assert.Equal("Bench press", result.ExerciseName);
        Assert.Equal(1, result.LoggedSetIndex);
        Assert.Equal(3, result.SetTotal);

        Assert.True(session.IsSetCompleted(0, 0));
        Assert.True(session.IsResting);
        Assert.Equal(90, session.ActiveRestDurationSeconds);

        IReadOnlyList<WorkoutSetLogEntity> logged = await _history.GetSetsForSessionAsync(sessionId);
        WorkoutSetLogEntity set = Assert.Single(logged);
        Assert.Equal(0, set.ExerciseIndex);
        Assert.Equal("Bench press", set.ExerciseName);
        Assert.Equal(8, set.Reps);
        Assert.Equal(60, set.WeightKg);
    }

    [Fact]
    public async Task LogNextSetAsync_uses_the_current_plans_open_session()
    {
        (WorkoutSessionService? session, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(SamplePlan());

        // A newer open session for another plan must not receive this set.
        var otherSessionId = Guid.NewGuid().ToString();
        await _db.Database.InsertAsync(new WorkoutSessionLogEntity
        {
            Id = otherSessionId,
            WorkoutPlanId = Guid.NewGuid().ToString(),
            PlanName = "Other plan",
            StartedAtUtc = DateTime.UtcNow.AddMinutes(1)
        });

        QuickActionResult result = await actions.LogNextSetAsync();

        Assert.Equal(QuickActionStatus.Logged, result.Status);
        Assert.Empty(await _history.GetSetsForSessionAsync(otherSessionId));
        Assert.Single(await _history.GetSetsForSessionAsync(sessionId));
        Assert.True(session.IsSetCompleted(0, 0));
    }

    [Fact]
    public async Task LogNextSetAsync_uses_explicit_metrics_when_provided()
    {
        (WorkoutSessionService _, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(SamplePlan());

        QuickActionResult result = await actions.LogNextSetAsync(72.5, 6);

        Assert.Equal(QuickActionStatus.Logged, result.Status);

        IReadOnlyList<WorkoutSetLogEntity> logged = await _history.GetSetsForSessionAsync(sessionId);
        WorkoutSetLogEntity set = Assert.Single(logged);
        Assert.Equal(6, set.Reps);
        Assert.Equal(72.5, set.WeightKg);
    }

    [Fact]
    public async Task LogNextSetAsync_advances_exercise_and_reports_one_based_set_index()
    {
        (WorkoutSessionService _, WorkoutQuickActionService? actions, var _) = await BuildAsync(SamplePlan());

        await actions.LogNextSetAsync();
        await actions.LogNextSetAsync();
        QuickActionResult result = await actions.LogNextSetAsync();

        Assert.Equal(QuickActionStatus.Logged, result.Status);
        Assert.Equal("Bench press", result.ExerciseName);
        Assert.Equal(3, result.LoggedSetIndex);
        Assert.Equal(3, result.SetTotal);
    }

    [Fact]
    public async Task LogNextSetAsync_moves_to_next_exercise_when_current_is_done()
    {
        (WorkoutSessionService _, WorkoutQuickActionService? actions, var _) = await BuildAsync(SamplePlan());

        for (var i = 0; i < 3; i++)
            await actions.LogNextSetAsync();

        QuickActionResult result = await actions.LogNextSetAsync();

        Assert.Equal(QuickActionStatus.Logged, result.Status);
        Assert.Equal("Dips", result.ExerciseName);
        Assert.Equal(1, result.LoggedSetIndex);
        Assert.Equal(2, result.SetTotal);
    }

    [Fact]
    public async Task LogNextSetAsync_returns_WorkoutCompleted_and_skips_rest_on_last_set()
    {
        (WorkoutSessionService? session, WorkoutQuickActionService? actions, var _) = await BuildAsync(SamplePlan());

        QuickActionResult result = new(QuickActionStatus.Logged);
        for (var i = 0; i < 5; i++)
            result = await actions.LogNextSetAsync();

        Assert.Equal(QuickActionStatus.WorkoutCompleted, result.Status);
        Assert.Equal("Dips", result.ExerciseName);
        Assert.Equal(2, result.LoggedSetIndex);
        Assert.False(session.IsResting);
    }

    [Fact]
    public async Task LogNextSetAsync_returns_NothingToLog_when_workout_is_done()
    {
        (WorkoutSessionService _, WorkoutQuickActionService? actions, var _) = await BuildAsync(SamplePlan());

        for (var i = 0; i < 5; i++)
            await actions.LogNextSetAsync();

        QuickActionResult result = await actions.LogNextSetAsync();

        Assert.Equal(QuickActionStatus.NothingToLog, result.Status);
        Assert.Null(result.ExerciseName);
    }

    [Fact]
    public async Task LogNextSetAsync_duration_exercise_logs_default_weight()
    {
        var plan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Mobility",
            Exercises =
            [
                new ExercisePlan { Name = "Plank", SetCount = 2, Order = 0, RestIntervalSeconds = 45, LogType = ExerciseLogType.Duration, DefaultReps = 3 }
            ]
        };
        (WorkoutSessionService _, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(plan);

        QuickActionResult result = await actions.LogNextSetAsync();

        Assert.Equal(QuickActionStatus.Logged, result.Status);

        IReadOnlyList<WorkoutSetLogEntity> logged = await _history.GetSetsForSessionAsync(sessionId);
        WorkoutSetLogEntity set = Assert.Single(logged);
        Assert.Equal(0, set.WeightKg);
        Assert.Equal(3, set.Reps);
    }

    [Fact]
    public async Task LogNextSetAsync_duration_exercise_logs_added_load()
    {
        var plan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Mobility",
            Exercises =
            [
                new ExercisePlan { Name = "Plank", SetCount = 2, Order = 0, RestIntervalSeconds = 45, LogType = ExerciseLogType.Duration, DefaultReps = 60, DefaultWeightKg = 10 }
            ]
        };
        (WorkoutSessionService _, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(plan);

        QuickActionResult result = await actions.LogNextSetAsync(10, null);

        Assert.Equal(QuickActionStatus.Logged, result.Status);

        IReadOnlyList<WorkoutSetLogEntity> logged = await _history.GetSetsForSessionAsync(sessionId);
        WorkoutSetLogEntity set = Assert.Single(logged);
        Assert.Equal(10, set.WeightKg);
        Assert.Equal(60, set.Reps);
    }

    [Fact]
    public async Task LogNextSetAsync_logs_up_next_override_exercise()
    {
        var plan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = "Test",
            Exercises =
            [
                new ExercisePlan { Name = "Squat", SetCount = 2, Order = 0, RestIntervalSeconds = 60, DefaultReps = 5, DefaultWeightKg = 100 },
                new ExercisePlan { Name = "Bench Press", SetCount = 2, Order = 1, RestIntervalSeconds = 60, DefaultReps = 8, DefaultWeightKg = 60 }
            ]
        };
        (WorkoutSessionService session, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(plan);
        session.SetNextExerciseOverride(1);

        QuickActionResult result = await actions.LogNextSetAsync(null, null);

        Assert.Equal(QuickActionStatus.Logged, result.Status);
        Assert.Equal("Bench Press", result.ExerciseName);

        IReadOnlyList<WorkoutSetLogEntity> logged = await _history.GetSetsForSessionAsync(sessionId);
        WorkoutSetLogEntity set = Assert.Single(logged);
        Assert.Equal(1, set.ExerciseIndex);
        Assert.Equal("Bench Press", set.ExerciseName);
        Assert.Equal(60, set.WeightKg);
        Assert.Equal(8, set.Reps);
    }

    [Fact]
    public async Task UndoLastSetAsync_removes_set_and_history_row_and_stops_rest()
    {
        (WorkoutSessionService? session, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(SamplePlan());
        await actions.LogNextSetAsync();
        Assert.True(session.IsResting);

        await actions.UndoLastSetAsync();

        Assert.False(session.IsSetCompleted(0, 0));
        Assert.False(session.IsResting);
        Assert.Empty(await _history.GetSetsForSessionAsync(sessionId));
    }

    [Fact]
    public async Task UndoLastSetAsync_is_noop_without_sets()
    {
        (WorkoutSessionService? session, WorkoutQuickActionService? actions, var _) = await BuildAsync(SamplePlan());

        await actions.UndoLastSetAsync();

        Assert.Empty(session.CompletedSets);
    }

    [Fact]
    public async Task LogNextSetAsync_seeds_from_last_set_of_same_exercise_when_no_past_completed_workout()
    {
        (WorkoutSessionService _, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(SamplePlan());

        await actions.LogNextSetAsync(72.5, 6);
        await actions.LogNextSetAsync();

        IReadOnlyList<WorkoutSetLogEntity> logged = await _history.GetSetsForSessionAsync(sessionId);
        Assert.Equal(2, logged.Count);
        Assert.Equal(72.5, logged[1].WeightKg);
        Assert.Equal(6, logged[1].Reps);
    }

    [Fact]
    public async Task LogNextSetAsync_uses_past_completed_workout_metrics_when_available()
    {
        WorkoutPlan plan = SamplePlan();
        var snapshot = System.Text.Json.JsonSerializer.Serialize(plan);
        var pastId = await _history.BeginSessionAsync(plan.Id, plan.Name, snapshot);
        await _history.LogSetAsync(pastId, 0, "Bench press", 0, reps: 10, weightKg: 70);
        await _history.LogSetAsync(pastId, 0, "Bench press", 1, reps: 8, weightKg: 75);
        await _history.LogSetAsync(pastId, 0, "Bench press", 2, reps: 6, weightKg: 80);
        await _history.LogSetAsync(pastId, 1, "Dips", 0, reps: 12, weightKg: 0);
        await _history.LogSetAsync(pastId, 1, "Dips", 1, reps: 10, weightKg: 0);
        await _history.EndSessionAsync(pastId);

        (WorkoutSessionService _, WorkoutQuickActionService? actions, var sessionId) = await BuildAsync(plan);

        await actions.LogNextSetAsync();
        await actions.LogNextSetAsync();

        IReadOnlyList<WorkoutSetLogEntity> logged = await _history.GetSetsForSessionAsync(sessionId);
        Assert.Equal(2, logged.Count);
        Assert.Equal(70, logged[0].WeightKg);
        Assert.Equal(10, logged[0].Reps);
        Assert.Equal(75, logged[1].WeightKg);
        Assert.Equal(8, logged[1].Reps);
    }
}
