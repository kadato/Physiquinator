using Physiquinator.Core.Data;
using Physiquinator.Core.Models;

namespace Physiquinator.Core.Services;

/// <summary>
/// Tracks weight and rep inputs for each set during a workout. Initialize
/// seeds each set from the last fully completed session when the session has
/// values for that set. ApplyLoggedSets and RecordLoggedSet then seed each
/// uncompleted set from the most recent logged values for the same exercise
/// in the active workout. Seeding skips sets seeded from history and sets
/// the user already edited.
/// </summary>
public sealed class WorkoutSetInputTracker
{
    private readonly Dictionary<(int ExerciseIndex, int SetIndex), (double? Weight, int? Reps)> _inputs = [];
    private readonly HashSet<(int ExerciseIndex, int SetIndex)> _seededFromHistory = [];
    private readonly HashSet<(int ExerciseIndex, int SetIndex)> _userEditedSets = [];

    public (double? Weight, int? Reps) GetOrDefault(
        int exerciseIndex,
        int setIndex,
        (double? Weight, int? Reps) fallback) =>
        _inputs.GetValueOrDefault((exerciseIndex, setIndex), fallback);

    public void Initialize(
        WorkoutPlan plan,
        IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> lastCompletedMetrics,
        IReadOnlyList<WorkoutSetLogEntity>? loggedSets,
        int defaultReps,
        Func<int, int, bool> isSetCompleted)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(lastCompletedMetrics);
        ArgumentNullException.ThrowIfNull(isSetCompleted);

        _inputs.Clear();
        _seededFromHistory.Clear();
        _userEditedSets.Clear();

        for (var e = 0; e < plan.Exercises.Count; e++)
        {
            ExercisePlan exercise = plan.Exercises[e];
            lastCompletedMetrics.TryGetValue(exercise.Name, out IReadOnlyDictionary<int, LastSetMetrics>? setMetrics);

            for (var s = 0; s < exercise.TotalSetCount; s++)
            {
                if (setMetrics != null && setMetrics.TryGetValue(s, out LastSetMetrics? sm))
                {
                    _seededFromHistory.Add((e, s));
                    _inputs[(e, s)] = (
                        sm.WeightKg ?? exercise.DefaultWeightKg ?? 0,
                        sm.Reps ?? exercise.DefaultReps ?? defaultReps);
                }
                else
                {
                    _inputs[(e, s)] = (
                        exercise.DefaultWeightKg ?? 0,
                        exercise.DefaultReps ?? defaultReps);
                }
            }
        }

        if (loggedSets is { Count: > 0 })
            ApplyLoggedSets(plan, loggedSets, isSetCompleted);
    }

    public void ApplyLoggedSets(
        WorkoutPlan plan,
        IReadOnlyList<WorkoutSetLogEntity> loggedSets,
        Func<int, int, bool> isSetCompleted)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(loggedSets);
        ArgumentNullException.ThrowIfNull(isSetCompleted);

        var lastByExercise = new Dictionary<int, (double Weight, int Reps)>();
        foreach (WorkoutSetLogEntity set in loggedSets)
        {
            var w = set.WeightKg ?? 0;
            var r = set.Reps ?? 0;
            _inputs[(set.ExerciseIndex, set.SetIndex)] = (w, r);
            lastByExercise[set.ExerciseIndex] = (w, r);
        }

        foreach (var (exerciseIndex, (weight, reps)) in lastByExercise)
        {
            if (exerciseIndex < 0 || exerciseIndex >= plan.Exercises.Count)
                continue;

            SeedUncompletedSets(
                exerciseIndex,
                plan.Exercises[exerciseIndex].TotalSetCount,
                weight,
                reps,
                isSetCompleted);
        }
    }

    public void SetWeight(int exerciseIndex, int setIndex, double? weight)
    {
        var key = (exerciseIndex, setIndex);
        _userEditedSets.Add(key);
        var current = _inputs.GetValueOrDefault(key, (null, null));
        _inputs[key] = (weight, current.Reps);
    }

    public void SetReps(int exerciseIndex, int setIndex, int? reps)
    {
        var key = (exerciseIndex, setIndex);
        _userEditedSets.Add(key);
        var current = _inputs.GetValueOrDefault(key, (null, null));
        _inputs[key] = (current.Weight, reps);
    }

    public void RecordLoggedSet(
        int exerciseIndex,
        int setIndex,
        int totalSetCount,
        double weight,
        int reps,
        Func<int, int, bool> isSetCompleted)
    {
        ArgumentNullException.ThrowIfNull(isSetCompleted);

        _inputs[(exerciseIndex, setIndex)] = (weight, reps);
        SeedUncompletedSets(exerciseIndex, totalSetCount, weight, reps, isSetCompleted);
    }

    public void SeedUncompletedSets(
        int exerciseIndex,
        int totalSetCount,
        double weight,
        int reps,
        Func<int, int, bool> isSetCompleted)
    {
        ArgumentNullException.ThrowIfNull(isSetCompleted);

        for (var s = 0; s < totalSetCount; s++)
        {
            var key = (exerciseIndex, s);
            if (!isSetCompleted(exerciseIndex, s)
                && !_seededFromHistory.Contains(key)
                && !_userEditedSets.Contains(key))
            {
                _inputs[key] = (weight, reps);
            }
        }
    }

    public void RemapExerciseIndexes(IReadOnlyDictionary<int, int> mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);

        var items = _inputs
            .Select(kv => (Key: (mapping.GetValueOrDefault(kv.Key.ExerciseIndex, kv.Key.ExerciseIndex), kv.Key.SetIndex), kv.Value))
            .ToList();
        _inputs.Clear();
        foreach (var (key, value) in items)
            _inputs[key] = value;

        RemapKeySet(_seededFromHistory, mapping);
        RemapKeySet(_userEditedSets, mapping);
    }

    private static void RemapKeySet(
        HashSet<(int ExerciseIndex, int SetIndex)> set,
        IReadOnlyDictionary<int, int> mapping)
    {
        var remapped = set
            .Select(k => (mapping.GetValueOrDefault(k.ExerciseIndex, k.ExerciseIndex), k.SetIndex))
            .ToList();
        set.Clear();
        foreach (var key in remapped)
            set.Add(key);
    }
}
