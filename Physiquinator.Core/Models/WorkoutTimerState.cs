namespace Physiquinator.Core.Models;

/// <summary>
/// Snapshot of the active workout pushed to platform surfaces (ongoing
/// notification, floating overlay) whenever it changes. Rest fields describe
/// the running countdown when resting. The next-exercise fields describe the
/// upcoming set so quick actions can log it from the background.
/// <see cref="NextSetNumber"/> and <see cref="NextSetKindTotal"/> count within
/// warm-ups or within working sets, never across both.
/// </summary>
public sealed record WorkoutTimerState(
    string? PlanName,
    DateTime? RestEndsAtUtc,
    int RestRemainingSeconds,
    string? NextExerciseName,
    int? NextExerciseIndex,
    int? NextSetNumber,
    int? NextSetKindTotal,
    bool NextSetIsWarmup = false);
