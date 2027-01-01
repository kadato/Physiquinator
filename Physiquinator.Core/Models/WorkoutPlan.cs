namespace Physiquinator.Core.Models;

/// <summary>
/// Organizes plans on Home so daily active routines stay ranked on top while
/// deload, seasonal, or archived plans tuck into collapsible sections.
/// </summary>
public enum PlanCategory
{
    Active = 0,
    Deload = 1,
    Seasonal = 2,
    Archived = 3
}

public class WorkoutPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Workout";
    public List<ExercisePlan> Exercises { get; set; } = [];
    /// <summary>Rest interval in seconds between sets.</summary>
    public int RestIntervalSeconds { get; set; } = 90;
    /// <summary>Default number of sets for new exercises.</summary>
    public int DefaultSetCount { get; set; } = 4;
    /// <summary>Section classification for Home ranking and grouping.</summary>
    public PlanCategory Category { get; set; } = PlanCategory.Active;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; }
    public int SortOrder { get; set; }
}
