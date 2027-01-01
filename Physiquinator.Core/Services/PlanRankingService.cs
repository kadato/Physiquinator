using Physiquinator.Core.Models;

namespace Physiquinator.Core.Services;

/// <summary>Result of ranking plans for the Home screen.</summary>
public sealed record RankedHomePlans(
    WorkoutPlan? RecommendedPlan,
    string? RecommendedReason,
    IReadOnlyList<WorkoutPlan> ActivePlans,
    IReadOnlyList<WorkoutPlan> DeloadPlans,
    IReadOnlyList<WorkoutPlan> SeasonalPlans,
    IReadOnlyList<WorkoutPlan> ArchivedPlans);

/// <summary>
/// Ranks active plans so the next workout in the user's rotation appears first,
/// while separating deload, seasonal, and archived plans into collapsible sections.
/// </summary>
public static class PlanRankingService
{
    public static RankedHomePlans Rank(
        IEnumerable<WorkoutPlan> plans,
        IReadOnlyDictionary<string, DateTime> lastSessionByPlan,
        Guid? lastCompletedPlanId = null)
    {
        ArgumentNullException.ThrowIfNull(plans);
        ArgumentNullException.ThrowIfNull(lastSessionByPlan);

        var ordered = plans
            .OrderBy(p => p.SortOrder)
            .ThenByDescending(p => p.CreatedAt)
            .ToList();

        var active = new List<WorkoutPlan>();
        var deload = new List<WorkoutPlan>();
        var seasonal = new List<WorkoutPlan>();
        var archived = new List<WorkoutPlan>();

        foreach (var plan in ordered)
        {
            switch (plan.Category)
            {
                case PlanCategory.Deload:
                    deload.Add(plan);
                    break;
                case PlanCategory.Seasonal:
                    seasonal.Add(plan);
                    break;
                case PlanCategory.Archived:
                    archived.Add(plan);
                    break;
                default:
                    active.Add(plan);
                    break;
            }
        }

        if (active.Count == 0)
            return new RankedHomePlans(null, null, [], deload, seasonal, archived);

        // Rotate from the most recently completed active plan so the next day
        // in the user's split naturally rises to the top.
        WorkoutPlan? lastActivePlan = null;
        if (lastCompletedPlanId.HasValue && lastCompletedPlanId.Value != Guid.Empty)
            lastActivePlan = active.FirstOrDefault(p => p.Id == lastCompletedPlanId.Value);

        if (lastActivePlan == null)
        {
            DateTime latestUtc = DateTime.MinValue;
            foreach (var plan in active)
            {
                if (lastSessionByPlan.TryGetValue(plan.Id.ToString(), out var doneUtc) && doneUtc > latestUtc)
                {
                    latestUtc = doneUtc;
                    lastActivePlan = plan;
                }
            }
        }

        List<WorkoutPlan> rankedActive;
        string? reason;
        if (lastActivePlan != null && active.Count > 1)
        {
            var lastIdx = active.IndexOf(lastActivePlan);
            var startIdx = (lastIdx + 1) % active.Count;
            rankedActive = [];
            for (var i = 0; i < active.Count; i++)
                rankedActive.Add(active[(startIdx + i) % active.Count]);
            reason = $"Up next after {lastActivePlan.Name}";
        }
        else if (lastActivePlan != null)
        {
            rankedActive = active;
            reason = "Next in rotation";
        }
        else
        {
            rankedActive = active;
            reason = "Start here";
        }

        return new RankedHomePlans(
            rankedActive[0],
            reason,
            rankedActive,
            deload,
            seasonal,
            archived);
    }
}
