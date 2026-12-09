using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Core.Services.Ai;
using Physiquinator.Tests.TestDoubles;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Physiquinator.Tests.Services;

public class AiAssistantServiceTests
{
    private static AiAssistantService CreateAssistant(
        IAppPreferences prefs,
        UserProfileService profileService,
        TimeProvider time)
    {
        var client = new OpenAiCompatibleClient(new HttpClient());
        var registry = new AiToolRegistry([]);
        return new AiAssistantService(prefs, profileService, client, registry, time);
    }

    private static UserProfileService CreateProfileService(IAppPreferences prefs, string dbPath)
    {
        var db = new Physiquinator.Core.Data.AppDatabase(dbPath);
        return new UserProfileService(
            db,
            new WorkoutSessionService(TimeProvider.System),
            prefs,
            new FixedPathDatabasePathProvider(dbPath),
            TimeProvider.System);
    }

    private sealed class FixedPathDatabasePathProvider(string path) : IDatabasePathProvider
    {
        public string GetDatabasePath(Guid profileId) => path;
    }

    [Fact]
    public async Task Unconfigured_assistant_reports_error_and_persists_conversation()
    {
        var prefs = new InMemoryPreferences();
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator_ai_svc_test_{Guid.NewGuid():N}.db");
        var profileService = CreateProfileService(prefs, dbPath);
        var assistant = CreateAssistant(prefs, profileService, TimeProvider.System);

        prefs.Set(PreferenceKeys.AiEnabled, true);
        prefs.Set(PreferenceKeys.AiApiKey, string.Empty);

        await assistant.SendUserMessageAsync("Hello");

        var messages = assistant.Messages.ToList();
        Assert.Equal(2, messages.Count);
        Assert.Equal(AiMessageRole.User, messages[0].Role);
        Assert.True(messages[1].IsError);

        // The conversation is persisted under the active profile's key.
        var stored = prefs.Get(PreferenceKeys.AiChatHistory, string.Empty);
        Assert.False(string.IsNullOrWhiteSpace(stored));

        // A fresh instance restores the same conversation.
        var restored = CreateAssistant(prefs, profileService, TimeProvider.System);
        Assert.Equal(2, restored.Messages.Count);
        Assert.Equal("Hello", restored.Messages[0].Content);
    }

    [Fact]
    public async Task ClearHistory_removes_persisted_conversation()
    {
        var prefs = new InMemoryPreferences();
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator_ai_svc_test_{Guid.NewGuid():N}.db");
        var profileService = CreateProfileService(prefs, dbPath);
        var assistant = CreateAssistant(prefs, profileService, TimeProvider.System);

        prefs.Set(PreferenceKeys.AiEnabled, true);
        prefs.Set(PreferenceKeys.AiApiKey, string.Empty);
        await assistant.SendUserMessageAsync("Hello");

        assistant.ClearHistory();

        Assert.Empty(assistant.Messages);
        Assert.Equal(string.Empty, prefs.Get(PreferenceKeys.AiChatHistory, "sentinel"));
    }

    [Fact]
    public async Task Chat_history_is_isolated_per_profile()
    {
        var prefs = new InMemoryPreferences();
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator_ai_svc_test_{Guid.NewGuid():N}.db");
        var profileService = CreateProfileService(prefs, dbPath);
        var assistant = CreateAssistant(prefs, profileService, TimeProvider.System);

        prefs.Set(PreferenceKeys.AiEnabled, true);
        prefs.Set(PreferenceKeys.AiApiKey, string.Empty);
        await assistant.SendUserMessageAsync("Message for demo profile");

        // Create a second profile and switch to it. Its history starts empty.
        profileService.CreateProfile("Second");
        var secondProfileId = profileService.GetProfiles().First(p => p.Name == "Second").Id;
        await profileService.SwitchProfileAsync(secondProfileId);

        assistant.ReloadForActiveProfile();
        Assert.Empty(assistant.Messages);

        var secondAssistant = CreateAssistant(prefs, profileService, TimeProvider.System);
        Assert.Empty(secondAssistant.Messages);
    }

    [Fact]
    public async Task Destructive_tool_is_skipped_when_confirmation_declines_and_runs_when_approved()
    {
        var prefs = new InMemoryPreferences();
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator_ai_svc_test_{Guid.NewGuid():N}.db");
        UserProfileService profileService = CreateProfileService(prefs, dbPath);
        prefs.Set(PreferenceKeys.AiEnabled, true);
        prefs.Set(PreferenceKeys.AiApiKey, "test-key");

        var toolExecuted = false;
        var stubTool = new StubDestructiveTool(() => toolExecuted = true);
        var callCount = 0;
        var client = new OpenAiCompatibleClient(new HttpClient(new StubHandler(_ =>
        {
            callCount++;
            if (callCount == 1)
            {
                const string sseTool = """
                    data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_del","function":{"name":"delete_workout_plan","arguments":"{\"planId\":\"00000000-0000-0000-0000-000000000001\"}"}}]}}]}

                    data: [DONE]
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sseTool)))
                };
            }

            const string sseDone = """
                data: {"choices":[{"delta":{"content":"Cancelled as requested."}}]}

                data: [DONE]
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sseDone)))
            };
        })));

        var assistant = new AiAssistantService(prefs, profileService, client, new AiToolRegistry([stubTool]), TimeProvider.System);

        await assistant.SendUserMessageAsync("Delete my plan", _ => Task.FromResult(false));
        Assert.False(toolExecuted);
        Assert.Contains(assistant.Messages, m => m.Content.Contains("Cancelled", StringComparison.OrdinalIgnoreCase));

        callCount = 0;
        await assistant.SendUserMessageAsync("Delete my plan now", _ => Task.FromResult(true));
        Assert.True(toolExecuted);
    }

    [Fact]
    public async Task TestConnectionAsync_sends_minimal_ping_with_max_tokens()
    {
        var prefs = new InMemoryPreferences();
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator_ai_svc_test_{Guid.NewGuid():N}.db");
        UserProfileService profileService = CreateProfileService(prefs, dbPath);
        prefs.Set(PreferenceKeys.AiEnabled, true);
        prefs.Set(PreferenceKeys.AiApiKey, "test-key");

        string? capturedBody = null;
        var client = new OpenAiCompatibleClient(new HttpClient(new CaptureHandler(body =>
        {
            capturedBody = body;
            const string sse = """
                data: {"choices":[{"delta":{"content":"OK"}}]}

                data: [DONE]
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse)))
            };
        })));

        var assistant = new AiAssistantService(prefs, profileService, client, new AiToolRegistry([]), TimeProvider.System);
        var (success, message) = await assistant.TestConnectionAsync();

        Assert.True(success);
        Assert.Equal("OK", message);
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        Assert.Equal(16, doc.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Single(doc.RootElement.GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task Live_tool_loop_reports_active_tool_status_and_confirms_plan_overwrite()
    {
        var prefs = new InMemoryPreferences();
        var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator_ai_svc_test_{Guid.NewGuid():N}.db");
        UserProfileService profileService = CreateProfileService(prefs, dbPath);
        prefs.Set(PreferenceKeys.AiEnabled, true);
        prefs.Set(PreferenceKeys.AiApiKey, "test-key");

        var callCount = 0;
        var client = new OpenAiCompatibleClient(new HttpClient(new StubHandler(_ =>
        {
            callCount++;
            if (callCount == 1)
            {
                const string sseTool = """
                    data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_upd","function":{"name":"update_workout_plan","arguments":"{\"planId\":\"00000000-0000-0000-0000-000000000001\",\"exercises\":[{\"name\":\"Squat\"}]}"}}]}}]}

                    data: [DONE]
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sseTool)))
                };
            }

            const string sseDone = """
                data: {"choices":[{"delta":{"content":"Done."}}]}

                data: [DONE]
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sseDone)))
            };
        })));

        var updateExecuted = false;
        var updateTool = new StubUpdateTool(() => updateExecuted = true);
        var assistant = new AiAssistantService(prefs, profileService, client, new AiToolRegistry([updateTool]), TimeProvider.System);

        var observedStatuses = new List<string>();
        assistant.OnMessagesChanged += () =>
        {
            if (!string.IsNullOrWhiteSpace(assistant.ActiveToolStatus))
                observedStatuses.Add(assistant.ActiveToolStatus);
        };

        await assistant.SendUserMessageAsync("Replace my plan", _ => Task.FromResult(false));
        Assert.False(updateExecuted);
        Assert.Contains(observedStatuses, s => s.Contains("confirmation", StringComparison.OrdinalIgnoreCase));
        Assert.Null(assistant.ActiveToolStatus);

        callCount = 0;
        observedStatuses.Clear();
        await assistant.SendUserMessageAsync("Replace my plan confirmed", _ => Task.FromResult(true));
        Assert.True(updateExecuted);
        Assert.Contains(observedStatuses, s => s.Contains("Running", StringComparison.OrdinalIgnoreCase));
        Assert.Null(assistant.ActiveToolStatus);
    }

    private sealed class StubUpdateTool(Action onExecute) : IAiTool
    {
        public string Name => "update_workout_plan";
        public string Description => "Stub update tool";
        public object ParametersSchema => new { type = "object" };

        public Task<string> ExecuteAsync(string argumentsJson)
        {
            onExecute();
            return Task.FromResult("{\"success\":true}");
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class CaptureHandler(Func<string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            return responder(body);
        }
    }

    private sealed class StubDestructiveTool(Action onExecute) : IAiTool
    {
        public string Name => "delete_workout_plan";
        public string Description => "Stub destructive tool";
        public object ParametersSchema => new { type = "object" };

        public Task<string> ExecuteAsync(string argumentsJson)
        {
            onExecute();
            return Task.FromResult("{\"success\":true}");
        }
    }
}
