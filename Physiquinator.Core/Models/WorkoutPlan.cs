namespace Physiquinator.Core.Models;

public class WorkoutPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Workout";
    public List<ExercisePlan> Exercises { get; set; } = [];
    /// <summary>Rest interval in seconds between sets.</summary>
    public int RestIntervalSeconds { get; set; } = 60;
    /// <summary>Default number of sets for new exercises.</summary>
    public int DefaultSetCount { get; set; } = 4;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; }
    public int SortOrder { get; set; }
}
