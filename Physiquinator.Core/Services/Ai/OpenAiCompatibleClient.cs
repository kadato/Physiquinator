using Microsoft.Extensions.Logging;
using Physiquinator.Core.Models;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Physiquinator.Core.Services.Ai;

public abstract class AiChatResponseBase
{
    public string ReasoningContent { get; set; } = string.Empty;
    public List<AiToolCallInfo> ToolCalls { get; set; } = [];
    public bool IsError { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
}

public sealed class StreamingChatChunk : AiChatResponseBase
{
    public string DeltaContent { get; set; } = string.Empty;
}

public sealed record AiModelsFetchResult(
    List<string> Models,
    bool Success,
    int? StatusCode = null,
    string? ErrorMessage = null);


public sealed class OpenAiCompatibleClient(HttpClient httpClient, ILogger<OpenAiCompatibleClient>? logger = null)
{
    private const string ReasoningContentProperty = "reasoning_content";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<List<string>> GetAvailableModelsAsync(AiProviderSettings settings, CancellationToken cancellationToken = default)
    {
        try
        {
            AiModelsFetchResult result = await FetchAvailableModelsResultAsync(settings, cancellationToken).ConfigureAwait(false);
            return result.Models;
        }
        catch (OperationCanceledException)
        {
            return [];
        }
    }

    public async Task<AiModelsFetchResult> FetchAvailableModelsResultAsync(AiProviderSettings settings, CancellationToken cancellationToken = default)
    {
        var modelsUrl = GetModelsUrl(settings.GetEffectiveBaseUrl());
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, modelsUrl);

            AddAuthenticationHeader(request, settings);
            AddProviderHeaders(request, settings);

            HttpResponseMessage httpResponse = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!httpResponse.IsSuccessStatusCode)
            {
                var statusCode = (int)httpResponse.StatusCode;
                logger?.LogWarning("Models request to {ModelsUrl} failed with HTTP {StatusCode}.", modelsUrl, statusCode);
                var errBody = await httpResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var message = FormatModelsHttpError(statusCode, httpResponse.ReasonPhrase, errBody);
                return new AiModelsFetchResult([], false, statusCode, message);
            }

            var json = await httpResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            List<string> parsed = ParseModelsJson(json);
            return new AiModelsFetchResult(parsed, true, (int)httpResponse.StatusCode, null);
        }
        catch (OperationCanceledException ex)
        {
            logger?.LogWarning(ex, "Models request to {ModelsUrl} was cancelled.", modelsUrl);
            if (cancellationToken.IsCancellationRequested)
                throw;

            return new AiModelsFetchResult([], false, null, "Request timed out while fetching models.");
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "Models response from {ModelsUrl} was not valid JSON.", modelsUrl);
            return new AiModelsFetchResult([], false, null, "Provider returned an invalid JSON model list.");
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Failed to load available models from {ModelsUrl}.", modelsUrl);
            return new AiModelsFetchResult([], false, null, ex.Message);
        }
    }

    private static string FormatModelsHttpError(int statusCode, string? reasonPhrase, string body)
    {
        var detail = ExtractErrorDetail(body);
        return statusCode switch
        {
            401 => $"Unauthorized (HTTP 401): verify your API key. ({detail})",
            403 => $"Forbidden (HTTP 403): API key lacks access to /models. ({detail})",
            404 => $"Models endpoint not found (HTTP 404): verify Base URL does not end with /chat/completions.",
            _ => $"HTTP {statusCode} ({reasonPhrase}): {detail}"
        };
    }

    private static List<string> ParseModelsJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        JsonElement listElement;
        var propertyName = "id";

        if (root.ValueKind == JsonValueKind.Array)
        {
            listElement = root;
        }
        else if (root.TryGetProperty("data", out JsonElement dataElem) && dataElem.ValueKind == JsonValueKind.Array)
        {
            listElement = dataElem;
        }
        else if (root.TryGetProperty("models", out JsonElement modelsElem) && modelsElem.ValueKind == JsonValueKind.Array)
        {
            listElement = modelsElem;
            propertyName = "name";
        }
        else
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modelList = new List<string>();
        foreach (JsonElement item in listElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } strId && seen.Add(strId))
            {
                modelList.Add(strId);
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var extracted = TryExtractModelId(item, propertyName);
            if (extracted is { Length: > 0 } idStr && seen.Add(idStr))
            {
                modelList.Add(idStr);
            }
        }
        return modelList;
    }

    private static string? TryExtractModelId(JsonElement item, string fallbackProperty)
    {
        if (item.TryGetProperty("id", out JsonElement idElem) && idElem.ValueKind == JsonValueKind.String)
            return idElem.GetString();

        if (item.TryGetProperty(fallbackProperty, out JsonElement nameElem) && nameElem.ValueKind == JsonValueKind.String)
            return nameElem.GetString();

        return null;
    }

    public async IAsyncEnumerable<StreamingChatChunk> StreamChatCompletionAsync(
        AiProviderSettings settings,
        List<AiChatMessage> messageHistory,
        object? toolsSchema = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        int? maxTokens = null)
    {
        var endpointUrl = GetChatCompletionsUrl(settings.GetEffectiveBaseUrl());
        using HttpRequestMessage request = BuildHttpRequest(endpointUrl, settings, messageHistory, toolsSchema, maxTokens);

        HttpResponseMessage? response = null;
        string? connectionError = null;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            connectionError = $"Connection error: {ex.Message}";
        }

        if (connectionError != null)
        {
            yield return new StreamingChatChunk { IsError = true, ErrorMessage = connectionError };
            yield break;
        }

        if (response == null)
        {
            logger?.LogWarning("AI chat request failed: no HTTP response received from {Endpoint}.", endpointUrl);
            yield return new StreamingChatChunk { IsError = true, ErrorMessage = "No response from AI provider (connection failed before headers)." };
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errStr = await response.Content.ReadAsStringAsync(cancellationToken);
                yield return new StreamingChatChunk
                {
                    IsError = true,
                    ErrorMessage = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {ExtractErrorDetail(errStr)}"
                };
                yield break;
            }

            using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            await foreach (StreamingChatChunk chunk in ReadStreamChunksAsync(reader, cancellationToken))
            {
                yield return chunk;
            }
        }
    }

    private static async IAsyncEnumerable<StreamingChatChunk> ReadStreamChunksAsync(
        StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && await reader.ReadLineAsync(cancellationToken) is { } rawLine)
        {
            if (!TryExtractDataJson(rawLine, out var dataJson)) continue;
            if (dataJson.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) break;

            StreamingChatChunk? chunk = TryParseStreamingChunk(dataJson);
            if (chunk != null)
            {
                yield return chunk;
            }
        }
    }

    private static bool TryExtractDataJson(string rawLine, out string dataJson)
    {
        dataJson = string.Empty;
        if (string.IsNullOrWhiteSpace(rawLine)) return false;

        var line = rawLine.Trim();
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return false;

        dataJson = line["data:".Length..].Trim();
        return true;
    }

    private static StreamingChatChunk? TryParseStreamingChunk(string json)
    {
        try
        {
            return ParseStreamingChunk(json);
        }
        catch
        {
            return null;
        }
    }

    private static HttpRequestMessage BuildHttpRequest(
        string endpointUrl,
        AiProviderSettings settings,
        List<AiChatMessage> messageHistory,
        object? toolsSchema,
        int? maxTokens)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
        AddAuthenticationHeader(request, settings);
        AddProviderHeaders(request, settings);

        var requestBody = new Dictionary<string, object>
        {
            ["model"] = settings.GetEffectiveModel(),
            ["messages"] = FormatMessagesPayload(messageHistory),
            ["stream"] = true
        };

        if (maxTokens is int limit && limit > 0)
        {
            requestBody["max_tokens"] = limit;
        }

        if (toolsSchema != null)
        {
            requestBody["tools"] = toolsSchema;
            requestBody["tool_choice"] = "auto";
        }

        var jsonContent = JsonSerializer.Serialize(requestBody, s_jsonOptions);
        request.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
        return request;
    }

    private static void AddAuthenticationHeader(HttpRequestMessage request, AiProviderSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
        }
    }

    private static void AddProviderHeaders(HttpRequestMessage request, AiProviderSettings settings)
    {
        if (settings.Provider is AiProviderType.OpenRouter or AiProviderType.OpenCode or AiProviderType.OpenCodeGo)
        {
            request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/kadato/Physiquinator");
            request.Headers.TryAddWithoutValidation("X-Title", "Physiquinator Fitness App");
        }
    }

    private static StreamingChatChunk? ParseStreamingChunk(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices) || choices.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement choice = choices[0];
        if (!choice.TryGetProperty("delta", out JsonElement delta))
        {
            return null;
        }

        var chunk = new StreamingChatChunk();
        if (delta.TryGetProperty("content", out JsonElement contentElem) && contentElem.ValueKind == JsonValueKind.String)
        {
            chunk.DeltaContent = contentElem.GetString() ?? string.Empty;
        }

        if (delta.TryGetProperty(ReasoningContentProperty, out JsonElement rcElem) && rcElem.ValueKind == JsonValueKind.String)
        {
            chunk.ReasoningContent = rcElem.GetString() ?? string.Empty;
        }
        else if (delta.TryGetProperty("thinking", out JsonElement thElem) && thElem.ValueKind == JsonValueKind.String)
        {
            chunk.ReasoningContent = thElem.GetString() ?? string.Empty;
        }

        ParseStreamingToolCalls(delta, chunk.ToolCalls);
        return chunk;
    }

    private static void ParseStreamingToolCalls(JsonElement delta, List<AiToolCallInfo> toolCalls) =>
        AppendToolCalls(delta, toolCalls, static tc =>
        {
            var tcId = tc.TryGetProperty("id", out JsonElement idp) ? idp.GetString() ?? string.Empty : string.Empty;
            var fnName = string.Empty;
            var fnArgs = string.Empty;

            if (tc.TryGetProperty("function", out JsonElement fn))
            {
                if (fn.TryGetProperty("name", out JsonElement np))
                {
                    fnName = np.GetString() ?? string.Empty;
                }

                if (fn.TryGetProperty("arguments", out JsonElement ap))
                {
                    fnArgs = ap.GetString() ?? string.Empty;
                }
            }

            return new AiToolCallInfo { Id = tcId, Name = fnName, ArgumentsJson = fnArgs };
        });

    private static void AppendToolCalls(JsonElement container, List<AiToolCallInfo> toolCalls, Func<JsonElement, AiToolCallInfo> factory)
    {
        if (!container.TryGetProperty("tool_calls", out JsonElement toolCallsElem) || toolCallsElem.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement tc in toolCallsElem.EnumerateArray())
        {
            toolCalls.Add(factory(tc));
        }
    }

    private static List<object> FormatMessagesPayload(List<AiChatMessage> messageHistory)
    {
        return [.. messageHistory.Select<AiChatMessage, object>(m =>
        {
            if (m.Role == AiMessageRole.User)
            {
                return new { role = "user", content = m.Content };
            }

            if (m.Role == AiMessageRole.Tool)
            {
                return new
                {
                    role = "tool",
                    tool_call_id = m.ToolCallId,
                    name = m.ToolName,
                    content = m.Content
                };
            }

            var assistantDict = new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = m.Content ?? string.Empty
            };

            if (!string.IsNullOrEmpty(m.ReasoningContent))
            {
                assistantDict[ReasoningContentProperty] = m.ReasoningContent;
            }
            else if (m.ToolCalls != null && m.ToolCalls.Count > 0)
            {
                // OpenCode / DeepSeek-R1 reasoning mode requires reasoning_content on assistant messages in multi-turn tool loops
                assistantDict[ReasoningContentProperty] = "";
            }

            if (m.ToolCalls != null && m.ToolCalls.Count > 0)
            {
                assistantDict["tool_calls"] = m.ToolCalls.Select(tc => new
                {
                    id = tc.Id,
                    type = "function",
                    function = new
                    {
                        name = tc.Name,
                        arguments = tc.ArgumentsJson
                    }
                }).ToList();
            }

            return assistantDict;
        })];
    }

    private const int MaxErrorDetailLength = 300;

    /// <summary>
    /// Extracts the human-readable error message from an OpenAI-style error
    /// response. Non-JSON bodies (HTML error pages, proxies) are replaced with
    /// a generic message instead of dumping the raw body into the chat.
    /// </summary>
    private static string ExtractErrorDetail(string responseString)
    {
        if (string.IsNullOrWhiteSpace(responseString))
            return "empty response";

        try
        {
            using var doc = JsonDocument.Parse(responseString);
            if (doc.RootElement.TryGetProperty("error", out JsonElement err) && err.TryGetProperty("message", out JsonElement msg))
            {
                return TruncateError(msg.GetString() ?? "unknown error");
            }
        }
        catch (JsonException)
        {
            // Non-JSON error response fallback
        }

        return "response was not valid JSON (check the API base URL and key)";
    }

    private static string TruncateError(string value)
    {
        if (value.Length <= MaxErrorDetailLength)
            return value;

        var cut = value.AsSpan(0, MaxErrorDetailLength);
        var lastSpace = cut.LastIndexOf(' ');
        var trimmed = lastSpace > 0 ? cut[..lastSpace].ToString() : cut.ToString();
        return trimmed + "…";
    }

    private static string GetChatCompletionsUrl(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}/chat/completions";
    }

    private static string GetModelsUrl(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/chat/completions".Length].TrimEnd('/');
        }
        return $"{trimmed}/models";
    }
}
