using Physiquinator.Core.Models;
using Physiquinator.Core.Serialization;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Physiquinator.Core.Services.Ai;

public sealed class AiAssistantService(
    IAppPreferences preferences,
    UserProfileService userProfileService,
    OpenAiCompatibleClient client,
    AiToolRegistry toolRegistry,
    TimeProvider? time = null)
{
    private const int MaxPersistedMessages = 50;
    private const int MaxApiHistoryMessages = 60;
    private const int StreamingNotifyIntervalMs = 50;

    private readonly List<AiChatMessage> _messages = RestoreHistory(preferences, userProfileService);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long _lastStreamNotifyTimestamp;

    // Persistent API history maintains the full message exchange (including tool call/response pairs)
    // across user turns so the provider never sees an assistant tool_calls message without matching tool responses.
    private List<AiChatMessage> _apiHistory = [];

    private CancellationTokenSource? _turnCts;
    private Task? _inFlightTurn;
    private int _conversationVersion;
    private ReadOnlyCollection<AiChatMessage>? _messagesView;

    public event Action? OnMessagesChanged;

    /// <summary>Name of the tool currently running or awaiting confirmation, if any.</summary>
    public string? ActiveToolName { get; private set; }

    /// <summary>Human-readable status of the in-flight tool execution, if any.</summary>
    public string? ActiveToolStatus { get; private set; }

    /// <summary>
    /// Live read-only view of <see cref="_messages"/>. Cached so screen reads
    /// during a stream do not allocate a new wrapper on every render.
    /// </summary>
    public IReadOnlyList<AiChatMessage> Messages => _messagesView ??= _messages.AsReadOnly();

    public void CancelCurrentTurn() => _turnCts?.Cancel();

    public AiProviderSettings GetSettings()
    {
        var providerStr = preferences.Get(PreferenceKeys.AiProvider, AiProviderType.OpenCodeGo.ToString());
        if (!Enum.TryParse<AiProviderType>(providerStr, true, out AiProviderType provider))
        {
            // Legacy "OpenCode" value already maps. Unknown strings fall back to recommended preset.
            provider = AiProviderType.OpenCodeGo;
        }

        var settings = new AiProviderSettings
        {
            Enabled = preferences.Get(PreferenceKeys.AiEnabled, true),
            Provider = provider,

            BaseUrl = preferences.Get(PreferenceKeys.AiBaseUrl, AiProviderSettings.DefaultOpenCodeGoEndpoint),
            ApiKey = preferences.Get(PreferenceKeys.AiApiKey, string.Empty),
            ModelName = preferences.Get(PreferenceKeys.AiModelName, AiProviderSettings.GetDefaultModel(provider)),
            CustomSystemPrompt = preferences.Get(PreferenceKeys.AiSystemPrompt, string.Empty)
        };

        // Migrate legacy stored values: strip /chat/completions suffix, fix retired endpoints or models.
        if (settings.BaseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            settings.BaseUrl = settings.BaseUrl[..^"/chat/completions".Length].TrimEnd('/');
        if (settings.BaseUrl.StartsWith("https://opencode.ai/zen/", StringComparison.OrdinalIgnoreCase))
            settings.BaseUrl = AiProviderSettings.GetDefaultBaseUrl(settings.Provider);
        if (string.IsNullOrWhiteSpace(settings.ModelName) || string.Equals(settings.ModelName, "deepseek-v4-flash", StringComparison.OrdinalIgnoreCase))
            settings.ModelName = settings.GetDefaultModel();
        return settings.Normalize();
    }

    public void SaveSettings(AiProviderSettings settings)
    {
        settings.Normalize();
        preferences.Set(PreferenceKeys.AiEnabled, settings.Enabled);
        preferences.Set(PreferenceKeys.AiProvider, settings.Provider.ToString());
        preferences.Set(PreferenceKeys.AiBaseUrl, settings.BaseUrl);
        preferences.Set(PreferenceKeys.AiApiKey, settings.ApiKey);
        preferences.Set(PreferenceKeys.AiModelName, settings.ModelName);
        preferences.Set(PreferenceKeys.AiSystemPrompt, settings.CustomSystemPrompt);
    }

    public Task<AiModelsFetchResult> FetchAvailableModelsResultAsync(CancellationToken cancellationToken = default)
    {
        AiProviderSettings settings = GetSettings();
        return client.FetchAvailableModelsResultAsync(settings, cancellationToken);
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        AiProviderSettings settings = GetSettings();
        if (!IsConfigured(settings))
        {
            return (false, "AI not configured. Enable the assistant and enter an API key in Settings.");
        }

        var testHistory = new List<AiChatMessage>
        {
            new()
            {
                Role = AiMessageRole.User,
                Content = "Reply with OK.",
                Timestamp = _time.GetLocalNow().LocalDateTime
            }
        };

        try
        {
            var contentBuilder = new StringBuilder();
            string? errorMessage = null;

            await foreach (StreamingChatChunk chunk in client.StreamChatCompletionAsync(
                settings,
                testHistory,
                toolsSchema: null,
                cancellationToken: cancellationToken,
                maxTokens: 16))
            {
                if (chunk.IsError)
                {
                    errorMessage = chunk.ErrorMessage;
                    break;
                }

                if (!string.IsNullOrEmpty(chunk.DeltaContent))
                {
                    contentBuilder.Append(chunk.DeltaContent);
                }
            }

            if (!string.IsNullOrEmpty(errorMessage))
            {
                return (false, errorMessage);
            }

            var content = contentBuilder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(content))
            {
                return (true, "Connected (no text returned).");
            }

            return (true, content);
        }
        catch (OperationCanceledException)
        {
            return (false, "Connection test was cancelled.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public void ClearHistory()
    {
        // A turn still streaming would keep appending to the list that was just
        // cleared and then persist its own partial output as chat history.
        _conversationVersion++;
        _turnCts?.Cancel();
        _messages.Clear();
        _apiHistory = [];
        ClearActiveToolStatus();
        preferences.Set(GetChatHistoryKey(), string.Empty);
        OnMessagesChanged?.Invoke();
    }

    /// <summary>
    /// Drops the in-memory conversation and reloads the saved history for the
    /// active profile. Called after a profile switch so the previous profile's
    /// messages and tool context do not carry over.
    /// </summary>
    public void ReloadForActiveProfile()
    {
        _conversationVersion++;
        _turnCts?.Cancel();
        _messages.Clear();
        _messages.AddRange(RestoreHistory(preferences, userProfileService));
        _apiHistory = [];
        ClearActiveToolStatus();
        OnMessagesChanged?.Invoke();
    }

    public Task SendUserMessageAsync(string userPrompt) =>
        SendUserMessageAsync(userPrompt, confirmToolAsync: null);

    public async Task SendUserMessageAsync(
        string userPrompt,
        Func<AiToolCallInfo, Task<bool>>? confirmToolAsync)
    {
        if (string.IsNullOrWhiteSpace(userPrompt)) return;

        if (_inFlightTurn is { IsCompleted: false } pendingTurn)
        {
            if (_turnCts is { } currentTurnCts)
            {
                await currentTurnCts.CancelAsync();
            }
            await pendingTurn;
        }

        _turnCts?.Dispose();
        var turnCts = new CancellationTokenSource();
        _turnCts = turnCts;
        var conversationVersion = _conversationVersion;

        Task turn = ExecuteUserTurnAsync(userPrompt, confirmToolAsync, turnCts.Token, conversationVersion);
        _inFlightTurn = turn;
        try
        {
            await turn;
        }
        finally
        {
            if (ReferenceEquals(_inFlightTurn, turn))
            {
                _inFlightTurn = null;
                if (ReferenceEquals(_turnCts, turnCts)) _turnCts = null;
            }
            turnCts.Dispose();
        }

        // Persist the visible conversation after the turn settles, including
        // cancelled turns, so a closed app does not lose the chat.
        if (conversationVersion == _conversationVersion)
            SaveHistory();
    }

    /// <summary>
    /// Persists the visible conversation (per active profile) so chat survives
    /// app restarts. In-progress thinking placeholders are skipped.
    /// </summary>
    private void SaveHistory()
    {
        var visible = _messages
            .Where(m => !m.IsThinking)
            .TakeLast(MaxPersistedMessages)
            .ToList();
        var json = JsonSerializer.Serialize(visible, PhysiquinatorJsonContext.Default.ListAiChatMessage);
        preferences.Set(GetChatHistoryKey(), json);
    }

    private string GetChatHistoryKey()
    {
        var suffix = ProfilePreferenceKeys.GetSuffix(userProfileService.GetActiveProfile().Id);
        return PreferenceKeys.AiChatHistory + suffix;
    }

    private static List<AiChatMessage> RestoreHistory(IAppPreferences preferences, UserProfileService userProfileService)
    {
        var suffix = ProfilePreferenceKeys.GetSuffix(userProfileService.GetActiveProfile().Id);
        var json = preferences.Get(PreferenceKeys.AiChatHistory + suffix, string.Empty);
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize(json, PhysiquinatorJsonContext.Default.ListAiChatMessage) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private async Task ExecuteUserTurnAsync(
        string userPrompt,
        Func<AiToolCallInfo, Task<bool>>? confirmToolAsync,
        CancellationToken cancellationToken,
        int conversationVersion)
    {
        AddUserMessage(userPrompt);
        AiChatMessage assistantMessage = AddInitialAssistantMessage();

        try
        {
            AiSafetyDecision safety = AiSafetyRouter.Evaluate(userPrompt);
            if (safety.IsBlocked)
            {
                assistantMessage.IsThinking = false;
                assistantMessage.Content = safety.BoundaryMessage ?? string.Empty;
                OnMessagesChanged?.Invoke();
                return;
            }

            AiProviderSettings settings = GetSettings();
            if (!IsConfigured(settings))
            {
                SetNotConfiguredError(assistantMessage);
                return;
            }

            // Re-initialise the persistent API history with the fresh system prompt + carry-over history
            _apiHistory = BuildApiMessageHistory(settings);
            var toolsSchema = toolRegistry.GetOpenAiToolsSchema();

            await ExecuteConversationLoopAsync(settings, toolsSchema, assistantMessage, confirmToolAsync, cancellationToken, conversationVersion);
        }
        catch (OperationCanceledException)
        {
            if (conversationVersion != _conversationVersion)
                return;

            assistantMessage.IsThinking = false;
            if (string.IsNullOrWhiteSpace(assistantMessage.Content))
                assistantMessage.Content = "Stopped. No changes were made.";
            OnMessagesChanged?.Invoke();
        }
    }

    public Task RegenerateLastResponseAsync() =>
        RegenerateLastResponseAsync(confirmToolAsync: null);

    public async Task RegenerateLastResponseAsync(Func<AiToolCallInfo, Task<bool>>? confirmToolAsync)
    {
        var lastAssistantIndex = _messages.FindLastIndex(m => m.Role == AiMessageRole.Assistant);
        if (lastAssistantIndex < 0 || _inFlightTurn is { IsCompleted: false })
            return;
        var lastUserIndex = _messages.FindLastIndex(lastAssistantIndex, m => m.Role == AiMessageRole.User);
        var prompt = lastUserIndex >= 0 ? _messages[lastUserIndex].Content : _messages[lastAssistantIndex].Content;
        if (lastUserIndex >= 0)
            _messages.RemoveRange(lastUserIndex, _messages.Count - lastUserIndex);
        else
            _messages.RemoveAt(lastAssistantIndex);
        _apiHistory = [];
        OnMessagesChanged?.Invoke();
        if (!string.IsNullOrWhiteSpace(prompt))
            await SendUserMessageAsync(prompt, confirmToolAsync);
    }


    private static bool IsConfigured(AiProviderSettings settings) =>
        settings.Enabled && (!string.IsNullOrWhiteSpace(settings.ApiKey) || settings.Provider == AiProviderType.OllamaLocal);

    private void AddUserMessage(string userPrompt)
    {
        _messages.Add(new AiChatMessage
        {
            Role = AiMessageRole.User,
            Content = userPrompt.Trim(),
            Timestamp = _time.GetLocalNow().LocalDateTime
        });
    }

    private AiChatMessage AddInitialAssistantMessage()
    {
        var msg = new AiChatMessage
        {
            Role = AiMessageRole.Assistant,
            IsThinking = true,
            Content = string.Empty,
            Timestamp = _time.GetLocalNow().LocalDateTime
        };
        _messages.Add(msg);
        OnMessagesChanged?.Invoke();
        return msg;
    }

    private void SetNotConfiguredError(AiChatMessage assistantMessage)
    {
        assistantMessage.IsThinking = false;
        assistantMessage.IsError = true;
        assistantMessage.Content = "AI assistant is not configured. Enable the assistant and enter an API key in Settings.";
        OnMessagesChanged?.Invoke();
    }

    private async Task ExecuteConversationLoopAsync(
        AiProviderSettings settings,
        object? toolsSchema,
        AiChatMessage currentAssistantMessage,
        Func<AiToolCallInfo, Task<bool>>? confirmToolAsync,
        CancellationToken cancellationToken,
        int conversationVersion)
    {
        const int maxToolLoops = 5;
        AiChatMessage assistantMsg = currentAssistantMessage;

        for (var loop = 0; loop < maxToolLoops; loop++)
        {
            (List<AiToolCallInfo>? executedToolCalls, var errorMessage) = await ConsumeResponseStreamAsync(settings, toolsSchema, assistantMsg, cancellationToken);
            if (conversationVersion != _conversationVersion)
                return;

            if (!string.IsNullOrEmpty(errorMessage))
            {
                SetStreamError(assistantMsg, errorMessage);
                return;
            }

            assistantMsg.IsThinking = false;
            OnMessagesChanged?.Invoke();

            if (executedToolCalls.Count == 0)
            {
                // No tool calls, so this is the final assistant response. Persist it to _apiHistory
                // so the next user turn has full context without re-referencing _messages.
                _apiHistory.Add(new AiChatMessage
                {
                    Role = AiMessageRole.Assistant,
                    Content = assistantMsg.Content,
                    ReasoningContent = assistantMsg.ReasoningContent,
                    Timestamp = assistantMsg.Timestamp
                });
                return;
            }

            assistantMsg.ToolCalls = executedToolCalls;
            OnMessagesChanged?.Invoke();

            await ProcessToolExecutionsAsync(
                assistantMsg.Content,
                assistantMsg.ReasoningContent,
                executedToolCalls,
                confirmToolAsync,
                cancellationToken,
                conversationVersion);
            if (conversationVersion != _conversationVersion)
                return;

            assistantMsg = AddInitialAssistantMessage();
        }

        if (conversationVersion == _conversationVersion)
            SetMaxLoopsReached(assistantMsg);
    }


    private async Task<(List<AiToolCallInfo> ToolCalls, string? ErrorMessage)> ConsumeResponseStreamAsync(
        AiProviderSettings settings,
        object? toolsSchema,
        AiChatMessage assistantMessage,
        CancellationToken cancellationToken)
    {
        var toolCallAccumulator = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();
        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        string? errorMessage = null;

        await foreach (StreamingChatChunk chunk in client.StreamChatCompletionAsync(settings, _apiHistory, toolsSchema, cancellationToken))
        {

            if (chunk.IsError)
            {
                errorMessage = chunk.ErrorMessage;
                break;
            }

            ProcessChunkDelta(chunk, assistantMessage, contentBuilder, reasoningBuilder);
            AccumulateToolCalls(chunk, toolCallAccumulator);
        }

        // Always write the final text to the message, even when the last
        // throttled notification was skipped.
        assistantMessage.Content = contentBuilder.ToString();
        assistantMessage.ReasoningContent = reasoningBuilder.ToString();

        var executedToolCalls = toolCallAccumulator.Values.Select(v => new AiToolCallInfo
        {
            Id = string.IsNullOrEmpty(v.Id) ? Guid.NewGuid().ToString("N") : v.Id,
            Name = v.Name,
            ArgumentsJson = v.Args.ToString()
        }).ToList();

        return (executedToolCalls, errorMessage);
    }

    private void ProcessChunkDelta(
        StreamingChatChunk chunk,
        AiChatMessage assistantMessage,
        StringBuilder contentBuilder,
        StringBuilder reasoningBuilder)
    {
        var updated = false;
        if (!string.IsNullOrEmpty(chunk.ReasoningContent))
        {
            reasoningBuilder.Append(chunk.ReasoningContent);
            updated = true;
        }

        if (!string.IsNullOrEmpty(chunk.DeltaContent))
        {
            if (assistantMessage.IsThinking)
            {
                assistantMessage.IsThinking = false;
            }
            contentBuilder.Append(chunk.DeltaContent);
            updated = true;
        }

        if (!updated || !ShouldNotifyStreaming())
            return;

        assistantMessage.ReasoningContent = reasoningBuilder.ToString();
        assistantMessage.Content = contentBuilder.ToString();
        OnMessagesChanged?.Invoke();
    }

    /// <summary>
    /// Caps UI updates to roughly 20 per second while tokens stream in. Each
    /// notification re-renders the chat and re-runs markdown for the active
    /// message, so per-token updates are wasteful on a long answer.
    /// </summary>
    private bool ShouldNotifyStreaming()
    {
        var now = Environment.TickCount64;
        if (now - _lastStreamNotifyTimestamp < StreamingNotifyIntervalMs)
            return false;

        _lastStreamNotifyTimestamp = now;
        return true;
    }

    private static void AccumulateToolCalls(
        StreamingChatChunk chunk,
        Dictionary<int, (string Id, string Name, StringBuilder Args)> accumulator)
    {
        if (chunk.ToolCalls.Count == 0) return;

        for (var i = 0; i < chunk.ToolCalls.Count; i++)
        {
            AiToolCallInfo tc = chunk.ToolCalls[i];
            if (!accumulator.TryGetValue(i, out (string Id, string Name, StringBuilder Args) acc))
            {
                acc = (tc.Id, tc.Name, new StringBuilder());
            }

            var newId = !string.IsNullOrEmpty(tc.Id) ? tc.Id : acc.Id;
            var newName = !string.IsNullOrEmpty(tc.Name) ? tc.Name : acc.Name;
            if (!string.IsNullOrEmpty(tc.ArgumentsJson))
            {
                acc.Args.Append(tc.ArgumentsJson);
            }

            accumulator[i] = (newId, newName, acc.Args);
        }
    }

    private void SetStreamError(AiChatMessage assistantMessage, string errorMessage)
    {
        assistantMessage.IsThinking = false;
        assistantMessage.IsError = true;
        assistantMessage.Content = $"Error: {errorMessage}";
        OnMessagesChanged?.Invoke();
    }

    private void SetMaxLoopsReached(AiChatMessage assistantMessage)
    {
        assistantMessage.IsThinking = false;
        assistantMessage.Content = "Reached maximum tool execution steps.";
        OnMessagesChanged?.Invoke();
    }

    private async Task ProcessToolExecutionsAsync(
        string assistantContent,
        string reasoningContent,
        List<AiToolCallInfo> toolCalls,
        Func<AiToolCallInfo, Task<bool>>? confirmToolAsync,
        CancellationToken cancellationToken,
        int conversationVersion)
    {
        var assistantMessage = new AiChatMessage
        {
            Role = AiMessageRole.Assistant,
            Content = assistantContent,
            ReasoningContent = reasoningContent,
            ToolCalls = toolCalls,
            Timestamp = _time.GetLocalNow().LocalDateTime
        };
        var toolResponseMessages = new List<AiChatMessage>(toolCalls.Count);

        foreach (AiToolCallInfo toolCall in toolCalls)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string toolResultJson;
            try
            {
                if (RequiresConfirmation(toolCall) && confirmToolAsync != null)
                {
                    SetActiveToolStatus(toolCall.Name, $"Waiting for confirmation: {FormatToolDisplayName(toolCall.Name)}…");
                    var approved = await confirmToolAsync(toolCall);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (approved)
                    {
                        SetActiveToolStatus(toolCall.Name, $"Running {FormatToolDisplayName(toolCall.Name)}…");
                        toolResultJson = await toolRegistry.ExecuteToolAsync(toolCall.Name, toolCall.ArgumentsJson);
                    }
                    else
                    {
                        toolResultJson = JsonSerializer.Serialize(new { success = false, cancelled = true, error = "User declined this action." });
                    }
                }
                else
                {
                    SetActiveToolStatus(toolCall.Name, $"Running {FormatToolDisplayName(toolCall.Name)}…");
                    toolResultJson = await toolRegistry.ExecuteToolAsync(toolCall.Name, toolCall.ArgumentsJson);
                }
            }
            finally
            {
                ClearActiveToolStatus();
            }

            toolResponseMessages.Add(new AiChatMessage
            {
                Role = AiMessageRole.Tool,
                ToolCallId = toolCall.Id,
                ToolName = toolCall.Name,
                Content = toolResultJson,
                Timestamp = _time.GetLocalNow().LocalDateTime
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (conversationVersion != _conversationVersion)
            return;

        _apiHistory.Add(assistantMessage);
        _apiHistory.AddRange(toolResponseMessages);
        TrimApiHistory(_apiHistory);
    }

    private void SetActiveToolStatus(string toolName, string status)
    {
        ActiveToolName = toolName;
        ActiveToolStatus = status;
        OnMessagesChanged?.Invoke();
    }

    private void ClearActiveToolStatus()
    {
        if (ActiveToolName is null && ActiveToolStatus is null)
            return;

        ActiveToolName = null;
        ActiveToolStatus = null;
        OnMessagesChanged?.Invoke();
    }

    private static bool RequiresConfirmation(AiToolCallInfo toolCall) =>
        AiToolRegistry.RequiresConfirmation(toolCall.Name, toolCall.ArgumentsJson);

    private static string FormatToolDisplayName(string toolName) => toolName switch
    {
        "get_workout_plans" => "Get workout plans",
        "create_workout_plan" => "Create workout plan",
        "update_workout_plan" => "Update workout plan",
        "delete_workout_plan" => "Delete workout plan",
        "log_bodyweight" or "log_bodyweight_entry" => "Log bodyweight",
        "delete_bodyweight_entry" => "Delete bodyweight entry",
        "get_workout_history_stats" => "Get workout stats",
        "get_bodyweight_history" => "Get bodyweight history",
        _ => string.Join(" ", toolName.Split('_', StringSplitOptions.RemoveEmptyEntries))
    };

    private static void TrimApiHistory(List<AiChatMessage> history)
    {
        if (history.Count <= MaxApiHistoryMessages)
            return;

        var firstNonSystem = history[0].Role == AiMessageRole.System ? 1 : 0;
        var startIndex = history.Count - MaxApiHistoryMessages;
        if (startIndex <= firstNonSystem)
            return;

        // Advance past any orphaned tool responses or assistant tool-call turns
        // so we never send a Tool message without its preceding Assistant ToolCalls.
        while (startIndex < history.Count)
        {
            AiChatMessage candidate = history[startIndex];
            if (candidate.Role == AiMessageRole.User)
                break;
            startIndex++;
        }

        var removeCount = startIndex - firstNonSystem;
        if (removeCount > 0 && startIndex < history.Count)
            history.RemoveRange(firstNonSystem, removeCount);
    }



    private string BuildSystemPrompt(AiProviderSettings settings)
    {
        UserProfile activeProfile = userProfileService.GetActiveProfile();
        var activeBw = activeProfile.BodyweightKg?.ToString("F1", CultureInfo.InvariantCulture) ?? "not logged";

        var systemPrompt = $"""
            You are Physiquinator AI, an intelligent fitness, workout, and bodyweight assistant inside the Physiquinator workout tracking application.
            Current Active User Profile: {activeProfile.Name}
            Current Active Bodyweight: {activeBw} kg
            Current System Time: {_time.GetLocalNow().LocalDateTime:F}

            Capabilities:
            - Analyze, modify, or create workout plans.
            - Record bodyweight logs.
            - Tweak app settings and theme.
            - Answer questions regarding personal records and history.

            Guidelines:
            - Be concise, clear, encouraging, and informative.
            - Format structured workout tables and data using GitHub Markdown syntax.
            """;

        if (!string.IsNullOrWhiteSpace(settings.CustomSystemPrompt))
        {
            systemPrompt += $"\n\nUser Custom Instructions:\n{settings.CustomSystemPrompt.Trim()}";
        }

        return systemPrompt;
    }

    private AiChatMessage BuildSystemMessage(AiProviderSettings settings) => new()
    {
        Role = AiMessageRole.System,
        Content = BuildSystemPrompt(settings)
    };

    private List<AiChatMessage> BuildApiMessageHistory(AiProviderSettings settings)
    {
        var systemMessage = BuildSystemMessage(settings);

        // If we already have a persistent API history, update the system message and append the latest user message.
        if (_apiHistory.Count > 0)
        {
            // Replace existing system message with fresh one (updated time, bodyweight, and other live values).
            var fresh = new List<AiChatMessage> { systemMessage };
            fresh.AddRange(_apiHistory.Where(m => m.Role != AiMessageRole.System));

            // Append the latest user message that was just added to _messages
            AiChatMessage? latestUser = _messages.LastOrDefault(m => m.Role == AiMessageRole.User);
            if (latestUser != null)
            {
                fresh.Add(new AiChatMessage
                {
                    Role = AiMessageRole.User,
                    Content = latestUser.Content,
                    Timestamp = latestUser.Timestamp
                });
            }

            TrimApiHistory(fresh);
            return fresh;
        }

        // First turn after startup or profile reload: build from visible messages without
        // orphaned ToolCalls metadata (tool result rows are not persisted in _messages).
        var apiMessages = new List<AiChatMessage> { systemMessage };
        foreach (AiChatMessage msg in _messages.Where(m => !m.IsThinking && !m.IsError))
        {
            apiMessages.Add(new AiChatMessage
            {
                Role = msg.Role,
                Content = msg.Content,
                ReasoningContent = msg.ReasoningContent,
                Timestamp = msg.Timestamp
            });
        }
        TrimApiHistory(apiMessages);
        return apiMessages;
    }
}

