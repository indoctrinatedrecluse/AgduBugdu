using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AgduBugdu.Core.Ai;

public enum AiProviderKind
{
    Ollama,
    OpenAiCompatible,
    Anthropic,
    Gemini
}

public sealed class AiSettings
{
    public AiProviderKind Provider { get; set; } = AiProviderKind.Ollama;
    public string EndpointUrl { get; set; } = "http://localhost:11434";
    public string ModelName { get; set; } = "qwen2.5-coder:7b";
    public string ApiKey { get; set; } = string.Empty;
    public bool EnableGhostText { get; set; } = false;
    public double Temperature { get; set; } = 0.2;

    public AiSettings Clone() => new()
    {
        Provider = Provider,
        EndpointUrl = EndpointUrl,
        ModelName = ModelName,
        ApiKey = ApiKey,
        EnableGhostText = EnableGhostText,
        Temperature = Temperature
    };
}

public sealed class AiChatMessage
{
    public string Role { get; set; } = "user"; // "system", "user", "assistant"
    public string Content { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.Now;

    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsAssistant => string.Equals(Role, "assistant", StringComparison.OrdinalIgnoreCase);
    public string RoleLabel => IsUser ? "You" : "AI Assistant";
    public string BubbleBackground => IsUser ? "#1E3A8A" : "#27272A";
}

public sealed class AiResponse
{
    public bool Success { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public string ModelUsed { get; set; } = string.Empty;
}

public interface IAiService : IDisposable
{
    Task<AiResponse> ChatAsync(AiSettings settings, IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default);
    Task<AiResponse> CompleteInlineAsync(AiSettings settings, string filePath, string prefixText, string suffixText, CancellationToken ct = default);
    Task<AiResponse> EditCodeAsync(AiSettings settings, string filePath, string selectedCode, string instruction, CancellationToken ct = default);
    Task<(bool Success, List<string> Models, string? ErrorMessage)> ListModelsAsync(AiSettings settings, CancellationToken ct = default);
}
