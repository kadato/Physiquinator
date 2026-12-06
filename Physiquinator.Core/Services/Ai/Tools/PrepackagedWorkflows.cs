using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using System.Text.Json;

namespace Physiquinator.Core.Services.Ai.Tools;

public sealed class GenerateDeloadPlanWorkflowTool(WorkoutPlanService planService) : IAiTool
{
    public string Name => "generate_deload_plan";
    public string Description => "Pre-packaged workflow: Generate a deload version of an existing plan with 50% reduced set volume and slightly lighter target weights.";

    public object ParametersSchema => AiToolSchemaHelper.PlanIdOnlySchema("GUID ID of the base plan to generate deload for");

    public async Task<string> ExecuteAsync(string argumentsJson)
    {
        if (!AiToolSchemaHelper.TryParsePlanId(argumentsJson, out Guid planId, out var planIdError))
        {
            return planIdError!;
        }

        WorkoutPlan? basePlan = await planService.GetPlanAsync(planId);
        if (basePlan == null)
        {
            return JsonSerializer.Serialize(new { success = false, error = "Base plan not found" });
        }

        var deloadPlan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = $"{basePlan.Name} (Deload Week)",
            Exercises = [.. basePlan.Exercises.Select(e => new ExercisePlan
            {
                Id = Guid.NewGuid(),
                Name = e.Name,
                SetCount = Math.Max(2, (int)Math.Ceiling(e.SetCount * 0.5)),
                WarmupSetCount = e.WarmupSetCount,
                SupersetGroupId = e.SupersetGroupId,
                DefaultReps = e.DefaultReps,
                // Only weighted exercises get a lighter target. A 10% cut would
                // reduce assistance on a bodyweight offset, making it harder,
                // and a hold keeps its added load.
                DefaultWeightKg = e.LogType == ExerciseLogType.WeightAndReps && e.DefaultWeightKg.HasValue
                    ? Math.Round(e.DefaultWeightKg.Value * 0.9, 1)
                    : e.DefaultWeightKg,
                RestIntervalSeconds = Math.Max(60, e.RestIntervalSeconds - 15),
                Order = e.Order,
                BodyweightPercent = e.BodyweightPercent,
                LogType = e.LogType
            })]
        };

        await planService.SavePlanAsync(deloadPlan);
        return JsonSerializer.Serialize(new
        {
            success = true,
            deloadPlanId = deloadPlan.Id,
            message = $"Created deload plan '{deloadPlan.Name}' with {deloadPlan.Exercises.Count} exercises."
        });
    }
}

public sealed class CalculateProgressiveOverloadWorkflowTool(WorkoutHistoryRepository repository, WorkoutPlanService planService) : IAiTool
{
    public string Name => "calculate_progressive_overload";
    public string Description => "Pre-packaged workflow: Analyzes recent completed session performance and calculates recommended progressive overload target weights and reps per exercise.";

    public object ParametersSchema => AiToolSchemaHelper.EmptySchema();

    public async Task<string> ExecuteAsync(string argumentsJson)
    {
        List<WorkoutPlan> plans = await planService.GetAllPlansAsync();
        var recommendations = new List<object>();

        foreach (WorkoutPlan plan in plans)
        {
            IReadOnlyList<ExerciseProgressRow> progressRows = await repository.GetExercisesSessionProgressAsync(plan.Id);
            var latestByExercise = progressRows
                .GroupBy(r => r.ExerciseName)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (ExercisePlan exercise in plan.Exercises)
            {
                if (!latestByExercise.TryGetValue(exercise.Name, out ExerciseProgressRow? latestSession) || latestSession is null) continue;

                double? recommendedWeight;
                string reason;
                if (exercise.LogType == ExerciseLogType.Duration)
                {
                    recommendedWeight = exercise.DefaultWeightKg;
                    reason = "Add 5 seconds per hold before adding load.";
                }
                else if (exercise.LogType == ExerciseLogType.BodyweightReps)
                {
                    recommendedWeight = latestSession.BestWeightKg ?? exercise.DefaultWeightKg;
                    reason = "Add one rep per set at the same added load, or use less assistance, before adding weight.";
                }
                else if (latestSession.BestWeightKg is { } lastWeight)
                {
                    recommendedWeight = Math.Round(lastWeight * 1.025, 1);
                    reason = $"Increase weight by +2.5% from {lastWeight}kg to {recommendedWeight}kg for next session.";
                }
                else
                {
                    recommendedWeight = exercise.DefaultWeightKg;
                    reason = "Focus on adding 1 extra rep per set before increasing weight.";
                }

                recommendations.Add(new
                {
                    planName = plan.Name,
                    exerciseName = exercise.Name,
                    logType = exercise.LogType,
                    lastLoggedWeightKg = latestSession.BestWeightKg,
                    lastLoggedTotalReps = latestSession.TotalReps,
                    targetRepsConfigured = exercise.DefaultReps,
                    recommendedWeightKg = recommendedWeight,
                    recommendationReason = reason
                });
            }
        }

        return JsonSerializer.Serialize(new
        {
            success = true,
            totalAnalyzed = recommendations.Count,
            recommendations
        });
    }
}
