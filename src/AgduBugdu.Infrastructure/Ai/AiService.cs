using System;
using System.ClientModel;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Ai;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace AgduBugdu.Infrastructure.Ai;

/// <summary>
/// Clean AI orchestration service powered by Microsoft.Extensions.AI (IChatClient),
/// Microsoft.ML.Tokenizers, official provider SDKs (OpenAI, Google.GenAI, Anthropic.SDK, OllamaSharp),
/// and ChatClientBuilder middleware (SummarizingChatReducer compaction + FunctionInvocation).
/// </summary>
public sealed class AiService : IAiService
{
    private static readonly HttpClient SharedModelProbeClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private readonly Func<AiSettings, IChatClient>? _testClientFactory;
    private readonly HttpClient _modelProbeClient;

    public AiService(Func<AiSettings, IChatClient>? testClientFactory = null, HttpClient? modelProbeClient = null)
    {
        _testClientFactory = testClientFactory;
        _modelProbeClient = modelProbeClient ?? SharedModelProbeClient;
    }

    public int CountTokens(string text, string? modelId = null)
        => TokenBudgetManager.CountTokens(text, modelId);

    public async Task<AiResponse> ChatAsync(
        AiSettings settings,
        IReadOnlyList<AiChatMessage> messages,
        IList<AITool>? tools = null,
        CancellationToken ct = default)
    {
        return await ChatStreamAsync(settings, messages, tools, null, null, null, ct).ConfigureAwait(false);
    }

    public async Task<AiResponse> ChatStreamAsync(
        AiSettings settings,
        IReadOnlyList<AiChatMessage> messages,
        IList<AITool>? tools = null,
        Action<string>? onTextDelta = null,
        Action<string>? onThoughtDelta = null,
        Action<string>? onToolStatus = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (messages == null || messages.Count == 0)
            return new AiResponse { Success = false, ErrorMessage = "No messages supplied." };

        string? validationError = ChatClientFactory.ValidateSettings(settings);
        if (validationError != null)
            return new AiResponse { Success = false, ErrorMessage = validationError };

        IChatClient? innerOverride = _testClientFactory?.Invoke(settings);
        bool hasTools = settings.EnableWorkspaceTools && tools != null && tools.Count > 0;

        using IChatClient client = ChatClientFactory.CreatePipelineClient(
            settings,
            innerOverride,
            enableTools: hasTools,
            enableCompaction: settings.EnableAutoCompaction);

        var chatMessages = ToMeaiMessages(messages);
        var options = BuildChatOptions(settings, hasTools ? tools : null);

        var textBuilder = new StringBuilder();
        long inTokens = 0;
        long outTokens = 0;

        try
        {
            await foreach (var update in client.GetStreamingResponseAsync(chatMessages, options, ct).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(update.Text))
                {
                    textBuilder.Append(update.Text);
                    onTextDelta?.Invoke(update.Text);
                }

                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.Text):
                            onThoughtDelta?.Invoke(reasoning.Text);
                            break;
                        case FunctionCallContent fc:
                            onToolStatus?.Invoke($"Running tool: {fc.Name}");
                            break;
                        case FunctionResultContent fr:
                            onToolStatus?.Invoke($"Completed tool ({fr.CallId})");
                            break;
                        case UsageContent usage:
                            inTokens += usage.Details.InputTokenCount ?? 0;
                            outTokens += usage.Details.OutputTokenCount ?? 0;
                            break;
                    }
                }
            }

            string finalText = textBuilder.ToString();
            if (inTokens == 0)
                inTokens = TokenBudgetManager.CountConversationTokens(messages, settings.ModelName);
            if (outTokens == 0 && finalText.Length > 0)
                outTokens = TokenBudgetManager.CountTokens(finalText, settings.ModelName);

            return new AiResponse
            {
                Success = true,
                Content = finalText,
                ModelUsed = settings.ModelName,
                InputTokens = inTokens,
                OutputTokens = outTokens
            };
        }
        catch (OperationCanceledException)
        {
            return new AiResponse { Success = false, ErrorMessage = "AI request was cancelled or timed out." };
        }
        catch (Exception ex)
        {
            return new AiResponse
            {
                Success = false,
                ErrorMessage = $"{settings.Provider} error: {ex.Message}"
            };
        }
    }

    public async Task<AiResponse> CompleteInlineAsync(
        AiSettings settings,
        string filePath,
        string prefixText,
        string suffixText,
        CancellationToken ct = default)
    {
        string? validationError = ChatClientFactory.ValidateSettings(settings);
        if (validationError != null)
            return new AiResponse { Success = false, ErrorMessage = validationError };

        if (settings.Provider == AiProviderKind.AntigravityAcp)
            return new AiResponse { Success = false, ErrorMessage = "Inline ghost autocomplete requires a configured BYOK or local Ollama model in Settings → AI & LSP." };

        string ext = string.IsNullOrEmpty(filePath) ? ".txt" : Path.GetExtension(filePath);
        string trimmedPrefix = prefixText.Length > 2000 ? prefixText.Substring(prefixText.Length - 2000) : prefixText;
        string trimmedSuffix = suffixText.Length > 600 ? suffixText.Substring(0, 600) : suffixText;

        var msgs = new List<AiChatMessage>
        {
            new()
            {
                Role = "system",
                Content = "You are a code autocomplete engine. Output ONLY the exact code completion to insert at <CURSOR> without markdown fences, explanations, or repeating existing prefix text."
            },
            new()
            {
                Role = "user",
                Content = $"File extension: {ext}\n<PREFIX>\n{trimmedPrefix}<CURSOR>\n</PREFIX>\n<SUFFIX>\n{trimmedSuffix}\n</SUFFIX>"
            }
        };

        var noToolsSettings = settings.Clone();
        noToolsSettings.EnableWorkspaceTools = false;
        noToolsSettings.EnableAutoCompaction = false;

        var resp = await ChatAsync(noToolsSettings, msgs, null, ct).ConfigureAwait(false);
        if (resp.Success)
        {
            resp.Content = StripMarkdownCodeFences(resp.Content);
        }
        return resp;
    }

    public async Task<AiResponse> EditCodeAsync(
        AiSettings settings,
        string filePath,
        string selectedCode,
        string instruction,
        CancellationToken ct = default)
    {
        string? validationError = ChatClientFactory.ValidateSettings(settings);
        if (validationError != null)
            return new AiResponse { Success = false, ErrorMessage = validationError };

        if (settings.Provider == AiProviderKind.AntigravityAcp)
            return new AiResponse { Success = false, ErrorMessage = "Inline Ctrl+K code edit requires a configured BYOK or local Ollama model in Settings → AI & LSP." };

        string ext = string.IsNullOrEmpty(filePath) ? ".txt" : Path.GetExtension(filePath);
        var msgs = new List<AiChatMessage>
        {
            new()
            {
                Role = "system",
                Content = "You are an expert software engineer refactoring code. Return ONLY the transformed replacement code with no markdown backticks or commentary."
            },
            new()
            {
                Role = "user",
                Content = $"File type: {ext}\nInstruction: {instruction}\n\nCode to transform:\n{selectedCode}"
            }
        };

        var noToolsSettings = settings.Clone();
        noToolsSettings.EnableWorkspaceTools = false;
        noToolsSettings.EnableAutoCompaction = false;

        var resp = await ChatAsync(noToolsSettings, msgs, null, ct).ConfigureAwait(false);
        if (resp.Success)
        {
            resp.Content = StripMarkdownCodeFences(resp.Content);
        }
        return resp;
    }

    public async Task<List<AiChatMessage>> CompactHistoryAsync(
        AiSettings settings,
        IReadOnlyList<AiChatMessage> messages,
        CancellationToken ct = default)
    {
        if (messages.Count <= 4)
            return messages.ToList();

        string? validationError = ChatClientFactory.ValidateSettings(settings);
        if (validationError != null || settings.Provider == AiProviderKind.AntigravityAcp)
        {
            // Fallback structural reducer when no BYOK LLM is available for summarization
            var countReducer = new MessageCountingChatReducer(Math.Max(4, settings.CompactionTargetMessages));
            var reduced = await countReducer.ReduceAsync(ToMeaiMessages(messages), ct).ConfigureAwait(false);
            return FromMeaiMessages(reduced);
        }

        try
        {
            IChatClient raw = _testClientFactory?.Invoke(settings) ?? ChatClientFactory.CreateInnerClient(settings);
            int target = Math.Max(4, settings.CompactionTargetMessages);
            IChatReducer reducer = new SummarizingChatReducer(raw, target, target + 2);
            var reduced = await reducer.ReduceAsync(ToMeaiMessages(messages), ct).ConfigureAwait(false);
            return FromMeaiMessages(reduced);
        }
        catch
        {
            var fallback = new MessageCountingChatReducer(Math.Max(4, settings.CompactionTargetMessages));
            var reduced = await fallback.ReduceAsync(ToMeaiMessages(messages), ct).ConfigureAwait(false);
            return FromMeaiMessages(reduced);
        }
    }

    public async Task<(bool Success, List<string> Models, string? ErrorMessage)> ListModelsAsync(
        AiSettings settings,
        CancellationToken ct = default)
    {
        var models = new List<string>();
        var preset = AiProviderCatalog.GetPreset(settings.Provider);

        if (preset.RequiresApiKey && string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            return (false, models, $"API key is required for {preset.DisplayName}.");
        }

        if (preset.RequiresEndpoint &&
            (string.IsNullOrWhiteSpace(settings.EndpointUrl) || !Uri.TryCreate(settings.EndpointUrl.Trim(), UriKind.Absolute, out _)))
        {
            return (false, models, $"A valid Endpoint URL is required for {preset.DisplayName}.");
        }

        try
        {
            if (settings.Provider == AiProviderKind.Ollama)
            {
                string endpoint = string.IsNullOrWhiteSpace(settings.EndpointUrl) ? "http://localhost:11434" : settings.EndpointUrl.Trim();
                using var ollama = new OllamaApiClient(new Uri(endpoint));
                var localModels = await ollama.ListLocalModelsAsync(ct).ConfigureAwait(false);
                foreach (var m in localModels)
                {
                    if (!string.IsNullOrWhiteSpace(m.Name)) models.Add(m.Name);
                }
                return (true, models, null);
            }

            if (settings.Provider is AiProviderKind.OpenAi or AiProviderKind.OpenRouter or AiProviderKind.DeepSeek or AiProviderKind.OpenAiCompatible)
            {
                string endpoint = ChatClientFactory.ResolveOpenAiEndpoint(settings);
                string key = string.IsNullOrWhiteSpace(settings.ApiKey) ? "no-key" : settings.ApiKey.Trim();
                var openAi = new OpenAIClient(new ApiKeyCredential(key), new OpenAIClientOptions { Endpoint = new Uri(endpoint) });
                var modelClient = openAi.GetOpenAIModelClient();
                var result = await modelClient.GetModelsAsync(ct).ConfigureAwait(false);
                foreach (var m in result.Value.Take(80))
                {
                    if (!string.IsNullOrWhiteSpace(m.Id)) models.Add(m.Id);
                }
                return (true, models, null);
            }

            if (settings.Provider == AiProviderKind.Gemini)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=60");
                req.Headers.TryAddWithoutValidation("x-goog-api-key", settings.ApiKey.Trim());
                using var resp = await _modelProbeClient.SendAsync(req, ct).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, models, $"Gemini returned HTTP {(int)resp.StatusCode}: {ExtractApiErrorMessage(body, resp.ReasonPhrase)}");
                }

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        string? name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        bool supportsGenerate = !item.TryGetProperty("supportedGenerationMethods", out var methods) ||
                            methods.ValueKind != JsonValueKind.Array ||
                            methods.EnumerateArray().Any(m => string.Equals(m.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase));

                        if (supportsGenerate)
                        {
                            models.Add(name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name["models/".Length..] : name);
                        }
                    }
                }
                return (true, models, null);
            }

            if (settings.Provider == AiProviderKind.Anthropic)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/models?limit=60");
                req.Headers.TryAddWithoutValidation("x-api-key", settings.ApiKey.Trim());
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                using var resp = await _modelProbeClient.SendAsync(req, ct).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, models, $"Anthropic returned HTTP {(int)resp.StatusCode}: {ExtractApiErrorMessage(body, resp.ReasonPhrase)}");
                }

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        string? id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(id)) models.Add(id);
                    }
                }
                return (true, models, null);
            }

            if (settings.Provider == AiProviderKind.AntigravityAcp)
            {
                models.Add("Antigravity Default");
                return (true, models, null);
            }

            return (true, new List<string> { settings.ModelName }, null);
        }
        catch (Exception ex)
        {
            return (false, models, $"Connection failed ({settings.Provider}): {ex.Message}");
        }
    }

    private static string ExtractApiErrorMessage(string body, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err) &&
                    err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var msg))
                {
                    return msg.GetString() ?? fallback ?? "Request rejected";
                }
            }
            catch { }
        }
        return string.IsNullOrWhiteSpace(fallback) ? "Request rejected" : fallback;
    }

    private static List<ChatMessage> ToMeaiMessages(IReadOnlyList<AiChatMessage> messages)
    {
        var list = new List<ChatMessage>(messages.Count);
        foreach (var m in messages)
        {
            var role = m.Role.ToLowerInvariant() switch
            {
                "system" => ChatRole.System,
                "assistant" => ChatRole.Assistant,
                _ => ChatRole.User
            };
            list.Add(new ChatMessage(role, m.Content));
        }
        return list;
    }

    private static List<AiChatMessage> FromMeaiMessages(IEnumerable<ChatMessage> messages)
    {
        var list = new List<AiChatMessage>();
        foreach (var m in messages)
        {
            string role = m.Role == ChatRole.System ? "system"
                : m.Role == ChatRole.Assistant ? "assistant"
                : "user";
            list.Add(new AiChatMessage { Role = role, Content = m.Text ?? string.Empty });
        }
        return list;
    }

    private static ChatOptions BuildChatOptions(AiSettings settings, IList<AITool>? tools)
    {
        var options = new ChatOptions
        {
            ModelId = settings.ModelName,
            Temperature = (float)settings.Temperature
        };

        if (tools != null && tools.Count > 0)
        {
            options.Tools = tools;
        }
        return options;
    }

    public static string StripMarkdownCodeFences(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        int firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0) return trimmed;
        string inner = trimmed.Substring(firstNewline + 1);
        int lastFence = inner.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence >= 0)
        {
            inner = inner.Substring(0, lastFence);
        }
        return inner.Trim('\r', '\n');
    }

    public void Dispose() { }
}
