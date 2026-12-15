using SQLite;

namespace Physiquinator.Core.Data;

[Table("WorkoutSetLogs")]
public class WorkoutSetLogEntity
{
    [PrimaryKey]
    public string Id { get; set; } = string.Empty;

    [Indexed]
    public string SessionId { get; set; } = string.Empty;

    public int ExerciseIndex { get; set; }

    [Indexed]
    public string ExerciseName { get; set; } = string.Empty;

    public int SetIndex { get; set; }

    public DateTime CompletedAtUtc { get; set; }

    public int? Reps { get; set; }

    public double? WeightKg { get; set; }

    /// <summary>True when this set was logged as a warm-up set.</summary>
    public bool IsWarmup { get; set; }

    /// <summary>UTC timestamp of the last edit to this set. Sync merging uses this timestamp.</summary>
    public DateTime UpdatedAtUtc { get; set; }
}
