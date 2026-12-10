using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Xunit;

namespace Physiquinator.Tests.Services;

public class WorkoutSetInputTrackerTests
{
    private static WorkoutPlan TwoExercisePlan() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Push",
        Exercises =
        [
            new ExercisePlan { Name = "Bench Press", SetCount = 3, Order = 0, DefaultWeightKg = 60, DefaultReps = 8 },
            new ExercisePlan { Name = "Incline Press", SetCount = 2, Order = 1, DefaultWeightKg = 40, DefaultReps = 10 }
        ]
    };

    [Fact]
    public void Logging_a_set_without_past_completed_workout_seeds_remaining_sets_of_same_exercise()
    {
        WorkoutPlan plan = TwoExercisePlan();
        var completed = new HashSet<(int, int)>();
        var tracker = new WorkoutSetInputTracker();
        tracker.Initialize(plan, new Dictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>(), null, 10, (e, s) => completed.Contains((e, s)));

        tracker.SetWeight(0, 0, 75);
        tracker.SetReps(0, 0, 10);
        completed.Add((0, 0));
        tracker.RecordLoggedSet(0, 0, plan.Exercises[0].TotalSetCount, 75, 10, (e, s) => completed.Contains((e, s)));

        Assert.Equal((75, 10), tracker.GetOrDefault(0, 1, (null, null)));
        Assert.Equal((75, 10), tracker.GetOrDefault(0, 2, (null, null)));
        Assert.Equal((40, 10), tracker.GetOrDefault(1, 0, (null, null)));

        tracker.SetWeight(0, 1, 80);
        tracker.SetReps(0, 1, 6);
        completed.Add((0, 1));
        tracker.RecordLoggedSet(0, 1, plan.Exercises[0].TotalSetCount, 80, 6, (e, s) => completed.Contains((e, s)));

        Assert.Equal((80, 6), tracker.GetOrDefault(0, 2, (null, null)));
    }

    [Fact]
    public void User_edited_later_set_is_not_overwritten_by_earlier_set_log()
    {
        WorkoutPlan plan = TwoExercisePlan();
        var completed = new HashSet<(int, int)>();
        var tracker = new WorkoutSetInputTracker();
        tracker.Initialize(plan, new Dictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>(), null, 10, (e, s) => completed.Contains((e, s)));

        tracker.SetWeight(0, 1, 90);
        tracker.SetReps(0, 1, 5);

        completed.Add((0, 0));
        tracker.RecordLoggedSet(0, 0, plan.Exercises[0].TotalSetCount, 75, 10, (e, s) => completed.Contains((e, s)));

        Assert.Equal((90, 5), tracker.GetOrDefault(0, 1, (null, null)));
        Assert.Equal((75, 10), tracker.GetOrDefault(0, 2, (null, null)));
    }

    [Fact]
    public void Past_completed_workout_per_set_values_are_preserved_while_new_sets_seed_from_previous()
    {
        WorkoutPlan plan = TwoExercisePlan();
        var completed = new HashSet<(int, int)>();
        var tracker = new WorkoutSetInputTracker();
        var history = new Dictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>
        {
            ["Bench Press"] = new Dictionary<int, LastSetMetrics>
            {
                [0] = new LastSetMetrics(10, 60),
                [1] = new LastSetMetrics(8, 80)
            }
        };

        tracker.Initialize(plan, history, null, 10, (e, s) => completed.Contains((e, s)));

        Assert.Equal((60, 10), tracker.GetOrDefault(0, 0, (null, null)));
        Assert.Equal((80, 8), tracker.GetOrDefault(0, 1, (null, null)));
        Assert.Equal((60, 8), tracker.GetOrDefault(0, 2, (null, null)));

        completed.Add((0, 0));
        tracker.RecordLoggedSet(0, 0, plan.Exercises[0].TotalSetCount, 65, 10, (e, s) => completed.Contains((e, s)));

        // Set 1 kept its past completed workout metrics. Set 2 has no past metrics, so it seeded from set 0.
        Assert.Equal((80, 8), tracker.GetOrDefault(0, 1, (null, null)));
        Assert.Equal((65, 10), tracker.GetOrDefault(0, 2, (null, null)));
    }

    [Fact]
    public void Resuming_session_without_past_completed_workout_seeds_uncompleted_sets_from_last_logged()
    {
        WorkoutPlan plan = TwoExercisePlan();
        var completed = new HashSet<(int, int)> { (0, 0) };
        var tracker = new WorkoutSetInputTracker();
        IReadOnlyList<WorkoutSetLogEntity> loggedSets =
        [
            new WorkoutSetLogEntity
            {
                ExerciseIndex = 0,
                ExerciseName = "Bench Press",
                SetIndex = 0,
                WeightKg = 77.5,
                Reps = 9,
                CompletedAtUtc = DateTime.UtcNow
            }
        ];

        tracker.Initialize(plan, new Dictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>(), loggedSets, 10, (e, s) => completed.Contains((e, s)));

        Assert.Equal((77.5, 9), tracker.GetOrDefault(0, 0, (null, null)));
        Assert.Equal((77.5, 9), tracker.GetOrDefault(0, 1, (null, null)));
        Assert.Equal((77.5, 9), tracker.GetOrDefault(0, 2, (null, null)));
        Assert.Equal((40, 10), tracker.GetOrDefault(1, 0, (null, null)));
    }

    [Fact]
    public void RemapExerciseIndexes_preserves_history_and_user_edit_guards()
    {
        WorkoutPlan plan = TwoExercisePlan();
        var completed = new HashSet<(int, int)>();
        var tracker = new WorkoutSetInputTracker();
        var history = new Dictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>
        {
            ["Bench Press"] = new Dictionary<int, LastSetMetrics>
            {
                [0] = new LastSetMetrics(10, 60),
                [1] = new LastSetMetrics(8, 80)
            }
        };

        tracker.Initialize(plan, history, null, 10, (e, s) => completed.Contains((e, s)));
        tracker.SetWeight(0, 2, 95);
        tracker.RemapExerciseIndexes(new Dictionary<int, int> { [0] = 1, [1] = 0 });

        completed.Add((1, 0));
        tracker.RecordLoggedSet(1, 0, plan.Exercises[0].TotalSetCount, 70, 10, (e, s) => completed.Contains((e, s)));

        Assert.Equal((80, 8), tracker.GetOrDefault(1, 1, (null, null)));
        Assert.Equal((95, 8), tracker.GetOrDefault(1, 2, (null, null)));
    }
}
