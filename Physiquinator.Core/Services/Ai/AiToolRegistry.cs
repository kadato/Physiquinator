using System.Text.Json;

namespace Physiquinator.Core.Services.Ai;

public sealed class AiToolRegistry(IEnumerable<IAiTool> tools)
{
    private static readonly HashSet<string> DestructiveTools = new(
        ["delete_workout_plan", "delete_bodyweight_entry"],
        StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, IAiTool> _toolsByName = tools.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

    public static bool IsDestructiveTool(string toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && DestructiveTools.Contains(toolName);

    /// <summary>
    /// Returns true when invoking <paramref name="toolName"/> deletes data or overwrites an existing plan's exercise list.
    /// </summary>
    public static bool RequiresConfirmation(string toolName, string? argumentsJson)
    {
        if (IsDestructiveTool(toolName))
            return true;

        if (!string.Equals(toolName, "update_workout_plan", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(argumentsJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            return doc.RootElement.TryGetProperty("exercises", out JsonElement exercises)
                && exercises.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public IEnumerable<IAiTool> GetAllTools() => _toolsByName.Values;

    public bool TryGetTool(string name, out IAiTool? tool) => _toolsByName.TryGetValue(name, out tool);

    public object GetOpenAiToolsSchema()
    {
        return _toolsByName.Values.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = t.ParametersSchema
            }
        }).ToList();
    }

    public async Task<string> ExecuteToolAsync(string name, string argumentsJson)
    {
        if (_toolsByName.TryGetValue(name, out IAiTool? tool))
        {
            try
            {
                return await tool.ExecuteAsync(argumentsJson);
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new { success = false, error = ex.Message });
            }
        }

        return JsonSerializer.Serialize(new { success = false, error = $"Tool '{name}' not found." });
    }
}
