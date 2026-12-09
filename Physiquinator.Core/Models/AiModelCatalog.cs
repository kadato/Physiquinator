namespace Physiquinator.Core.Models;

public sealed record AiModelOption(string Id, string DisplayName, string Description, string Badge = "");

public static class AiModelCatalog
{
    private static readonly Dictionary<AiProviderType, List<AiModelOption>> ProviderModels = new()
    {
        [AiProviderType.OpenCodeGo] =
        [
            new("muse-spark-1.3-contributor", "Muse Spark 1.3 Contributor", "Fast multimodal and reasoning agent", "Recommended"),
            new("mimo-v2.5", "mimo-v2.5", "Flagship reasoning, coding, and workout tools", "Flagship"),
            new("qwen3.8-flash", "Qwen 3.8 Flash", "Fast response and tool execution", "Fast"),
            new("deepseek-v4.1-flash", "DeepSeek V4.1 Flash", "High intelligence and fast execution"),
            new("minimax-m3.1-flash-free", "MiniMax M3.1 Flash", "Efficient free-tier model", "Free"),
            new("glm-5.3", "GLM 5.3", "General knowledge and assistance"),
            new("gpt-4o", "GPT-4o", "Omni multimodal model"),
        ],
        [AiProviderType.OpenCode] =
        [
            new("muse-spark-1.3-contributor", "Muse Spark 1.3 Contributor", "Fast multimodal and reasoning agent", "Recommended"),
            new("mimo-v2.5", "mimo-v2.5", "Flagship reasoning, coding, and workout tools", "Flagship"),
            new("qwen3.8-flash", "Qwen 3.8 Flash", "Fast response and tool execution", "Fast"),
            new("deepseek-v4.1-flash", "DeepSeek V4.1 Flash", "High intelligence and fast execution"),
            new("minimax-m3.1-flash-free", "MiniMax M3.1 Flash", "Efficient free-tier model", "Free"),
            new("glm-5.3", "GLM 5.3", "General knowledge and assistance"),
        ],
        [AiProviderType.OpenRouter] =
        [
            new("anthropic/claude-sonnet-5.5", "Claude Sonnet 5.5", "Flagship reasoning and coaching", "Recommended"),
            new("anthropic/claude-haiku-5.5", "Claude Haiku 5.5", "Fast and lightweight", "Fast"),
            new("google/gemini-3.8-flash", "Gemini 3.8 Flash", "Ultra-fast multimodal response", "Fast"),
            new("google/gemini-4-hydrogen", "Gemini 4 Hydrogen", "High-capability reasoning and tools"),
            new("deepseek/deepseek-v4.1-flash", "DeepSeek V4.1 Flash", "High-efficiency tool calling"),
            new("meta-llama/llama-4-maverick", "Llama 4 Maverick", "Open-weights intelligence"),
        ],
        [AiProviderType.OpenAI] =
        [
            new("gpt-6.2-sol", "GPT-6.2 Sol", "Balanced flagship for reasoning and tools", "Recommended"),
            new("gpt-6-luna", "GPT-6 Luna", "Fast and cost-effective", "Fast"),
            new("gpt-6.2-astra", "GPT-6.2 Astra", "Maximum reasoning capability", "Flagship"),
            new("gpt-6.1-terra", "GPT-6.1 Terra", "Fast visual and agentic reasoning"),
            new("gpt-4.1-mini", "GPT-4.1 Mini", "Lightweight long-context model"),
        ],
        [AiProviderType.Groq] =
        [
            new("llama-3.3-70b-versatile", "Llama 3.3 70B Versatile", "Instant responses", "Fastest"),
            new("mixtral-8x7b-32768", "Mixtral 8x7B", "Long context window (32k)"),
        ],
        [AiProviderType.OllamaLocal] =
        [
            new("llama3.2", "Llama 3.2", "Standard local lightweight model"),
            new("deepseek-r1", "DeepSeek R1", "Local reasoning model"),
            new("qwen2.5-coder", "Qwen 2.5 Coder", "Local task assistant"),
            new("mistral", "Mistral 7B", "Balanced local model"),
        ],
    };

    public static IReadOnlyList<AiModelOption> GetModelsForProvider(AiProviderType provider)
    {
        if (ProviderModels.TryGetValue(provider, out var models))
            return models;
        return ProviderModels[AiProviderType.OpenCodeGo];
    }

    public static AiModelOption? Find(AiProviderType provider, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return null;

        var providerMatch = GetModelsForProvider(provider)
            .FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
        if (providerMatch is not null)
            return providerMatch;

        foreach (var list in ProviderModels.Values)
        {
            var found = list.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            if (found is not null)
                return found;
        }

        return null;
    }

    public static string GetModelDisplayName(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return modelId ?? string.Empty;
        foreach (var list in ProviderModels.Values)
        {
            var found = list.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            if (found is not null)
                return found.DisplayName;
        }
        var parts = modelId.Split('/');
        return parts.Length > 1 ? parts[^1] : modelId;
    }

    public static string GetModelTooltip(string displayName, string? description) =>
        string.IsNullOrWhiteSpace(description) ? displayName : $"{displayName}: {description}";
}
