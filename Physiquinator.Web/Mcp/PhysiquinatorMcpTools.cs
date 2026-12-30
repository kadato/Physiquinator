using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Physiquinator.Core.Services.Ai;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Physiquinator.Web.Mcp;

/// <summary>
/// Exposes the app's <see cref="IAiTool"/> registry as MCP tools.
/// Tool names, descriptions, and JSON schemas are taken from the registry as-is,
/// so the MCP surface stays in sync with the in-app assistant automatically.
/// Destructive tools require explicit user confirmation via the multi-round-trip
/// input_required pattern bound to a SHA-256 hash of the canonical arguments.
/// Mutating calls also honor an optional <c>idempotency_key</c> argument so
/// retries across reconnects do not duplicate writes.
/// </summary>
public static class PhysiquinatorMcpTools
{
    private const string ConfirmationRequestKeyPrefix = "physiquinator-confirm:";
    private const string ConfirmProperty = "confirm";
    private const string IdempotencyKeyProperty = "idempotency_key";
    private const int MaxIdempotencyEntries = 1024;

    private static readonly ConcurrentDictionary<string, IdempotencyEntry> IdempotencyCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> IdempotencyOrder = new();

    private sealed record IdempotencyEntry(string ArgsHash, CallToolResult Result);

    public static async ValueTask<ListToolsResult> ListToolsAsync(
        RequestContext<ListToolsRequestParams> context,
        CancellationToken _)
    {
        AiToolRegistry registry = context.Services!.GetRequiredService<AiToolRegistry>();
        var tools = registry.GetAllTools().Select(CreateTool).ToList();

        return new ListToolsResult
        {
            Tools = tools,
            CacheScope = CacheScope.Public,
            TimeToLive = TimeSpan.FromMinutes(5)
        };
    }

    public static async ValueTask<CallToolResult> CallToolAsync(
        RequestContext<CallToolRequestParams> context,
        CancellationToken _)
    {
        AiToolRegistry registry = context.Services!.GetRequiredService<AiToolRegistry>();
        var toolName = context.Params.Name;

        if (!registry.TryGetTool(toolName, out IAiTool? tool))
        {
            return ErrorResult($"Tool '{toolName}' is not available.");
        }

        var argumentsJson = SerializeCanonicalArguments(context.Params.Arguments);
        var argsHash = ComputeSha256Hex(argumentsJson);

        if (AiToolRegistry.IsDestructiveTool(toolName))
        {
            if (!context.Server.IsMrtrSupported)
            {
                return ErrorResult(
                    $"Destructive tool '{toolName}' requires interactive user confirmation (input_required elicitation), which this client does not support.");
            }

            var confirmationKey = ConfirmationRequestKeyPrefix + argsHash;
            ConfirmationState confirmationState = GetConfirmation(context.Params, confirmationKey);

            if (confirmationState == ConfirmationState.Required)
            {
                throw CreateConfirmationRequiredException(toolName, confirmationKey);
            }

            if (confirmationState == ConfirmationState.Declined)
            {
                return CancelledResult($"User did not confirm '{toolName}'. No changes were made.");
            }
        }

        string? idempotencyKey = null;
        if (!IsReadOnly(toolName) &&
            context.Params.Arguments is not null &&
            context.Params.Arguments.TryGetValue(IdempotencyKeyProperty, out JsonElement keyElem) &&
            keyElem.ValueKind == JsonValueKind.String)
        {
            idempotencyKey = keyElem.GetString();
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                var scopedKey = $"{toolName}:{idempotencyKey}";
                if (IdempotencyCache.TryGetValue(scopedKey, out IdempotencyEntry? cached))
                {
                    if (!string.Equals(cached.ArgsHash, argsHash, StringComparison.Ordinal))
                    {
                        return ErrorResult(
                            $"Idempotency key '{idempotencyKey}' was already used for '{toolName}' with different arguments.");
                    }

                    return cached.Result;
                }

                idempotencyKey = scopedKey;
            }
        }

        CallToolResult result = await ExecuteToolAsync(tool!, argumentsJson);

        if (idempotencyKey is not null)
        {
            RecordIdempotencyResult(idempotencyKey, argsHash, result);
        }

        return result;
    }

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> CallToolTelemetryFilter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next)
    {
        return async (context, cancellationToken) =>
        {
            var stopwatch = Stopwatch.StartNew();
            CallToolResult result = await next(context, cancellationToken);
            stopwatch.Stop();

            ILogger logger = context.Server.Services!
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("Physiquinator.Mcp");
            var elapsedMs = stopwatch.ElapsedMilliseconds;
            var status = result.IsError == true ? "error" : "success";
            var toolName = context.Params.Name;

            logger.LogInformation(
                "MCP tool {Tool} completed in {ElapsedMs}ms with {Status}.",
                toolName,
                elapsedMs,
                status);

            return result;
        };
    }

    public static Tool CreateTool(IAiTool tool)
    {
        return new Tool
        {
            Name = tool.Name,
            Description = tool.Description,
            InputSchema = SerializeSchema(tool.ParametersSchema),
            Annotations = new ToolAnnotations
            {
                DestructiveHint = AiToolRegistry.IsDestructiveTool(tool.Name) ? true : null,
                ReadOnlyHint = IsReadOnly(tool.Name) ? true : null
            }
        };
    }

    private static async ValueTask<CallToolResult> ExecuteToolAsync(
        IAiTool tool,
        string argumentsJson)
    {
        string resultJson;
        try
        {
            resultJson = await tool.ExecuteAsync(argumentsJson);
        }
        catch (Exception ex)
        {
            return ErrorResult($"Tool '{tool.Name}' failed: {ex.Message}");
        }

        using var resultDoc = JsonDocument.Parse(resultJson);
        JsonElement root = resultDoc.RootElement;

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("success", out JsonElement successProp) &&
            successProp.ValueKind == JsonValueKind.False)
        {
            var errorMessage = root.TryGetProperty("error", out JsonElement errorProp) && errorProp.ValueKind == JsonValueKind.String
                ? errorProp.GetString() ?? $"Tool '{tool.Name}' failed."
                : $"Tool '{tool.Name}' failed.";

            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = errorMessage }]
            };
        }

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = resultJson }],
            StructuredContent = root.Clone()
        };
    }

    private static void RecordIdempotencyResult(string scopedKey, string argsHash, CallToolResult result)
    {
        if (IdempotencyCache.TryAdd(scopedKey, new IdempotencyEntry(argsHash, result)))
        {
            IdempotencyOrder.Enqueue(scopedKey);
            while (IdempotencyCache.Count > MaxIdempotencyEntries && IdempotencyOrder.TryDequeue(out var oldest))
            {
                IdempotencyCache.TryRemove(oldest, out _);
            }
        }
    }

    private static string SerializeCanonicalArguments(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return "{}";

        var sorted = new SortedDictionary<string, JsonElement>(arguments, StringComparer.Ordinal);
        return JsonSerializer.Serialize(sorted);
    }

    private static string ComputeSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }

    private static ConfirmationState GetConfirmation(CallToolRequestParams request, string confirmationKey)
    {
        if (request.InputResponses is null ||
            !request.InputResponses.TryGetValue(confirmationKey, out InputResponse? response))
        {
            return ConfirmationState.Required;
        }

        ElicitResult? elicitResult = response.RawValue.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
        if (elicitResult?.IsAccepted != true || elicitResult.Content is null)
        {
            return ConfirmationState.Declined;
        }

        if (elicitResult.Content.TryGetValue(ConfirmProperty, out JsonElement confirmElement) &&
            confirmElement.ValueKind == JsonValueKind.True)
        {
            return ConfirmationState.Confirmed;
        }

        return ConfirmationState.Declined;
    }

    private static InputRequiredException CreateConfirmationRequiredException(string toolName, string confirmationKey)
    {
        var requests = new Dictionary<string, InputRequest>
        {
            [confirmationKey] = InputRequest.ForElicitation(new ElicitRequestParams
            {
                Message = $"The tool '{toolName}' permanently modifies data in Physiquinator. Confirm that you want to continue.",
                RequestedSchema = new ElicitRequestParams.RequestSchema
                {
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        [ConfirmProperty] = new ElicitRequestParams.BooleanSchema
                        {
                            Description = "Confirm the destructive action",
                            Default = false
                        }
                    }
                }
            })
        };

        return new InputRequiredException(requests, $"User confirmation is required for destructive tool '{toolName}'.");
    }

    private static JsonElement SerializeSchema(object schema)
    {
        JsonElement element = JsonSerializer.SerializeToElement(schema);
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("type", out JsonElement typeProp) &&
            typeProp.ValueKind == JsonValueKind.String &&
            typeProp.GetString() == "object")
        {
            return element;
        }

        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new Dictionary<string, object>(),
            required = Array.Empty<string>()
        });
    }

    private static bool IsReadOnly(string toolName) => toolName.StartsWith("get_", StringComparison.OrdinalIgnoreCase);

    private static CallToolResult ErrorResult(string message)
    {
        return new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = message }]
        };
    }

    private static CallToolResult CancelledResult(string message)
    {
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = message }]
        };
    }

    private enum ConfirmationState
    {
        Required,
        Declined,
        Confirmed
    }
}
