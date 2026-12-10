using Physiquinator.Core.Models;
using System.Text.Json;

namespace Physiquinator.Core.Services.Ai.Tools;

public sealed class GetWorkoutPlansTool(WorkoutPlanService planService) : IAiTool
{
    public string Name => "get_workout_plans";
    public string Description => "Get all existing workout plans, including exercise lists, sets, reps, and target weights.";

    public object ParametersSchema => AiToolSchemaHelper.EmptySchema();

    public async Task<string> ExecuteAsync(string argumentsJson)
    {
        List<WorkoutPlan> plans = await planService.GetAllPlansAsync();
        var result = plans.Select(p => new
        {
            p.Id,
            p.Name,
            p.RestIntervalSeconds,
            p.DefaultSetCount,
            Exercises = p.Exercises.Select(e => new
            {
                e.Id,
                e.Name,
                e.LogType,
                TargetSets = e.SetCount,
                TargetReps = e.DefaultReps,
                TargetWeightKg = e.DefaultWeightKg,
                BodyweightPercent = e.BodyweightPercent,
                RestTimerSeconds = e.RestIntervalSeconds
            })
        });

        return JsonSerializer.Serialize(result);
    }
}

public sealed class CreateWorkoutPlanTool(WorkoutPlanService planService) : IAiTool
{
    private const string NameProperty = "name";
    private const string StringType = "string";

    public string Name => "create_workout_plan";
    public string Description => "Create a new workout plan with a list of exercises.";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            name = new { type = StringType, description = "Name of the workout plan (for example, 'Push A', 'Upper Body')" },
            exercises = new
            {
                type = "array",
                description = "List of exercises in the plan",
                items = new
                {
                    type = "object",
                    properties = AiToolSchemaHelper.ExerciseItemProperties(includeId: false),
                    required = new[] { NameProperty }
                }
            }
        },
        required = new[] { NameProperty }
    };

    public async Task<string> ExecuteAsync(string argumentsJson)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        JsonElement root = doc.RootElement;

        if (!root.TryGetProperty(NameProperty, out JsonElement nameProp) || string.IsNullOrWhiteSpace(nameProp.GetString()))
        {
            return JsonSerializer.Serialize(new { success = false, error = "Missing workout plan name" });
        }

        var planName = nameProp.GetString()!.Trim();

        var plan = new WorkoutPlan
        {
            Id = Guid.NewGuid(),
            Name = planName,
            Exercises = ParseExercisesJson(root)
        };

        await planService.SavePlanAsync(plan);
        return JsonSerializer.Serialize(new { success = true, planId = plan.Id, message = $"Created workout plan '{plan.Name}' with {plan.Exercises.Count} exercises." });
    }

    private static List<ExercisePlan> ParseExercisesJson(JsonElement root)
    {
        if (!root.TryGetProperty("exercises", out JsonElement exArray) || exArray.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return WorkoutPlanToolHelper.ParseExerciseList(exArray);
    }
}

public sealed class UpdateWorkoutPlanTool(WorkoutPlanService planService) : IAiTool
{
    private const string PlanIdProperty = "planId";
    private const string NameProperty = "name";
    private const string StringType = "string";

    public string Name => "update_workout_plan";
    public string Description => "Update an existing workout plan (change name or modify exercise list).";

    public object ParametersSchema => new
    {
        type = "object",
        properties = new
        {
            planId = AiToolSchemaHelper.PlanIdProperty("GUID ID of the plan to update"),
            name = new { type = StringType, description = "New name of the plan (optional)" },
            exercises = new
            {
                type = "array",
                description = "Updated exercises array (replaces current exercise list if provided)",
                items = new
                {
                    type = "object",
                    properties = AiToolSchemaHelper.ExerciseItemProperties(includeId: true),
                    required = new[] { NameProperty }
                }
            }
        },
        required = new[] { PlanIdProperty }
    };

    public async Task<string> ExecuteAsync(string argumentsJson)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        JsonElement root = doc.RootElement;

        if (!AiToolSchemaHelper.TryParsePlanId(root, out Guid planId))
        {
            return JsonSerializer.Serialize(new { success = false, error = "Invalid or missing planId" });
        }

        WorkoutPlan? plan = await planService.GetPlanAsync(planId);
        if (plan == null)
        {
            return JsonSerializer.Serialize(new { success = false, error = $"Plan with ID {planId} not found" });
        }

        if (root.TryGetProperty(NameProperty, out JsonElement nameProp) && !string.IsNullOrWhiteSpace(nameProp.GetString()))
        {
            plan.Name = nameProp.GetString()!;
        }

        if (root.TryGetProperty("exercises", out JsonElement exArray) && exArray.ValueKind == JsonValueKind.Array)
        {
            plan.Exercises = ParseUpdatedExercises(exArray, plan.Exercises);
        }

        await planService.SavePlanAsync(plan);
        return JsonSerializer.Serialize(new { success = true, message = $"Updated workout plan '{plan.Name}'." });
    }

    private static List<ExercisePlan> ParseUpdatedExercises(
        JsonElement exArray,
        IReadOnlyList<ExercisePlan> existingExercises) =>
        WorkoutPlanToolHelper.ParseExerciseList(exArray, existingExercises);
}

public sealed class DeleteWorkoutPlanTool(WorkoutPlanService planService) : IAiTool
{
    public string Name => "delete_workout_plan";
    public string Description => "Delete a workout plan by its ID.";

    public object ParametersSchema => AiToolSchemaHelper.PlanIdOnlySchema("GUID ID of the plan to delete");

    public async Task<string> ExecuteAsync(string argumentsJson)
    {
        if (!AiToolSchemaHelper.TryParsePlanId(argumentsJson, out Guid planId, out var planIdError))
        {
            return planIdError!;
        }

        WorkoutPlan? existing = await planService.GetPlanAsync(planId);
        if (existing is null)
        {
            return JsonSerializer.Serialize(new { success = false, error = $"Workout plan with ID {planId} not found." });
        }

        await planService.DeletePlanAsync(planId);
        return JsonSerializer.Serialize(new { success = true, message = $"Deleted workout plan '{existing.Name}' ({planId})." });
    }
}

internal static class WorkoutPlanToolHelper
{
    public static List<ExercisePlan> ParseExerciseList(
        JsonElement array,
        IReadOnlyList<ExercisePlan>? existingExercises = null)
    {
        var list = new List<ExercisePlan>();
        var order = 0;
        foreach (JsonElement exElem in array.EnumerateArray())
        {
            list.Add(ParseExerciseItem(exElem, order++, existingExercises));
        }

        return list;
    }

    public static ExercisePlan ParseExerciseItem(
        JsonElement exElem,
        int order,
        IReadOnlyList<ExercisePlan>? existingExercises = null)
    {
        var exName = exElem.TryGetProperty("name", out JsonElement nameProp)
            ? nameProp.GetString() ?? "Exercise"
            : "Exercise";
        Guid exId = exElem.TryGetProperty("id", out JsonElement idProp) && Guid.TryParse(idProp.GetString(), out Guid g)
            ? g
            : Guid.NewGuid();

        ExercisePlan? existing = FindExisting(exId, exName, existingExercises);
        ExerciseCatalogEntry? catalog = ExerciseCatalog.Find(exName);

        var targetSets = TryGetInt32(exElem, "targetSets", "sets", "setCount")
            ?? existing?.SetCount
            ?? 4;
        var targetReps = TryGetInt32(exElem, "targetReps", "reps", "defaultReps")
            ?? existing?.DefaultReps
            ?? catalog?.DefaultReps
            ?? 10;
        var targetWeight = TryGetDouble(exElem, "targetWeightKg", "weightKg", "defaultWeightKg")
            ?? existing?.DefaultWeightKg
            ?? catalog?.DefaultWeightKg;
        var restSeconds = TryGetInt32(exElem, "restTimerSeconds", "restIntervalSeconds", "rest")
            ?? existing?.RestIntervalSeconds
            ?? 60;
        var warmupSets = TryGetInt32(exElem, "warmupSetCount", "warmupSets")
            ?? existing?.WarmupSetCount
            ?? 0;

        var supersetGroupId = existing?.SupersetGroupId;
        if (exElem.TryGetProperty("supersetGroupId", out JsonElement sg))
        {
            var group = sg.GetString();
            supersetGroupId = string.IsNullOrWhiteSpace(group) ? null : group.Trim();
        }

        var logType = ParseLogType(exElem)
            ?? existing?.LogType
            ?? catalog?.LogType
            ?? ExerciseLogType.WeightAndReps;

        double? bodyweightPercent = null;
        if (logType == ExerciseLogType.BodyweightReps)
        {
            bodyweightPercent = exElem.TryGetProperty("bodyweightPercent", out JsonElement bp) && bp.TryGetDouble(out var bpVal)
                ? bpVal
                : existing?.BodyweightPercent ?? catalog?.BodyweightPercent;
        }

        return new ExercisePlan
        {
            Id = exId,
            Name = exName,
            SetCount = targetSets,
            WarmupSetCount = warmupSets,
            SupersetGroupId = supersetGroupId,
            DefaultReps = targetReps,
            DefaultWeightKg = targetWeight,
            BodyweightPercent = bodyweightPercent,
            RestIntervalSeconds = restSeconds,
            Order = order,
            LogType = logType
        };
    }

    private static int? TryGetInt32(JsonElement elem, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (elem.TryGetProperty(key, out JsonElement prop) && prop.TryGetInt32(out var val))
                return val;
        }
        return null;
    }

    private static double? TryGetDouble(JsonElement elem, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (elem.TryGetProperty(key, out JsonElement prop) && prop.TryGetDouble(out var val))
                return val;
        }
        return null;
    }

    private static ExercisePlan? FindExisting(
        Guid exId,
        string exName,
        IReadOnlyList<ExercisePlan>? existingExercises)
    {
        if (existingExercises == null || existingExercises.Count == 0)
            return null;

        // An explicit id is authoritative. Otherwise fall back to the name so a
        // regenerated exercise list keeps its superset and log settings.
        if (exId != Guid.Empty && existingExercises.FirstOrDefault(e => e.Id == exId) is { } byId)
            return byId;

        return existingExercises.FirstOrDefault(e => string.Equals(e.Name, exName, StringComparison.OrdinalIgnoreCase));
    }

    private static ExerciseLogType? ParseLogType(JsonElement exElem)
    {
        if (!exElem.TryGetProperty("logType", out JsonElement prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var numeric)
            && Enum.IsDefined(typeof(ExerciseLogType), numeric))
        {
            return (ExerciseLogType)numeric;
        }

        if (prop.ValueKind != JsonValueKind.String)
            return null;

        var text = prop.GetString();
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var normalized = text.Replace("_", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal);
        return normalized.ToLowerInvariant() switch
        {
            "weightandreps" or "weighted" or "weight" => ExerciseLogType.WeightAndReps,
            "bodyweightreps" or "bodyweight" => ExerciseLogType.BodyweightReps,
            "duration" or "time" or "timed" => ExerciseLogType.Duration,
            _ => null
        };
    }
}
