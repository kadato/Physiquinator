using System.Text.Json;
using System.Text.Json.Serialization;

namespace Physiquinator.Core.Models;

public enum AiBridgeHistoryRange
{
    AllTime = 0,
    Last30Days = 30,
    Last90Days = 90
}

public sealed class AiBridgePromptOptions
{
    public bool IncludeWorkoutPlans { get; set; } = true;
    public bool IncludeRecentBodyweight { get; set; } = true;
    public bool IncludeHistoryStats { get; set; } = true;
    public bool IncludeExerciseProgression { get; set; } = false;
    public bool IncludeReadOnlyTools { get; set; } = false;
    public AiBridgeHistoryRange HistoryRange { get; set; } = AiBridgeHistoryRange.AllTime;
}

public sealed class AiBridgePromptResult
{
    public string Prompt { get; init; } = string.Empty;
    public int PlanCount { get; init; }
    public int BodyweightLogCount { get; init; }
    public int RecentSessionCount { get; init; }
    public int ExerciseProgressionCount { get; init; }
    public int CharacterCount => Prompt.Length;
    public int EstimatedTokens => string.IsNullOrEmpty(Prompt) ? 0 : Math.Max(1, (Prompt.Length + 3) / 4);
}

public sealed class AiBridgeActionDto
{
    [JsonPropertyName("tool")]
    public string Tool { get; set; } = string.Empty;

    [JsonPropertyName("arguments")]
    public JsonElement Arguments { get; set; }
}

public sealed class AiBridgePayloadDto
{
    [JsonPropertyName("actions")]
    public List<AiBridgeActionDto> Actions { get; set; } = [];
}

public sealed class AiBridgeAction
{
    public string ToolName { get; init; } = string.Empty;
    public string ArgumentsJson { get; init; } = "{}";
    public string Description { get; init; } = string.Empty;
    public bool IsDestructive { get; init; }
    public bool IsReadOnly { get; init; }
    public bool IsValid { get; init; } = true;
    public string? ValidationError { get; init; }
    public string HumanSummary { get; init; } = string.Empty;
}

public sealed class AiBridgeParseResult
{
    public IReadOnlyList<AiBridgeAction> Actions { get; init; } = [];
    public string ProseMarkdown { get; init; } = string.Empty;
    public string ExtractedJson { get; init; } = string.Empty;
    public bool HasJsonBlock { get; init; }
}

public sealed class AiBridgeActionExecutionResult
{
    public string ToolName { get; init; } = string.Empty;
    public bool Success { get; init; }
    public bool IsReadOnly { get; init; }
    public string Message { get; init; } = string.Empty;
    public string RawJsonResult { get; init; } = string.Empty;
}

public sealed class AiBridgeDraftState
{
    public int ActiveTab { get; set; }
    public int Step { get; set; } = 1;
    public string PromptGoal { get; set; } = string.Empty;
    public bool IncludeWorkoutPlans { get; set; } = true;
    public bool IncludeRecentBodyweight { get; set; } = true;
    public bool IncludeHistoryStats { get; set; } = true;
    public bool IncludeExerciseProgression { get; set; }
    public AiBridgeHistoryRange HistoryRange { get; set; } = AiBridgeHistoryRange.AllTime;
    public string GeneratedPrompt { get; set; } = string.Empty;
    public AiBridgePromptResult? PromptMetadata { get; set; }
    public bool ShowPromptPreview { get; set; }
    public string PastedResponse { get; set; } = string.Empty;
    public string ProseMarkdown { get; set; } = string.Empty;
    public bool HasInspected { get; set; }
    public bool HasApplied { get; set; }
    public List<AiBridgeAction> ParsedActions { get; set; } = [];
    public HashSet<int> SelectedActionIndexes { get; set; } = [];
    public Dictionary<int, string> EditedArgumentsByIndex { get; set; } = [];
    public List<AiBridgeActionExecutionResult> ExecutionResults { get; set; } = [];
}
