using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Physiquinator.Core.Services.Ai;

public sealed partial class AiClipboardBridgeService(
    AiToolRegistry toolRegistry,
    UserProfileService userProfileService,
    WorkoutPlanService planService,
    WorkoutHistoryRepository historyRepo,
    TimeProvider? timeProvider = null,
    WorkoutScheduleService? scheduleService = null)
{
    private const string ToolLogBodyweight = "log_bodyweight";
    private const string ToolLogBodyweightEntry = "log_bodyweight_entry";

    private static readonly HashSet<string> ReadOnlyTools = new(
        [
            "get_workout_plans",
            "get_bodyweight_history",
            "get_workout_history_stats",
            "get_exercise_progression",
            "get_app_settings",
            "calculate_progressive_overload"
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private static readonly JsonDocumentOptions LenientJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    private static readonly JsonElement EmptyJsonObjectElement = CreateEmptyJsonObject();

    private static JsonElement CreateEmptyJsonObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public AiBridgeDraftState Draft { get; } = new();

    public static bool IsReadOnlyTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && ReadOnlyTools.Contains(toolName);

    public void ResetDraft()
    {
        Draft.Step = 1;
        Draft.GeneratedPrompt = string.Empty;
        Draft.PromptMetadata = null;
        Draft.ShowPromptPreview = false;
        Draft.PastedResponse = string.Empty;
        Draft.ProseMarkdown = string.Empty;
        Draft.HasInspected = false;
        Draft.HasApplied = false;
        Draft.ParsedActions = [];
        Draft.SelectedActionIndexes = [];
        Draft.EditedArgumentsByIndex = [];
        Draft.ExecutionResults = [];
    }

    public async Task<string> GeneratePromptAsync(string userGoal, AiBridgePromptOptions? options = null)
    {
        AiBridgePromptResult result = await GeneratePromptWithStatsAsync(userGoal, options);
        return result.Prompt;
    }

    public async Task<AiBridgePromptResult> GeneratePromptWithStatsAsync(string userGoal, AiBridgePromptOptions? options = null)
    {
        options ??= new AiBridgePromptOptions();
        UserProfile activeProfile = userProfileService.GetActiveProfile();
        var activeBw = activeProfile.BodyweightKg?.ToString("F1", CultureInfo.InvariantCulture) ?? "not logged";
        var now = _time.GetLocalNow().LocalDateTime;

        var sb = new StringBuilder();
        sb.AppendLine("You are Physiquinator AI, an expert fitness, strength training, and workout assistant.");
        sb.AppendLine("Analyze the user's request and training context, provide helpful advice, and generate structured actions if changes to the app are requested.");
        sb.AppendLine();
        sb.AppendLine("### Current User Profile:");
        sb.AppendLine($"- Profile Name: {activeProfile.Name}");
        sb.AppendLine($"- Current Bodyweight: {activeBw} kg");
        sb.AppendLine($"- Current Date/Time: {now:F}");
        await AppendScheduleContextAsync(sb, DateOnly.FromDateTime(now));
        sb.AppendLine();

        var planCount = 0;
        var bwCount = 0;
        var recentSessionCount = 0;
        var progressionCount = 0;

        if (options.IncludeWorkoutPlans)
        {
            planCount = await AppendWorkoutPlansContextAsync(sb);
        }

        if (options.IncludeRecentBodyweight)
        {
            bwCount = await AppendBodyweightHistoryContextAsync(sb);
        }

        if (options.IncludeHistoryStats)
        {
            recentSessionCount = await AppendTrainingHistoryStatsContextAsync(sb, options.HistoryRange);
        }

        if (options.IncludeExerciseProgression)
        {
            progressionCount = await AppendExerciseProgressionContextAsync(sb);
        }

        AppendToolsSchema(sb, options.IncludeReadOnlyTools);
        AppendResponseInstructions(sb);

        sb.AppendLine("### User Request:");
        sb.AppendLine(string.IsNullOrWhiteSpace(userGoal) ? "Please analyze my training and suggest improvements." : userGoal.Trim());

        return new AiBridgePromptResult
        {
            Prompt = sb.ToString(),
            PlanCount = planCount,
            BodyweightLogCount = bwCount,
            RecentSessionCount = recentSessionCount,
            ExerciseProgressionCount = progressionCount
        };
    }

    private async Task AppendScheduleContextAsync(StringBuilder sb, DateOnly today)
    {
        if (scheduleService == null) return;
        try
        {
            IReadOnlySet<DayOfWeek> days = await scheduleService.GetScheduleForDateAsync(today);
            var scheduleLabel = days.Count > 0
                ? string.Join(", ", days.OrderBy(d => d == DayOfWeek.Sunday ? 7 : (int)d))
                : "not configured";
            sb.AppendLine($"- Scheduled Training Days: {scheduleLabel}");
        }
        catch
        {
            // Non-critical context
        }
    }

    private async Task<int> AppendWorkoutPlansContextAsync(StringBuilder sb)
    {
        List<WorkoutPlan> plans = await planService.GetAllPlansAsync();
        sb.AppendLine("### Current Workout Plans:");
        if (plans.Count == 0)
        {
            sb.AppendLine("No workout plans found.");
            sb.AppendLine();
            return 0;
        }

        foreach (WorkoutPlan plan in plans)
        {
            sb.AppendLine($"- Plan \"{plan.Name}\" (ID: {plan.Id})");
            foreach (ExercisePlan ex in plan.Exercises.OrderBy(e => e.Order))
            {
                var weightStr = ex.DefaultWeightKg.HasValue ? $"{ex.DefaultWeightKg.Value:F1}kg" : "unspecified";
                var unitSuffix = ex.LogType == ExerciseLogType.Duration ? "sec" : "reps";
                var extras = new List<string>();
                if (ex.LogType != ExerciseLogType.WeightAndReps)
                    extras.Add(ex.LogType.ToString());
                if (ex.WarmupSetCount > 0)
                    extras.Add($"Warmup: {ex.WarmupSetCount}");
                if (!string.IsNullOrWhiteSpace(ex.SupersetGroupId))
                    extras.Add($"Superset: {ex.SupersetGroupId}");
                var extraStr = extras.Count > 0 ? $" [{string.Join(", ", extras)}]" : string.Empty;

                sb.AppendLine($"    * {ex.Name}: {ex.SetCount} sets x {ex.DefaultReps} {unitSuffix} @ {weightStr} (Rest: {ex.RestIntervalSeconds}s){extraStr}");
            }
        }
        sb.AppendLine();
        return plans.Count;
    }

    private async Task<int> AppendBodyweightHistoryContextAsync(StringBuilder sb)
    {
        IReadOnlyList<BodyweightLogEntity> logs = await historyRepo.GetBodyweightLogsAsync(7);
        if (logs.Count == 0) return 0;

        sb.AppendLine("### Recent Bodyweight History:");
        foreach (BodyweightLogEntity log in logs)
        {
            sb.AppendLine($"- {log.Date}: {log.BodyweightKg:F1} kg");
        }
        sb.AppendLine();
        return logs.Count;
    }

    private async Task<int> AppendTrainingHistoryStatsContextAsync(StringBuilder sb, AiBridgeHistoryRange range = AiBridgeHistoryRange.AllTime)
    {
        try
        {
            int totalSessions;
            IReadOnlyList<WorkoutSessionLogEntity> recent;
            var rangeLabel = "";
            if (range == AiBridgeHistoryRange.AllTime)
            {
                totalSessions = await historyRepo.GetSessionCountAsync();
                recent = await historyRepo.GetRecentSessionsAsync(5);
            }
            else
            {
                var days = (int)range;
                DateTime nowUtc = _time.GetUtcNow().UtcDateTime;
                DateTime cutoff = nowUtc.AddDays(-days);
                IReadOnlyDictionary<DateOnly, int> countsByDay = await historyRepo.GetSessionCountsByLocalDayAsync(cutoff, nowUtc.AddMinutes(1));
                totalSessions = countsByDay.Values.Sum();
                IReadOnlyList<WorkoutSessionLogEntity> fetched = await historyRepo.GetRecentSessionsAsync(100);
                recent = fetched.Where(s => s.StartedAtUtc >= cutoff).Take(10).ToList();
                rangeLabel = $" (last {days} days)";
            }

            sb.AppendLine("### Training History Summary:");
            sb.AppendLine($"- Total Workouts Completed: {totalSessions}{rangeLabel}");
            if (recent.Count > 0)
            {
                sb.AppendLine("- Recent Workouts:");
                foreach (WorkoutSessionLogEntity s in recent)
                {
                    var plan = string.IsNullOrWhiteSpace(s.PlanName) ? "Custom Workout" : s.PlanName;
                    var durationStr = s.EndedAtUtc.HasValue
                        ? $" ({Math.Round((s.EndedAtUtc.Value - s.StartedAtUtc).TotalMinutes):0}m)"
                        : " (in progress)";
                    sb.AppendLine($"    * {s.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}: {plan}{durationStr}");
                }
            }
            sb.AppendLine();
            return recent.Count;
        }
        catch
        {
            return 0;
        }
    }

    private async Task<int> AppendExerciseProgressionContextAsync(StringBuilder sb)
    {
        try
        {
            IReadOnlyList<string> exerciseNames = await historyRepo.GetExerciseNamesAsync(10);
            if (exerciseNames.Count == 0) return 0;

            var lines = new List<string>();
            var included = 0;
            foreach (var name in exerciseNames)
            {
                IReadOnlyList<ExerciseSessionProgressEntry> sessions = await historyRepo.GetExerciseSessionProgressAcrossPlansAsync(name);
                if (sessions.Count == 0) continue;

                included++;
                var latestThree = sessions
                    .OrderByDescending(s => s.StartedAtUtc)
                    .Take(3)
                    .Select(s =>
                    {
                        var dateStr = s.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        var weightStr = s.BestWeightKg.HasValue ? $"{s.BestWeightKg.Value:0.##}kg" : "BW";
                        return $"{dateStr}: {s.SetCount} sets, {s.TotalReps} reps, max {weightStr}, vol {s.TotalVolumeKg:0}kg";
                    });
                lines.Add($"- {name}: {string.Join(" | ", latestThree)}");
            }

            if (lines.Count == 0) return 0;

            sb.AppendLine("### Recent Exercise Progression (Last 3 Sessions Each):");
            foreach (var line in lines)
            {
                sb.AppendLine(line);
            }
            sb.AppendLine();
            return included;
        }
        catch
        {
            return 0;
        }
    }

    private void AppendToolsSchema(StringBuilder sb, bool includeReadOnlyTools)
    {
        sb.AppendLine("### Available App Action Schemas (IAiTool):");
        sb.AppendLine("You can perform operations in Physiquinator by emitting tool actions corresponding to these schemas:");
        var toolsList = toolRegistry.GetAllTools()
            .Where(t => includeReadOnlyTools || !IsReadOnlyTool(t.Name))
            .Select(t => new
            {
                tool = t.Name,
                description = t.Description,
                parameters = t.ParametersSchema
            });
        sb.AppendLine("```json");
        sb.AppendLine(JsonSerializer.Serialize(toolsList, IndentedJsonOptions));
        sb.AppendLine("```");
        sb.AppendLine();
    }

    private static void AppendResponseInstructions(StringBuilder sb)
    {
        sb.AppendLine("### Response Format Instructions:");
        sb.AppendLine("1. Write your detailed training recommendations, answers, or coaching guidance in standard markdown.");
        sb.AppendLine("2. The prompt above already includes every relevant workout plan and stat. Emit only tools that write data or take action. Do not emit read-only get_* tools.");
        sb.AppendLine("3. If you create plans, log data, or update settings, append one valid ```json code fence at the end of your response. Use strict JSON with no comments and no trailing commas. Use this format:");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"actions\": [");
        sb.AppendLine("    {");
        sb.AppendLine("      \"tool\": \"<tool_name>\",");
        sb.AppendLine("      \"arguments\": {}");
        sb.AppendLine("    }");
        sb.AppendLine("  ]");
        sb.AppendLine("}");
        sb.AppendLine("```");
        sb.AppendLine();
    }

    public IReadOnlyList<AiBridgeAction> ParseResponse(string responseText) =>
        ParseResponseWithMetadata(responseText).Actions;

    public AiBridgeParseResult ParseResponseWithMetadata(string responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return new AiBridgeParseResult();
        }

        ExtractedJsonMatch? extracted = ExtractBestJsonMatch(responseText);
        if (extracted is null || string.IsNullOrWhiteSpace(extracted.Json))
        {
            return new AiBridgeParseResult
            {
                ProseMarkdown = responseText.Trim(),
                HasJsonBlock = false
            };
        }

        var prose = BuildProseMarkdown(responseText, extracted);
        try
        {
            using var doc = JsonDocument.Parse(extracted.Json, LenientJsonOptions);
            List<AiBridgeActionDto> actionDtos = ExtractActionDtos(doc.RootElement);
            var actions = actionDtos.Select(BuildBridgeAction).ToList();
            return new AiBridgeParseResult
            {
                Actions = actions,
                ProseMarkdown = prose,
                ExtractedJson = extracted.Json,
                HasJsonBlock = true
            };
        }
        catch (JsonException ex)
        {
            return new AiBridgeParseResult
            {
                Actions =
                [
                    new AiBridgeAction
                    {
                        ToolName = "parsing_error",
                        ArgumentsJson = "{}",
                        IsValid = false,
                        ValidationError = $"JSON Parsing Failed: {ex.Message}",
                        HumanSummary = "Could not read that response as JSON."
                    }
                ],
                ProseMarkdown = prose,
                ExtractedJson = extracted.Json,
                HasJsonBlock = true
            };
        }
    }

    public string BuildRepairPrompt(string brokenResponse)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Your previous response could not be parsed into Physiquinator actions.");
        sb.AppendLine("Return only one valid ```json code block with this exact structure. Use strict JSON with no comments:");
        sb.AppendLine("```json");
        sb.AppendLine("{");
        sb.AppendLine("  \"actions\": [");
        sb.AppendLine("    { \"tool\": \"<tool_name>\", \"arguments\": { ... } }");
        sb.AppendLine("  ]");
        sb.AppendLine("}");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Available write tools: " + string.Join(", ", toolRegistry.GetAllTools().Where(t => !IsReadOnlyTool(t.Name)).Select(t => t.Name)));
        if (!string.IsNullOrWhiteSpace(brokenResponse))
        {
            var snippet = brokenResponse.Length > 1500 ? brokenResponse[..1500] + "..." : brokenResponse;
            sb.AppendLine();
            sb.AppendLine("Previous reply to fix:");
            sb.AppendLine(snippet);
        }
        return sb.ToString();
    }

    public static string BuildFollowUpPrompt(IEnumerable<AiBridgeActionExecutionResult> results)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Here are the execution results from Physiquinator:");
        sb.AppendLine("```json");
        var payload = results.Select(r => new
        {
            tool = r.ToolName,
            success = r.Success,
            message = r.Message,
            output = TryParseRawElement(r.RawJsonResult)
        });
        sb.AppendLine(JsonSerializer.Serialize(payload, IndentedJsonOptions));
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Based on these results, provide your updated advice and the next ```json { \"actions\": [...] } ``` block if changes are needed.");
        return sb.ToString();
    }

    private static JsonElement? TryParseRawElement(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson == "{}") return null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static List<AiBridgeActionDto> ExtractActionDtos(JsonElement root)
    {
        var actionDtos = new List<AiBridgeActionDto>();
        if (root.ValueKind == JsonValueKind.Object)
        {
            ExtractFromJsonObject(root, actionDtos);
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            ExtractFromJsonArray(root, actionDtos);
        }
        return actionDtos;
    }

    private static void ExtractFromJsonObject(JsonElement obj, List<AiBridgeActionDto> actionDtos)
    {
        if (obj.TryGetProperty("actions", out JsonElement actionsElem) && actionsElem.ValueKind == JsonValueKind.Array)
        {
            ExtractFromJsonArray(actionsElem, actionDtos);
        }
        else if ((obj.TryGetProperty("tool", out _) || obj.TryGetProperty("name", out _))
            && TryParseActionElement(obj, out AiBridgeActionDto? singleDto)
            && singleDto != null)
        {
            actionDtos.Add(singleDto);
        }
    }

    private static void ExtractFromJsonArray(JsonElement arr, List<AiBridgeActionDto> actionDtos)
    {
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (TryParseActionElement(item, out AiBridgeActionDto? dto) && dto != null)
            {
                actionDtos.Add(dto);
            }
        }
    }

    public async Task<List<AiBridgeActionExecutionResult>> ExecuteActionsAsync(IEnumerable<AiBridgeAction> actions)
    {
        var results = new List<AiBridgeActionExecutionResult>();
        foreach (AiBridgeAction action in actions)
        {
            results.Add(await ExecuteSingleActionAsync(action));
        }
        return results;
    }

    private async Task<AiBridgeActionExecutionResult> ExecuteSingleActionAsync(AiBridgeAction action)
    {
        if (!action.IsValid)
        {
            return new AiBridgeActionExecutionResult
            {
                ToolName = action.ToolName,
                Success = false,
                IsReadOnly = action.IsReadOnly,
                Message = action.ValidationError ?? "Invalid action.",
                RawJsonResult = "{}"
            };
        }

        try
        {
            var rawResult = await toolRegistry.ExecuteToolAsync(action.ToolName, action.ArgumentsJson);
            var (success, message) = ParseToolExecutionOutcome(rawResult);

            return new AiBridgeActionExecutionResult
            {
                ToolName = action.ToolName,
                Success = success,
                IsReadOnly = action.IsReadOnly,
                Message = message,
                RawJsonResult = rawResult
            };
        }
        catch (Exception ex)
        {
            return new AiBridgeActionExecutionResult
            {
                ToolName = action.ToolName,
                Success = false,
                IsReadOnly = action.IsReadOnly,
                Message = ex.Message,
                RawJsonResult = "{}"
            };
        }
    }

    private static (bool Success, string Message) ParseToolExecutionOutcome(string rawResult)
    {
        try
        {
            using var resDoc = JsonDocument.Parse(rawResult);
            JsonElement resRoot = resDoc.RootElement;
            if (resRoot.ValueKind != JsonValueKind.Object)
            {
                return (true, "Executed successfully.");
            }

            var success = !(resRoot.TryGetProperty("success", out JsonElement successProp) && successProp.ValueKind == JsonValueKind.False);
            var message = "Executed successfully.";

            if (resRoot.TryGetProperty("error", out JsonElement errorProp))
            {
                message = errorProp.GetString() ?? message;
            }
            else if (resRoot.TryGetProperty("message", out JsonElement msgProp))
            {
                message = msgProp.GetString() ?? message;
            }

            return (success, message);
        }
        catch
        {
            return (true, "Executed successfully.");
        }
    }

    private static bool TryParseActionElement(JsonElement elem, out AiBridgeActionDto? dto)
    {
        dto = null;
        if (elem.ValueKind != JsonValueKind.Object) return false;

        string? toolName = null;
        if (elem.TryGetProperty("tool", out JsonElement toolProp) && toolProp.ValueKind == JsonValueKind.String)
        {
            toolName = toolProp.GetString();
        }
        else if (elem.TryGetProperty("name", out JsonElement nameProp) && nameProp.ValueKind == JsonValueKind.String)
        {
            toolName = nameProp.GetString();
        }

        if (string.IsNullOrWhiteSpace(toolName)) return false;

        JsonElement args = default;
        if (elem.TryGetProperty("arguments", out JsonElement argsProp))
        {
            args = argsProp;
        }
        else if (elem.TryGetProperty("parameters", out JsonElement paramsProp))
        {
            args = paramsProp;
        }

        dto = new AiBridgeActionDto
        {
            Tool = toolName,
            Arguments = args.ValueKind != JsonValueKind.Undefined ? args : EmptyJsonObjectElement
        };
        return true;
    }

    public AiBridgeAction BuildActionFromArguments(string toolName, string argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson, LenientJsonOptions);
            return BuildBridgeAction(new AiBridgeActionDto
            {
                Tool = toolName,
                Arguments = doc.RootElement.Clone()
            });
        }
        catch (JsonException ex)
        {
            return new AiBridgeAction
            {
                ToolName = toolName,
                ArgumentsJson = argumentsJson,
                IsValid = false,
                IsDestructive = AiToolRegistry.IsDestructiveTool(toolName),
                IsReadOnly = IsReadOnlyTool(toolName),
                ValidationError = $"Invalid JSON arguments: {ex.Message}",
                HumanSummary = toolName
            };
        }
    }

    private AiBridgeAction BuildBridgeAction(AiBridgeActionDto dto)
    {
        var resolvedToolName = ResolveToolAlias(dto.Tool);
        var toolFound = toolRegistry.TryGetTool(resolvedToolName, out IAiTool? tool);
        var argsJson = dto.Arguments.ValueKind != JsonValueKind.Undefined ? dto.Arguments.GetRawText() : "{}";
        var isDestructive = AiToolRegistry.IsDestructiveTool(resolvedToolName);
        var isReadOnly = IsReadOnlyTool(resolvedToolName);

        if (!toolFound || tool == null)
        {
            return new AiBridgeAction
            {
                ToolName = dto.Tool,
                ArgumentsJson = argsJson,
                IsValid = false,
                ValidationError = $"Tool '{dto.Tool}' is not recognized by Physiquinator.",
                HumanSummary = $"Unknown tool: {dto.Tool}",
                IsDestructive = isDestructive,
                IsReadOnly = isReadOnly
            };
        }

        var humanSummary = GenerateHumanSummary(resolvedToolName, dto.Arguments);
        var validationError = ValidateToolArguments(resolvedToolName, dto.Arguments);

        return new AiBridgeAction
        {
            ToolName = resolvedToolName,
            ArgumentsJson = argsJson,
            Description = tool.Description,
            IsValid = validationError is null,
            ValidationError = validationError,
            IsDestructive = isDestructive,
            IsReadOnly = isReadOnly,
            HumanSummary = humanSummary
        };
    }

    private static string? ValidateToolArguments(string toolName, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            return "Action arguments must be a JSON object.";

        return toolName.ToLowerInvariant() switch
        {
            "create_workout_plan" => ValidateCreatePlanArgs(args),
            "update_workout_plan" => ValidatePlanIdArg(args),
            "delete_workout_plan" or "generate_deload_plan" => ValidatePlanIdArg(args),
            ToolLogBodyweightEntry => ValidateLogBodyweightArgs(args),
            "delete_bodyweight_entry" => ValidateDateArg(args),
            "change_app_theme" => ValidateThemeArg(args),
            "update_workout_schedule" => ValidateScheduleArg(args),
            "update_rest_timer_settings" => ValidateRestTimerArgs(args),
            _ => null
        };
    }

    private static string? ValidateCreatePlanArgs(JsonElement args)
    {
        if (!args.TryGetProperty("name", out JsonElement nameProp) || nameProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(nameProp.GetString()))
            return "Missing required workout plan 'name'.";

        if (args.TryGetProperty("exercises", out JsonElement exProp) && exProp.ValueKind != JsonValueKind.Array)
            return "'exercises' must be an array.";

        return null;
    }

    private static string? ValidatePlanIdArg(JsonElement args)
    {
        string[] keys = ["planId", "id", "plan_id", "planID"];
        foreach (var key in keys)
        {
            if (args.TryGetProperty(key, out JsonElement prop)
                && prop.ValueKind == JsonValueKind.String
                && Guid.TryParse(prop.GetString(), out Guid guid)
                && guid != Guid.Empty)
            {
                return null;
            }
        }
        return "Missing or invalid GUID 'planId'.";
    }

    private static string? ValidateLogBodyweightArgs(JsonElement args)
    {
        if ((!args.TryGetProperty("bodyweightKg", out JsonElement bwProp) && !args.TryGetProperty("weightKg", out bwProp))
            || !bwProp.TryGetDouble(out var bwKg)
            || double.IsNaN(bwKg)
            || double.IsInfinity(bwKg)
            || bwKg <= 0
            || bwKg > 500)
        {
            return "Missing or invalid numeric 'bodyweightKg'. Expected a value greater than 0 and at most 500.";
        }

        if (args.TryGetProperty("date", out JsonElement dateProp)
            && dateProp.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(dateProp.GetString())
            && !DateOnly.TryParseExact(dateProp.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return "Invalid 'date' format. Expected 'yyyy-MM-dd'.";
        }

        return null;
    }

    private static string? ValidateDateArg(JsonElement args)
    {
        if (!args.TryGetProperty("date", out JsonElement dateProp)
            || dateProp.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(dateProp.GetString())
            || !DateOnly.TryParseExact(dateProp.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return "Missing or invalid 'date'. Expected 'yyyy-MM-dd'.";
        }
        return null;
    }

    private static string? ValidateThemeArg(JsonElement args)
    {
        if (!args.TryGetProperty("theme", out JsonElement themeProp) || themeProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(themeProp.GetString()))
            return "Missing required 'theme' parameter.";

        var theme = themeProp.GetString()!.Trim().ToLowerInvariant();
        return ThemePreference.IsValidPreference(theme)
            ? null
            : $"Unknown theme '{theme}'.";
    }

    private static string? ValidateScheduleArg(JsonElement args)
    {
        if (!args.TryGetProperty("days", out JsonElement daysProp) || daysProp.ValueKind != JsonValueKind.Array)
            return "Missing required 'days' array.";

        foreach (JsonElement dayElem in daysProp.EnumerateArray())
        {
            if (dayElem.ValueKind != JsonValueKind.String || !Enum.TryParse<DayOfWeek>(dayElem.GetString(), true, out _))
                return $"Invalid weekday value '{dayElem.GetRawText()}'.";
        }
        return null;
    }

    private static string? ValidateRestTimerArgs(JsonElement args)
    {
        if (args.TryGetProperty("addTimeSeconds", out JsonElement secProp)
            && secProp.TryGetInt32(out var secVal)
            && (secVal < 5 || secVal > 300))
        {
            return "'addTimeSeconds' must be between 5 and 300.";
        }
        return null;
    }

    private string ResolveToolAlias(string toolName)
    {
        if (toolRegistry.TryGetTool(toolName, out _)) return toolName;

        return toolName.ToLowerInvariant() switch
        {
            ToolLogBodyweight => toolRegistry.TryGetTool(ToolLogBodyweightEntry, out _) ? ToolLogBodyweightEntry : toolName,
            ToolLogBodyweightEntry => toolRegistry.TryGetTool(ToolLogBodyweight, out _) ? ToolLogBodyweight : toolName,
            "get_bodyweight" => toolRegistry.TryGetTool("get_bodyweight_history", out _) ? "get_bodyweight_history" : toolName,
            "get_stats" => toolRegistry.TryGetTool("get_workout_history_stats", out _) ? "get_workout_history_stats" : toolName,
            "update_schedule" => toolRegistry.TryGetTool("update_workout_schedule", out _) ? "update_workout_schedule" : toolName,
            _ => toolName
        };
    }

    private static string GenerateHumanSummary(string toolName, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return toolName;

        return toolName.ToLowerInvariant() switch
        {
            "create_workout_plan" => FormatCreatePlanSummary(args),
            "update_workout_plan" => FormatUpdatePlanSummary(args),
            "delete_workout_plan" => $"Delete workout plan (ID: {GetPlanIdString(args)})",
            ToolLogBodyweight or ToolLogBodyweightEntry => FormatLogBodyweightSummary(args),
            "delete_bodyweight_entry" => FormatDeleteBodyweightSummary(args),
            "change_app_theme" => $"Change app theme to {GetPropertyString(args, "theme")}",
            "update_rest_timer_settings" => "Update rest timer sound and vibration settings",
            "update_workout_schedule" => FormatScheduleSummary(args),
            "generate_deload_plan" => $"Generate deload plan (from ID: {GetPlanIdString(args)})",
            "calculate_progressive_overload" => "Calculate progressive overload recommendations",
            "get_workout_plans" => "Read current workout plans",
            "get_bodyweight_history" => "Read bodyweight log history",
            "get_workout_history_stats" => "Read workout history summary",
            "get_exercise_progression" => $"Read progression for {GetPropertyString(args, "exerciseName")}",
            "get_app_settings" => "Read current app settings",
            _ => toolName
        };
    }

    private static string GetPropertyString(JsonElement args, string propertyName) =>
        args.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? "" : "";

    private static string GetPlanIdString(JsonElement args)
    {
        string[] keys = ["planId", "id", "plan_id", "planID"];
        foreach (var key in keys)
        {
            var val = GetPropertyString(args, key);
            if (!string.IsNullOrWhiteSpace(val)) return val;
        }
        return "";
    }

    private static string FormatCreatePlanSummary(JsonElement args)
    {
        var planName = args.TryGetProperty("name", out JsonElement pName) && pName.ValueKind == JsonValueKind.String ? pName.GetString() : "New Plan";
        var exCount = args.TryGetProperty("exercises", out JsonElement exs) && exs.ValueKind == JsonValueKind.Array ? exs.GetArrayLength() : 0;
        return $"Create workout plan \"{planName}\" ({exCount} exercises)";
    }

    private static string FormatUpdatePlanSummary(JsonElement args)
    {
        var uName = args.TryGetProperty("name", out JsonElement upName) && upName.ValueKind == JsonValueKind.String ? upName.GetString() : "Plan";
        var id = GetPlanIdString(args);
        return $"Update workout plan \"{uName}\" (ID: {id})";
    }

    private static string FormatLogBodyweightSummary(JsonElement args)
    {
        var bw = args.TryGetProperty("bodyweightKg", out JsonElement bwProp) || args.TryGetProperty("weightKg", out bwProp) ? bwProp.GetRawText() : "?";
        var date = args.TryGetProperty("date", out JsonElement dtProp) && dtProp.ValueKind == JsonValueKind.String ? dtProp.GetString() : "Today";
        return $"Log bodyweight {bw} kg for {date}";
    }

    private static string FormatDeleteBodyweightSummary(JsonElement args)
    {
        var date = GetPropertyString(args, "date");
        if (string.IsNullOrWhiteSpace(date))
            date = GetPropertyString(args, "id");
        return string.IsNullOrWhiteSpace(date)
            ? "Delete bodyweight entry"
            : $"Delete bodyweight entry for {date}";
    }

    private static string FormatScheduleSummary(JsonElement args)
    {
        if (args.TryGetProperty("days", out JsonElement daysProp) && daysProp.ValueKind == JsonValueKind.Array)
        {
            var days = daysProp.EnumerateArray()
                .Where(d => d.ValueKind == JsonValueKind.String)
                .Select(d => d.GetString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            if (days.Count > 0)
                return $"Set workout schedule: {string.Join(", ", days)}";
        }
        return "Update weekly workout schedule";
    }

    private sealed record ExtractedJsonMatch(string Json, int StartIndex, int Length);

    private static ExtractedJsonMatch? ExtractBestJsonMatch(string responseText)
    {
        // Prefer the last ```json fence that parses cleanly. If no fence parses
        // cleanly, return the last fence so the caller surfaces a clear JSON parse error.
        MatchCollection jsonMatches = JsonFenceRegex().Matches(responseText);
        if (jsonMatches.Count > 0)
        {
            for (var i = jsonMatches.Count - 1; i >= 0; i--)
            {
                Match m = jsonMatches[i];
                var candidate = m.Groups[1].Value.Trim();
                if (LooksLikeValidActionJson(candidate))
                {
                    return new ExtractedJsonMatch(candidate, m.Index, m.Length);
                }
            }

            Match lastJsonMatch = jsonMatches[^1];
            return new ExtractedJsonMatch(lastJsonMatch.Groups[1].Value.Trim(), lastJsonMatch.Index, lastJsonMatch.Length);
        }

        // Next check generic ``` ... ``` fences from last to first.
        MatchCollection genericMatches = GenericCodeFenceRegex().Matches(responseText);
        for (var i = genericMatches.Count - 1; i >= 0; i--)
        {
            Match m = genericMatches[i];
            var content = m.Groups[1].Value.Trim();
            if (content.StartsWith('{') || content.StartsWith('['))
            {
                return new ExtractedJsonMatch(content, m.Index, m.Length);
            }
        }

        // Top-level raw JSON object or array
        var trimmed = responseText.Trim();
        if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) || (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            return new ExtractedJsonMatch(trimmed, 0, responseText.Length);
        }

        // Outermost JSON object containing "actions"
        var actionsIdx = responseText.LastIndexOf("\"actions\"", StringComparison.OrdinalIgnoreCase);
        if (actionsIdx >= 0)
        {
            var openBrace = responseText.LastIndexOf('{', actionsIdx);
            var closeBrace = responseText.LastIndexOf('}');
            if (openBrace >= 0 && closeBrace > openBrace)
            {
                var len = closeBrace - openBrace + 1;
                return new ExtractedJsonMatch(responseText.Substring(openBrace, len), openBrace, len);
            }
        }

        return null;
    }

    private static bool LooksLikeValidActionJson(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        try
        {
            using var doc = JsonDocument.Parse(candidate, LenientJsonOptions);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                return root.TryGetProperty("actions", out _)
                    || root.TryGetProperty("tool", out _)
                    || root.TryGetProperty("name", out _);
            }
            return root.ValueKind == JsonValueKind.Array;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildProseMarkdown(string responseText, ExtractedJsonMatch match)
    {
        if (match.StartIndex == 0 && match.Length == responseText.Length)
            return string.Empty;

        var before = responseText[..match.StartIndex].TrimEnd();
        var afterStart = match.StartIndex + match.Length;
        var after = afterStart < responseText.Length ? responseText[afterStart..].TrimStart() : string.Empty;

        if (string.IsNullOrEmpty(before)) return after;
        if (string.IsNullOrEmpty(after)) return before;
        return $"{before}\n\n{after}";
    }

    [GeneratedRegex(@"```json\s*([\s\S]*?)\s*```", RegexOptions.IgnoreCase)]
    private static partial Regex JsonFenceRegex();

    [GeneratedRegex(@"```\s*([\s\S]*?)\s*```")]
    private static partial Regex GenericCodeFenceRegex();
}
