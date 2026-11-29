using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Ai;

namespace AgduBugdu.Infrastructure.Ai;

/// <summary>
/// Real multi-provider AI client supporting local Ollama, OpenAI-compatible endpoints,
/// Anthropic Claude, and Google Gemini REST APIs. Never returns fabricated placeholder answers.
/// </summary>
public sealed class AiService : IAiService
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public AiService(HttpMessageHandler? handler = null)
    {
        if (handler != null)
        {
            _http = new HttpClient(handler, disposeHandler: false);
            _ownsClient = true;
        }
        else
        {
            _http = new HttpClient();
            _ownsClient = true;
        }
        _http.Timeout = TimeSpan.FromSeconds(45);
    }

    public async Task<AiResponse> ChatAsync(AiSettings settings, IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (messages == null || messages.Count == 0)
            return new AiResponse { Success = false, ErrorMessage = "No messages supplied." };

        string? validationError = ValidateSettings(settings);
        if (validationError != null)
            return new AiResponse { Success = false, ErrorMessage = validationError };

        try
        {
            return settings.Provider switch
            {
                AiProviderKind.Ollama => await SendOllamaChatAsync(settings, messages, ct).ConfigureAwait(false),
                AiProviderKind.OpenAiCompatible => await SendOpenAiChatAsync(settings, messages, ct).ConfigureAwait(false),
                AiProviderKind.Anthropic => await SendAnthropicChatAsync(settings, messages, ct).ConfigureAwait(false),
                AiProviderKind.Gemini => await SendGeminiChatAsync(settings, messages, ct).ConfigureAwait(false),
                _ => new AiResponse { Success = false, ErrorMessage = $"Unsupported provider: {settings.Provider}" }
            };
        }
        catch (TaskCanceledException)
        {
            return new AiResponse { Success = false, ErrorMessage = "AI request timed out or was cancelled." };
        }
        catch (HttpRequestException ex)
        {
            return new AiResponse { Success = false, ErrorMessage = $"Connection failed ({settings.Provider}): {ex.Message}" };
        }
        catch (Exception ex)
        {
            return new AiResponse { Success = false, ErrorMessage = $"AI request error: {ex.Message}" };
        }
    }

    public async Task<AiResponse> CompleteInlineAsync(AiSettings settings, string filePath, string prefixText, string suffixText, CancellationToken ct = default)
    {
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

        var resp = await ChatAsync(settings, msgs, ct).ConfigureAwait(false);
        if (resp.Success)
        {
            resp.Content = StripMarkdownCodeFences(resp.Content);
        }
        return resp;
    }

    public async Task<AiResponse> EditCodeAsync(AiSettings settings, string filePath, string selectedCode, string instruction, CancellationToken ct = default)
    {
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

        var resp = await ChatAsync(settings, msgs, ct).ConfigureAwait(false);
        if (resp.Success)
        {
            resp.Content = StripMarkdownCodeFences(resp.Content);
        }
        return resp;
    }

    public async Task<(bool Success, List<string> Models, string? ErrorMessage)> ListModelsAsync(AiSettings settings, CancellationToken ct = default)
    {
        var models = new List<string>();
        try
        {
            if (settings.Provider == AiProviderKind.Ollama)
            {
                string baseUrl = settings.EndpointUrl.TrimEnd('/');
                using var resp = await _http.GetAsync($"{baseUrl}/api/tags", ct).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return (false, models, $"Ollama returned HTTP {(int)resp.StatusCode}: {body}");

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.TryGetProperty("name", out var n) && n.GetString() is string name)
                            models.Add(name);
                    }
                }
                return (true, models, null);
            }

            if (settings.Provider == AiProviderKind.OpenAiCompatible)
            {
                string baseUrl = settings.EndpointUrl.TrimEnd('/');
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/models");
                if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);

                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return (false, models, $"HTTP {(int)resp.StatusCode}: {body}");

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.TryGetProperty("id", out var id) && id.GetString() is string name)
                            models.Add(name);
                    }
                }
                return (true, models, null);
            }

            return (true, new List<string> { settings.ModelName }, null);
        }
        catch (Exception ex)
        {
            return (false, models, $"Unable to query models: {ex.Message}");
        }
    }

    private static string? ValidateSettings(AiSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ModelName))
            return "Model name is empty. Configure it in Settings → AI Assistant.";

        if (settings.Provider is AiProviderKind.Ollama or AiProviderKind.OpenAiCompatible)
        {
            if (string.IsNullOrWhiteSpace(settings.EndpointUrl))
                return "Endpoint URL is empty. Configure it in Settings → AI Assistant.";
        }

        if (settings.Provider is AiProviderKind.Anthropic or AiProviderKind.Gemini)
        {
            if (string.IsNullOrWhiteSpace(settings.ApiKey))
                return $"API key is required for {settings.Provider}. Set it in Settings → AI Assistant.";
        }

        return null;
    }

    private async Task<AiResponse> SendOllamaChatAsync(AiSettings settings, IReadOnlyList<AiChatMessage> messages, CancellationToken ct)
    {
        string url = $"{settings.EndpointUrl.TrimEnd('/')}/api/chat";
        var payload = new
        {
            model = settings.ModelName,
            stream = false,
            options = new { temperature = settings.Temperature },
            messages = messages.Select(m => new { role = m.Role.ToLowerInvariant(), content = m.Content }).ToArray()
        };

        string body = await PostJsonAsync(url, payload, null, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("message", out var msgObj) && msgObj.TryGetProperty("content", out var contentProp))
        {
            return new AiResponse { Success = true, Content = contentProp.GetString() ?? string.Empty, ModelUsed = settings.ModelName };
        }
        return new AiResponse { Success = false, ErrorMessage = "Unexpected Ollama response format." };
    }

    private async Task<AiResponse> SendOpenAiChatAsync(AiSettings settings, IReadOnlyList<AiChatMessage> messages, CancellationToken ct)
    {
        string baseUrl = settings.EndpointUrl.TrimEnd('/');
        string url = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl}/chat/completions"
            : $"{baseUrl}/v1/chat/completions";

        var payload = new
        {
            model = settings.ModelName,
            temperature = settings.Temperature,
            messages = messages.Select(m => new { role = m.Role.ToLowerInvariant(), content = m.Content }).ToArray()
        };

        string body = await PostJsonAsync(url, payload, req =>
        {
            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }, ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msgObj) && msgObj.TryGetProperty("content", out var contentProp))
            {
                return new AiResponse { Success = true, Content = contentProp.GetString() ?? string.Empty, ModelUsed = settings.ModelName };
            }
        }
        return new AiResponse { Success = false, ErrorMessage = "Unexpected OpenAI response format." };
    }

    private async Task<AiResponse> SendAnthropicChatAsync(AiSettings settings, IReadOnlyList<AiChatMessage> messages, CancellationToken ct)
    {
        string url = string.IsNullOrWhiteSpace(settings.EndpointUrl)
            ? "https://api.anthropic.com/v1/messages"
            : $"{settings.EndpointUrl.TrimEnd('/')}/v1/messages";

        string systemText = string.Join("\n", messages.Where(m => m.Role.Equals("system", StringComparison.OrdinalIgnoreCase)).Select(m => m.Content));
        var nonSystem = messages.Where(m => !m.Role.Equals("system", StringComparison.OrdinalIgnoreCase))
            .Select(m => new { role = m.IsUser ? "user" : "assistant", content = m.Content })
            .ToArray();

        var payload = new
        {
            model = settings.ModelName,
            max_tokens = 2048,
            temperature = settings.Temperature,
            system = string.IsNullOrEmpty(systemText) ? null : systemText,
            messages = nonSystem
        };

        string body = await PostJsonAsync(url, payload, req =>
        {
            req.Headers.Add("x-api-key", settings.ApiKey);
            req.Headers.Add("anthropic-version", "2023-06-01");
        }, ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("content", out var contentArr) &&
            contentArr.ValueKind == JsonValueKind.Array &&
            contentArr.GetArrayLength() > 0 &&
            contentArr[0].TryGetProperty("text", out var textProp))
        {
            return new AiResponse { Success = true, Content = textProp.GetString() ?? string.Empty, ModelUsed = settings.ModelName };
        }
        return new AiResponse { Success = false, ErrorMessage = "Unexpected Anthropic response format." };
    }

    private async Task<AiResponse> SendGeminiChatAsync(AiSettings settings, IReadOnlyList<AiChatMessage> messages, CancellationToken ct)
    {
        string baseUrl = string.IsNullOrWhiteSpace(settings.EndpointUrl)
            ? "https://generativelanguage.googleapis.com"
            : settings.EndpointUrl.TrimEnd('/');
        string url = $"{baseUrl}/v1beta/models/{Uri.EscapeDataString(settings.ModelName)}:generateContent?key={Uri.EscapeDataString(settings.ApiKey)}";

        string systemText = string.Join("\n", messages.Where(m => m.Role.Equals("system", StringComparison.OrdinalIgnoreCase)).Select(m => m.Content));
        var contents = messages.Where(m => !m.Role.Equals("system", StringComparison.OrdinalIgnoreCase))
            .Select(m => new
            {
                role = m.IsUser ? "user" : "model",
                parts = new[] { new { text = m.Content } }
            })
            .ToArray();

        var payload = new
        {
            systemInstruction = string.IsNullOrEmpty(systemText) ? null : new { parts = new[] { new { text = systemText } } },
            contents,
            generationConfig = new { temperature = settings.Temperature }
        };

        string body = await PostJsonAsync(url, payload, null, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("candidates", out var cands) &&
            cands.ValueKind == JsonValueKind.Array &&
            cands.GetArrayLength() > 0 &&
            cands[0].TryGetProperty("content", out var contentObj) &&
            contentObj.TryGetProperty("parts", out var parts) &&
            parts.ValueKind == JsonValueKind.Array &&
            parts.GetArrayLength() > 0 &&
            parts[0].TryGetProperty("text", out var textProp))
        {
            return new AiResponse { Success = true, Content = textProp.GetString() ?? string.Empty, ModelUsed = settings.ModelName };
        }
        return new AiResponse { Success = false, ErrorMessage = "Unexpected Gemini response format." };
    }

    private async Task<string> PostJsonAsync(string url, object payload, Action<HttpRequestMessage>? configureHeaders, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        configureHeaders?.Invoke(req);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string responseBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {responseBody}");
        }
        return responseBody;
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

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
