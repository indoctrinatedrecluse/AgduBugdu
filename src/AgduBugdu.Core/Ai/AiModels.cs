using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.AI;

namespace AgduBugdu.Core.Ai;

public enum AiProviderKind
{
    Ollama,
    OpenAi,
    Gemini,
    OpenRouter,
    DeepSeek,
    Anthropic,
    OpenAiCompatible,
    AntigravityAcp
}

public enum AiOperationMode
{
    /// <summary>
    /// Reads and file writes allowed automatically; shell/terminal commands ask explicit user approval.
    /// </summary>
    Default,

    /// <summary>
    /// Reads allowed; both file writes and shell commands ask explicit user approval.
    /// </summary>
    ReadOnly,

    /// <summary>
    /// YOLO / Turbo mode: reads, writes, and commands are all pre-approved automatically.
    /// </summary>
    Turbo
}

public sealed record AiOperationModeOption(AiOperationMode Mode, string Label, string Description);

public static class AiOperationModeCatalog
{
    public static IReadOnlyList<AiOperationModeOption> All { get; } = new[]
    {
        new AiOperationModeOption(AiOperationMode.Default, "🛡️ Default (Writes OK, Ask Cmd)", "Reads and file writes run automatically; shell commands ask for approval."),
        new AiOperationModeOption(AiOperationMode.Turbo, "⚡ Turbo / YOLO (All Pre-Approved)", "Reads, file writes, and shell commands execute automatically without prompting."),
        new AiOperationModeOption(AiOperationMode.ReadOnly, "🔒 Safe (Read-Only / Ask All)", "Only reads run automatically; writes and commands prompt for confirmation.")
    };

    public static AiOperationModeOption GetOption(AiOperationMode mode)
    {
        foreach (var opt in All)
        {
            if (opt.Mode == mode) return opt;
        }
        return All[0];
    }
}

public enum AiToolKind
{
    Read,
    Write,
    Command
}

public sealed class AiRunActionItem
{
    public AiToolKind Kind { get; set; }
    public string Target { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public bool Approved { get; set; }
    public bool Succeeded { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public sealed class AiToolApprovalRequest
{
    public AiToolKind Kind { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string Source { get; set; } = "AI Tool";
}

public sealed class AiChatSessionSummary
{
    public string SessionId { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string Title { get; set; } = "Untitled Chat";
    public string WorkspaceName { get; set; } = string.Empty;
    public string ProviderBucket { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public int MessageCount { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public string LastActionSummary { get; set; } = string.Empty;
    public string DisplayTime => UpdatedAtUtc.ToLocalTime().ToString("MMM d, HH:mm");
    public string Subtitle => $"{MessageCount} msg{(MessageCount == 1 ? "" : "s")} • {DisplayTime}";
}

public sealed record AiProviderPreset(
    AiProviderKind Kind,
    string DisplayName,
    string DefaultEndpoint,
    string DefaultModel,
    bool RequiresApiKey,
    bool RequiresEndpoint,
    bool IsSubscriptionCli = false);

public static class AiProviderCatalog
{
    public static IReadOnlyList<AiProviderPreset> All { get; } = new[]
    {
        new AiProviderPreset(AiProviderKind.AntigravityAcp, "Google Antigravity (Subscription via agy)", "", "Antigravity Default", RequiresApiKey: false, RequiresEndpoint: false, IsSubscriptionCli: true),
        new AiProviderPreset(AiProviderKind.OpenAi, "OpenAI (BYOK)", "https://api.openai.com/v1", "gpt-4o", RequiresApiKey: true, RequiresEndpoint: false),
        new AiProviderPreset(AiProviderKind.Gemini, "Google AI Studio / Gemini (BYOK)", "", "gemini-2.5-flash", RequiresApiKey: true, RequiresEndpoint: false),
        new AiProviderPreset(AiProviderKind.OpenRouter, "OpenRouter (BYOK)", "https://openrouter.ai/api/v1", "anthropic/claude-sonnet-4", RequiresApiKey: true, RequiresEndpoint: false),
        new AiProviderPreset(AiProviderKind.DeepSeek, "DeepSeek (BYOK)", "https://api.deepseek.com", "deepseek-chat", RequiresApiKey: true, RequiresEndpoint: false),
        new AiProviderPreset(AiProviderKind.Anthropic, "Anthropic Claude (BYOK)", "", "claude-sonnet-4-20250514", RequiresApiKey: true, RequiresEndpoint: false),
        new AiProviderPreset(AiProviderKind.Ollama, "Ollama (Local Models)", "http://localhost:11434", "qwen2.5-coder:7b", RequiresApiKey: false, RequiresEndpoint: true),
        new AiProviderPreset(AiProviderKind.OpenAiCompatible, "Custom OpenAI-Compatible", "http://localhost:1234/v1", "local-model", RequiresApiKey: false, RequiresEndpoint: true)
    };

    public static AiProviderPreset GetPreset(AiProviderKind kind)
    {
        foreach (var p in All)
        {
            if (p.Kind == kind) return p;
        }
        return All[0];
    }
}

public sealed class AiSettings
{
    public AiProviderKind Provider { get; set; } = AiProviderKind.Ollama;
    public string EndpointUrl { get; set; } = "http://localhost:11434";
    public string ModelName { get; set; } = "qwen2.5-coder:7b";
    public string ApiKey { get; set; } = string.Empty;
    public string CustomAgyPath { get; set; } = string.Empty;
    public AiOperationMode OperationMode { get; set; } = AiOperationMode.Default;
    public bool IncludeHistoryContext { get; set; } = true;
    public bool EnableGhostText { get; set; } = false;
    public bool EnableWorkspaceTools { get; set; } = true;
    public bool EnableAutoCompaction { get; set; } = true;
    public int MaxContextTokens { get; set; } = 32000;
    public int CompactionTargetMessages { get; set; } = 12;
    public double Temperature { get; set; } = 0.2;

    public AiSettings Clone() => new()
    {
        Provider = Provider,
        EndpointUrl = EndpointUrl,
        ModelName = ModelName,
        ApiKey = ApiKey,
        CustomAgyPath = CustomAgyPath,
        OperationMode = OperationMode,
        IncludeHistoryContext = IncludeHistoryContext,
        EnableGhostText = EnableGhostText,
        EnableWorkspaceTools = EnableWorkspaceTools,
        EnableAutoCompaction = EnableAutoCompaction,
        MaxContextTokens = MaxContextTokens,
        CompactionTargetMessages = CompactionTargetMessages,
        Temperature = Temperature
    };
}

public sealed partial class AiChatMessage : ObservableObject
{
    [ObservableProperty] private string _role = "user"; // "system", "user", "assistant"
    [ObservableProperty] private string _content = string.Empty;
    [ObservableProperty] private string _thoughts = string.Empty;
    [ObservableProperty] private string _toolActivity = string.Empty;
    [ObservableProperty] private string _actionSummaryText = string.Empty;
    [ObservableProperty] private string _modelBadge = string.Empty;
    [ObservableProperty] private DateTime _timestamp = DateTime.Now;

    public ObservableCollection<AiMarkdownBlock> RenderedBlocks { get; } = new();

    public bool IsUser => string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);
    public bool IsAssistant => string.Equals(Role, "assistant", StringComparison.OrdinalIgnoreCase);
    public bool HasThoughts => !string.IsNullOrWhiteSpace(Thoughts);
    public bool HasToolActivity => !string.IsNullOrWhiteSpace(ToolActivity);
    public bool HasActionSummary => !string.IsNullOrWhiteSpace(ActionSummaryText);
    public bool HasModelBadge => !string.IsNullOrWhiteSpace(ModelBadge);
    public string RoleLabel => IsUser ? "You" : "AI Assistant";
    public string TimestampText => Timestamp.ToString("HH:mm");
    public string BubbleBackground => IsUser ? "#1E293B" : "#232329";
    public string BubbleBorder => IsUser ? "#3B82F6" : "#3F3F46";

    partial void OnContentChanged(string value) => SyncRenderedBlocks(value);
    partial void OnThoughtsChanged(string value) => OnPropertyChanged(nameof(HasThoughts));
    partial void OnToolActivityChanged(string value) => OnPropertyChanged(nameof(HasToolActivity));
    partial void OnActionSummaryTextChanged(string value) => OnPropertyChanged(nameof(HasActionSummary));
    partial void OnModelBadgeChanged(string value) => OnPropertyChanged(nameof(HasModelBadge));
    partial void OnRoleChanged(string value)
    {
        OnPropertyChanged(nameof(IsUser));
        OnPropertyChanged(nameof(IsAssistant));
        OnPropertyChanged(nameof(RoleLabel));
        OnPropertyChanged(nameof(BubbleBackground));
        OnPropertyChanged(nameof(BubbleBorder));
    }

    public void SyncRenderedBlocks(string? text = null)
    {
        var parsed = AiMarkdownParser.ParseBlocks(text ?? Content);
        RenderedBlocks.Clear();
        foreach (var block in parsed)
        {
            RenderedBlocks.Add(block);
        }
    }
}

public sealed class AiResponse
{
    public bool Success { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public string ModelUsed { get; set; } = string.Empty;
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
}

public sealed class AgyInstallStatus
{
    public bool IsInstalled { get; set; }
    public string? ExecutablePath { get; set; }
    public string StatusSummary { get; set; } = string.Empty;
    public string PrimaryInstallCommand { get; set; } = string.Empty;
    public string AlternateInstallCommand { get; set; } = string.Empty;
    public string SetupInstructions { get; set; } = string.Empty;
}

public interface IAiService : IDisposable
{
    Task<AiResponse> ChatAsync(
        AiSettings settings,
        IReadOnlyList<AiChatMessage> messages,
        IList<AITool>? tools = null,
        CancellationToken ct = default);

    Task<AiResponse> ChatStreamAsync(
        AiSettings settings,
        IReadOnlyList<AiChatMessage> messages,
        IList<AITool>? tools = null,
        Action<string>? onTextDelta = null,
        Action<string>? onThoughtDelta = null,
        Action<string>? onToolStatus = null,
        CancellationToken ct = default);

    Task<AiResponse> CompleteInlineAsync(
        AiSettings settings,
        string filePath,
        string prefixText,
        string suffixText,
        CancellationToken ct = default);

    Task<AiResponse> EditCodeAsync(
        AiSettings settings,
        string filePath,
        string selectedCode,
        string instruction,
        CancellationToken ct = default);

    Task<List<AiChatMessage>> CompactHistoryAsync(
        AiSettings settings,
        IReadOnlyList<AiChatMessage> messages,
        CancellationToken ct = default);

    int CountTokens(string text, string? modelId = null);

    Task<(bool Success, List<string> Models, string? ErrorMessage)> ListModelsAsync(
        AiSettings settings,
        CancellationToken ct = default);
}
