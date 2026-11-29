using System;
using System.ClientModel;
using AgduBugdu.Core.Ai;
using Anthropic.SDK;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace AgduBugdu.Infrastructure.Ai;

/// <summary>
/// Builds Microsoft.Extensions.AI IChatClient pipelines for BYOK &amp; local providers:
/// OpenAI, OpenRouter, DeepSeek, Custom OpenAI-Compatible, Gemini (Google AI Studio),
/// Anthropic Claude, and Ollama, automatically layering Function Invocation and Chat Compaction.
/// </summary>
public static class ChatClientFactory
{
    public static IChatClient CreateInnerClient(AiSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string model = string.IsNullOrWhiteSpace(settings.ModelName)
            ? AiProviderCatalog.GetPreset(settings.Provider).DefaultModel
            : settings.ModelName.Trim();

        switch (settings.Provider)
        {
            case AiProviderKind.OpenAi:
            case AiProviderKind.OpenRouter:
            case AiProviderKind.DeepSeek:
            case AiProviderKind.OpenAiCompatible:
                {
                    string endpoint = ResolveOpenAiEndpoint(settings);
                    string apiKey = string.IsNullOrWhiteSpace(settings.ApiKey) ? "no-key-required" : settings.ApiKey.Trim();
                    var options = new OpenAIClientOptions { Endpoint = new Uri(endpoint) };
                    var openAi = new OpenAIClient(new ApiKeyCredential(apiKey), options);
                    return openAi.GetChatClient(model).AsIChatClient();
                }

            case AiProviderKind.Gemini:
                {
                    var genAi = new Google.GenAI.Client(apiKey: settings.ApiKey.Trim());
                    return genAi.AsIChatClient(model);
                }

            case AiProviderKind.Anthropic:
                {
                    var anthropic = new AnthropicClient(new APIAuthentication(settings.ApiKey.Trim()));
                    return anthropic.Messages;
                }

            case AiProviderKind.Ollama:
                {
                    string endpoint = string.IsNullOrWhiteSpace(settings.EndpointUrl)
                        ? "http://localhost:11434"
                        : settings.EndpointUrl.Trim();
                    return new OllamaApiClient(new Uri(endpoint), model);
                }

            case AiProviderKind.AntigravityAcp:
                throw new InvalidOperationException("Antigravity uses AntigravityAcpClient (agy acp) rather than IChatClient.");

            default:
                throw new NotSupportedException($"Unsupported AI provider: {settings.Provider}");
        }
    }

    public static IChatClient CreatePipelineClient(
        AiSettings settings,
        IChatClient? innerOverride = null,
        bool enableTools = true,
        bool enableCompaction = true)
    {
        IChatClient rawClient = innerOverride ?? CreateInnerClient(settings);
        var builder = rawClient.AsBuilder();

        if (enableCompaction && settings.EnableAutoCompaction)
        {
            int targetCount = Math.Max(4, settings.CompactionTargetMessages);
            IChatReducer reducer = new SummarizingChatReducer(rawClient, targetCount, targetCount + 4);
            builder.UseChatReducer(reducer);
        }

        if (enableTools && settings.EnableWorkspaceTools)
        {
            builder.UseFunctionInvocation();
        }

        return builder.Build();
    }

    public static string ResolveOpenAiEndpoint(AiSettings settings)
    {
        var preset = AiProviderCatalog.GetPreset(settings.Provider);
        string raw = string.IsNullOrWhiteSpace(settings.EndpointUrl)
            ? preset.DefaultEndpoint
            : settings.EndpointUrl.Trim();

        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = "https://api.openai.com/v1";
        }
        return raw.TrimEnd('/');
    }

    public static string? ValidateSettings(AiSettings settings)
    {
        if (settings.Provider == AiProviderKind.AntigravityAcp)
            return null;

        var preset = AiProviderCatalog.GetPreset(settings.Provider);
        if (string.IsNullOrWhiteSpace(settings.ModelName))
            return "Model name is empty. Configure it in Settings → AI & LSP.";

        if (preset.RequiresApiKey && string.IsNullOrWhiteSpace(settings.ApiKey))
            return $"API key is required for {preset.DisplayName}. Set it in Settings → AI & LSP.";

        if (preset.RequiresEndpoint && string.IsNullOrWhiteSpace(settings.EndpointUrl))
            return $"Endpoint URL is required for {preset.DisplayName}.";

        if (!string.IsNullOrWhiteSpace(settings.EndpointUrl) &&
            !Uri.TryCreate(settings.EndpointUrl.Trim(), UriKind.Absolute, out _))
        {
            return $"Invalid Endpoint URL '{settings.EndpointUrl}'.";
        }

        return null;
    }
}
