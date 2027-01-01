using SQLite;

namespace Physiquinator.Core.Data;

[Table("WorkoutSessionLogs")]
public class WorkoutSessionLogEntity
{
    [PrimaryKey]
    public string Id { get; set; } = string.Empty;

    [Indexed]
    public string WorkoutPlanId { get; set; } = string.Empty;

    public string PlanName { get; set; } = string.Empty;

    [Indexed]
    public DateTime StartedAtUtc { get; set; }

    [Indexed]
    public DateTime? EndedAtUtc { get; set; }

    /// <summary>When set, this session was soft-discarded and can be restored within 7 days.</summary>
    public DateTime? DiscardedAtUtc { get; set; }

    /// <summary>JSON snapshot of the workout plan at session start.</summary>
    public string? PlanSnapshotJson { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
