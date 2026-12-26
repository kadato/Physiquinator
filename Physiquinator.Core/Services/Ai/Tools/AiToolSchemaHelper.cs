using System.Text.Json;

namespace Physiquinator.Core.Services.Ai.Tools;

internal static class AiToolSchemaHelper
{
    public static object EmptySchema() => new
    {
        type = "object",
        properties = new { },
        required = Array.Empty<string>()
    };

    private static readonly string[] PlanIdKeys = ["planId", "id", "plan_id", "planID"];

    public static string GetPlanIdString(JsonElement root)
    {
        foreach (var key in PlanIdKeys)
        {
            if (root.TryGetProperty(key, out JsonElement prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
        }

        return string.Empty;
    }

    public static bool TryParsePlanId(JsonElement root, out Guid planId)
    {
        foreach (var key in PlanIdKeys)
        {
            if (root.TryGetProperty(key, out JsonElement prop)
                && prop.ValueKind == JsonValueKind.String
                && Guid.TryParse(prop.GetString(), out planId)
                && planId != Guid.Empty)
            {
                return true;
            }
        }

        planId = Guid.Empty;
        return false;
    }

    public static bool TryParsePlanId(string json, out Guid planId, out string? errorJson, string errorMessage = "Invalid planId")
    {
        planId = Guid.Empty;
        errorJson = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!TryParsePlanId(root, out planId))
            {
                errorJson = JsonSerializer.Serialize(new { success = false, error = errorMessage });
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            errorJson = JsonSerializer.Serialize(new { success = false, error = errorMessage });
            return false;
        }
    }

    public static object PlanIdOnlySchema(string description) => new
    {
        type = "object",
        properties = new
        {
            planId = new { type = "string", description }
        },
        required = new[] { "planId" }
    };

    public static object ExerciseItemProperties(bool includeId)
    {
        if (includeId)
        {
            return new
            {
                id = new { type = "string", description = "Existing exercise GUID ID (optional, new GUID generated if omitted)" },
                name = new { type = "string", description = "Exercise name" },
                targetSets = new { type = "integer", description = "Number of sets" },
                targetReps = new { type = "integer", description = "Target reps, or target seconds for duration exercises" },
                targetWeightKg = new { type = "number", description = "Target weight in kg" },
                restTimerSeconds = new { type = "integer", description = "Rest timer seconds" },
                logType = new { type = "string", description = "weightAndReps, bodyweightReps, or duration (optional, inferred from the name when omitted)" },
                bodyweightPercent = new { type = "number", description = "Bodyweight share in percent for bodyweightReps exercises (optional)" },
                warmupSetCount = new { type = "integer", description = "Number of warm-up sets (optional)" },
                supersetGroupId = new { type = "string", description = "Superset group letter, or empty to clear (optional)" }
            };
        }

        return new
        {
            name = new { type = "string", description = "Exercise name (for example, 'Bench Press')" },
            targetSets = new { type = "integer", description = "Number of sets (for example, 3 or 4)" },
            targetReps = new { type = "integer", description = "Target reps per set, or seconds for duration exercises (for example, 8 or 45)" },
            targetWeightKg = new { type = "number", description = "Target weight in kg (optional, for example, 80.0)" },
            restTimerSeconds = new { type = "integer", description = "Rest timer seconds (optional, for example, 90)" },
            logType = new { type = "string", description = "weightAndReps (default), bodyweightReps, or duration (optional, inferred from the name when omitted)" },
            bodyweightPercent = new { type = "number", description = "Bodyweight share in percent for bodyweightReps exercises (optional, for example, 65)" },
            warmupSetCount = new { type = "integer", description = "Number of warm-up sets (optional)" },
            supersetGroupId = new { type = "string", description = "Superset group letter (optional, for example, 'A')" }
        };
    }
}
