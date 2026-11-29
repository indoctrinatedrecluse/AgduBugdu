using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Ai;
using AgduBugdu.Core.Lsp;
using AgduBugdu.Infrastructure.Ai;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using Microsoft.Extensions.AI;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class AiChatToolViewModel : Tool, IDisposable
{
    private readonly IAiService _aiService;
    private CancellationTokenSource? _activeCts;
    private AntigravityAcpClient? _acpClient;
    private string? _acpWorkspaceRoot;
    private bool _suppressPresetSync;

    public IReadOnlyList<AiProviderPreset> Providers => AiProviderCatalog.All;
    public ObservableCollection<AiChatMessage> Messages { get; } = new();

    [ObservableProperty] private AiProviderPreset _selectedProviderPreset = AiProviderCatalog.GetPreset(AiProviderKind.Ollama);
    [ObservableProperty] private string _promptInput = string.Empty;
    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private bool _isCompacting;
    [ObservableProperty] private bool _includeActiveFile = true;
    [ObservableProperty] private bool _includeWorkspaceContext = true;
    [ObservableProperty] private string _providerSummary = "Ollama: qwen2.5-coder:7b";
    [ObservableProperty] private string _tokenBudgetSummary = "0 tokens";
    [ObservableProperty] private string _statusBannerText = string.Empty;

    // Antigravity ACP detection / missing CLI / login setup card state
    [ObservableProperty] private bool _showAntigravitySetupCard;
    [ObservableProperty] private AgyInstallStatus _agyStatus = new();
    [ObservableProperty] private string _agySetupHeadline = "Google Antigravity CLI (`agy`) Not Installed";
    [ObservableProperty] private string _agySetupDescription = string.Empty;
    [ObservableProperty] private string _copyFeedbackText = string.Empty;

    public bool IsAntigravityMode => SelectedProviderPreset.Kind == AiProviderKind.AntigravityAcp;
    public bool ShowByokFooterControls => !IsAntigravityMode;
    public bool HasStatusBanner => !string.IsNullOrWhiteSpace(StatusBannerText);
    public bool HasCopyFeedback => !string.IsNullOrWhiteSpace(CopyFeedbackText);

    public Func<AiSettings>? GetSettingsFunc { get; set; }
    public Action<AiSettings>? SaveSettingsAction { get; set; }
    public Func<(string FilePath, string FullText, string SelectedText)?>? GetActiveDocumentContextFunc { get; set; }
    public Func<string?>? GetWorkspaceRootFunc { get; set; }
    public Func<IReadOnlyList<LspDiagnostic>>? GetDiagnosticsFunc { get; set; }
    public Func<string?, AgyInstallStatus>? DetectAgyFunc { get; set; }

    public event EventHandler<string>? InsertCodeRequested;
    public event EventHandler? OpenAiSettingsRequested;

    public AiChatToolViewModel(IAiService? aiService = null)
    {
        Id = "AiChat";
        Title = "AI Assistant";
        _aiService = aiService ?? new AiService();
        Messages.CollectionChanged += (_, _) => UpdateTokenBudget();
        RefreshProviderBadge();
    }

    partial void OnSelectedProviderPresetChanged(AiProviderPreset value)
    {
        OnPropertyChanged(nameof(IsAntigravityMode));
        OnPropertyChanged(nameof(ShowByokFooterControls));

        if (_suppressPresetSync) return;

        var settings = GetSettingsFunc?.Invoke();
        if (settings != null && settings.Provider != value.Kind)
        {
            var prevPreset = AiProviderCatalog.GetPreset(settings.Provider);
            settings.Provider = value.Kind;

            if (string.IsNullOrWhiteSpace(settings.EndpointUrl) || settings.EndpointUrl == prevPreset.DefaultEndpoint)
                settings.EndpointUrl = value.DefaultEndpoint;

            if (string.IsNullOrWhiteSpace(settings.ModelName) || settings.ModelName == prevPreset.DefaultModel)
                settings.ModelName = value.DefaultModel;

            SaveSettingsAction?.Invoke(settings);
        }

        RefreshProviderBadge();
    }

    partial void OnStatusBannerTextChanged(string value) => OnPropertyChanged(nameof(HasStatusBanner));
    partial void OnCopyFeedbackTextChanged(string value) => OnPropertyChanged(nameof(HasCopyFeedback));

    public void RefreshProviderBadge()
    {
        var s = GetSettingsFunc?.Invoke() ?? new AiSettings();

        _suppressPresetSync = true;
        try
        {
            SelectedProviderPreset = AiProviderCatalog.GetPreset(s.Provider);
        }
        finally
        {
            _suppressPresetSync = false;
        }

        OnPropertyChanged(nameof(IsAntigravityMode));
        OnPropertyChanged(nameof(ShowByokFooterControls));

        if (s.Provider == AiProviderKind.AntigravityAcp)
        {
            var detector = DetectAgyFunc ?? (p => AntigravityAcpClient.DetectAgyInstallation(p));
            AgyStatus = detector(s.CustomAgyPath);
            ProviderSummary = AgyStatus.IsInstalled
                ? "Google Antigravity (agy acp Ready)"
                : "Google Antigravity (CLI Not Detected)";

            if (!AgyStatus.IsInstalled)
            {
                ShowAntigravitySetupCard = true;
                AgySetupHeadline = "Google Antigravity CLI (`agy`) Not Detected";
                AgySetupDescription =
                    "Antigravity subscription mode connects natively via `agy acp` using your signed-in local Antigravity CLI. " +
                    "Install `agy` using the command below, sign in once, and click Reload.";
            }
            else
            {
                ShowAntigravitySetupCard = false;
                StatusBannerText = string.Empty;
            }
        }
        else
        {
            ShowAntigravitySetupCard = false;
            DisposeAcpClient();
            string model = string.IsNullOrWhiteSpace(s.ModelName)
                ? AiProviderCatalog.GetPreset(s.Provider).DefaultModel
                : s.ModelName;
            ProviderSummary = $"{SelectedProviderPreset.DisplayName}: {model}";
        }

        UpdateTokenBudget();
    }

    public void UpdateTokenBudget()
    {
        var s = GetSettingsFunc?.Invoke() ?? new AiSettings();
        if (s.Provider == AiProviderKind.AntigravityAcp)
        {
            TokenBudgetSummary = "Managed by agy acp session";
            return;
        }

        int tokens = TokenBudgetManager.CountConversationTokens(Messages, s.ModelName);
        TokenBudgetSummary = $"~{tokens:N0} / {Math.Max(1000, s.MaxContextTokens):N0} tokens";
    }

    [RelayCommand]
    public async Task ReloadAntigravityAsync()
    {
        CopyFeedbackText = string.Empty;
        StatusBannerText = "Checking for Google Antigravity CLI (`agy`)...";

        var s = GetSettingsFunc?.Invoke() ?? new AiSettings();
        var detector = DetectAgyFunc ?? (p => AntigravityAcpClient.DetectAgyInstallation(p));
        AgyStatus = detector(s.CustomAgyPath);

        if (!AgyStatus.IsInstalled)
        {
            ShowAntigravitySetupCard = true;
            AgySetupHeadline = "Google Antigravity CLI (`agy`) Still Not Found";
            AgySetupDescription =
                "AgduBugdu checked your PATH and standard install folders. If you just installed `agy`, restart AgduBugdu or verify the installation in a terminal, then click Reload again.";
            StatusBannerText = AgyStatus.StatusSummary;
            ProviderSummary = "Google Antigravity (CLI Not Detected)";
            return;
        }

        DisposeAcpClient();
        StatusBannerText = $"Detected {AgyStatus.ExecutablePath}. Connecting via `agy acp`...";

        try
        {
            string wsRoot = ResolveWorkspaceOrCurrentDir();
            var client = AntigravityAcpClient.StartProcess(AgyStatus.ExecutablePath!, wsRoot);
            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            bool ok = await client.InitializeAndStartSessionAsync(wsRoot, connectCts.Token).ConfigureAwait(false);

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ok)
                {
                    _acpClient = client;
                    _acpWorkspaceRoot = wsRoot;
                    ShowAntigravitySetupCard = false;
                    StatusBannerText = string.Empty;
                    ProviderSummary = $"Google Antigravity ({client.AgentTitle ?? "ACP Connected"})";
                }
                else
                {
                    _ = client.DisposeAsync();
                    ShowAntigravitySetupCard = true;
                    AgySetupHeadline = "Antigravity ACP Session Could Not Start";
                    AgySetupDescription = "The `agy` binary was found, but initializing `agy acp` did not return a session ID. Open a terminal and run `agy` to verify you are signed in, then click Reload.";
                    StatusBannerText = "ACP initialization returned no active session.";
                }
            });
        }
        catch (Exception ex)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                ShowAntigravitySetupCard = true;
                AgySetupHeadline = "Antigravity CLI Detected — Setup / Login Needed";
                AgySetupDescription = $"Connection error: {ex.Message}\n\nMake sure you have signed in by running `agy` in a terminal, then click Reload.";
                StatusBannerText = ex.Message;
            });
        }
    }

    [RelayCommand]
    public async Task CopyPrimaryInstallAsync()
    {
        if (string.IsNullOrWhiteSpace(AgyStatus.PrimaryInstallCommand)) return;
        await SetClipboardTextAsync(AgyStatus.PrimaryInstallCommand);
        CopyFeedbackText = "✓ Primary install command copied to clipboard";
    }

    [RelayCommand]
    public async Task CopyAlternateInstallAsync()
    {
        if (string.IsNullOrWhiteSpace(AgyStatus.AlternateInstallCommand)) return;
        await SetClipboardTextAsync(AgyStatus.AlternateInstallCommand);
        CopyFeedbackText = "✓ Alternate install command copied to clipboard";
    }

    [RelayCommand]
    public void SwitchToByok()
    {
        SelectedProviderPreset = AiProviderCatalog.GetPreset(AiProviderKind.OpenAi);
        OpenAiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public async Task SendMessageAsync()
    {
        if (IsSending || string.IsNullOrWhiteSpace(PromptInput)) return;

        var settings = GetSettingsFunc?.Invoke() ?? new AiSettings();
        if (settings.Provider == AiProviderKind.AntigravityAcp)
        {
            var detector = DetectAgyFunc ?? (p => AntigravityAcpClient.DetectAgyInstallation(p));
            AgyStatus = detector(settings.CustomAgyPath);
            if (!AgyStatus.IsInstalled)
            {
                RefreshProviderBadge();
                return;
            }
        }

        string userPrompt = PromptInput.Trim();
        PromptInput = string.Empty;
        StatusBannerText = string.Empty;

        Messages.Add(new AiChatMessage { Role = "user", Content = userPrompt });
        var assistantMsg = new AiChatMessage { Role = "assistant", Content = string.Empty };
        Messages.Add(assistantMsg);

        IsSending = true;
        _activeCts?.Cancel();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        try
        {
            string enrichedPrompt = BuildEnrichedUserPrompt(userPrompt);

            if (settings.Provider == AiProviderKind.AntigravityAcp)
            {
                await SendViaAntigravityAcpAsync(enrichedPrompt, assistantMsg, ct).ConfigureAwait(false);
            }
            else
            {
                await SendViaMeaiAsync(settings, enrichedPrompt, assistantMsg, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (string.IsNullOrWhiteSpace(assistantMsg.Content))
                    assistantMsg.Content = "_Generation stopped._";
            });
        }
        catch (Exception ex)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                assistantMsg.Content = $"⚠ Error: {ex.Message}";
            });
        }
        finally
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsSending = false;
                UpdateTokenBudget();
            });
        }
    }

    private async Task SendViaAntigravityAcpAsync(string prompt, AiChatMessage assistantMsg, CancellationToken ct)
    {
        string wsRoot = ResolveWorkspaceOrCurrentDir();

        if (_acpClient == null || !_acpClient.IsInitialized || !string.Equals(_acpWorkspaceRoot, wsRoot, StringComparison.Ordinal))
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                assistantMsg.ToolActivity = "Connecting to `agy acp` session...");

            DisposeAcpClient();
            var client = AntigravityAcpClient.StartProcess(AgyStatus.ExecutablePath!, wsRoot);
            bool ok = await client.InitializeAndStartSessionAsync(wsRoot, ct).ConfigureAwait(false);
            if (!ok)
            {
                await client.DisposeAsync();
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ShowAntigravitySetupCard = true;
                    AgySetupHeadline = "Antigravity ACP Session Failed to Initialize";
                    AgySetupDescription = "Run `agy` in a terminal to verify sign-in, then click Reload Antigravity.";
                    assistantMsg.Content = "⚠ Could not initialize `agy acp` session. Follow the Antigravity setup instructions above and click Reload.";
                });
                return;
            }

            _acpClient = client;
            _acpWorkspaceRoot = wsRoot;
        }

        var resp = await _acpClient.SendPromptAsync(
            prompt,
            onTextDelta: delta => Avalonia.Threading.Dispatcher.UIThread.Post(() => assistantMsg.Content += delta),
            onThoughtDelta: delta => Avalonia.Threading.Dispatcher.UIThread.Post(() => assistantMsg.Thoughts += delta),
            onToolEvent: tool => Avalonia.Threading.Dispatcher.UIThread.Post(() => assistantMsg.ToolActivity = tool),
            ct: ct).ConfigureAwait(false);

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            assistantMsg.ToolActivity = string.Empty;
            if (!resp.Success)
            {
                string err = resp.ErrorMessage ?? "Unknown Antigravity ACP error.";
                assistantMsg.Content = $"⚠ {err}";
                if (err.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("login", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("sign in", StringComparison.OrdinalIgnoreCase))
                {
                    ShowAntigravitySetupCard = true;
                    AgySetupHeadline = "Antigravity Sign-In Required";
                    AgySetupDescription = err;
                }
            }
            else if (string.IsNullOrWhiteSpace(assistantMsg.Content))
            {
                assistantMsg.Content = resp.Content;
            }
        });
    }

    private async Task SendViaMeaiAsync(AiSettings settings, string enrichedUserPrompt, AiChatMessage assistantMsg, CancellationToken ct)
    {
        // Auto-compact prior messages if history exceeds configured context budget
        var historySnapshot = Messages.Take(Math.Max(0, Messages.Count - 2)).ToList();
        if (TokenBudgetManager.ShouldCompact(historySnapshot, settings))
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                StatusBannerText = "Auto-compacting older conversation messages...");

            var compacted = await _aiService.CompactHistoryAsync(settings, historySnapshot, ct).ConfigureAwait(false);
            if (compacted.Count > 0 && compacted.Count < historySnapshot.Count)
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var latestUser = Messages[^2];
                    var latestAssistant = Messages[^1];
                    Messages.Clear();
                    foreach (var m in compacted) Messages.Add(m);
                    Messages.Add(latestUser);
                    Messages.Add(latestAssistant);
                    StatusBannerText = $"Compacted context from {historySnapshot.Count} to {compacted.Count} messages.";
                });
            }
        }

        var payloadMessages = new List<AiChatMessage>
        {
            new()
            {
                Role = "system",
                Content = "You are AgduBugdu's embedded coding assistant. Give concise, accurate, idiomatic software engineering answers. Use workspace tools when available instead of guessing file contents."
            }
        };

        foreach (var msg in Messages.Take(Math.Max(0, Messages.Count - 2)))
        {
            if (!string.IsNullOrWhiteSpace(msg.Content))
                payloadMessages.Add(msg);
        }

        payloadMessages.Add(new AiChatMessage { Role = "user", Content = enrichedUserPrompt });

        IList<AITool>? tools = null;
        if (settings.EnableWorkspaceTools && IncludeWorkspaceContext)
        {
            string? wsRoot = GetWorkspaceRootFunc?.Invoke();
            if (!string.IsNullOrEmpty(wsRoot) && Directory.Exists(wsRoot))
            {
                tools = new WorkspaceAiTools(() => GetWorkspaceRootFunc?.Invoke(), GetDiagnosticsFunc).CreateTools();
            }
        }

        var resp = await _aiService.ChatStreamAsync(
            settings,
            payloadMessages,
            tools,
            onTextDelta: delta => Avalonia.Threading.Dispatcher.UIThread.Post(() => assistantMsg.Content += delta),
            onThoughtDelta: delta => Avalonia.Threading.Dispatcher.UIThread.Post(() => assistantMsg.Thoughts += delta),
            onToolStatus: status => Avalonia.Threading.Dispatcher.UIThread.Post(() => assistantMsg.ToolActivity = status),
            ct: ct).ConfigureAwait(false);

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            assistantMsg.ToolActivity = string.Empty;
            if (!resp.Success)
            {
                assistantMsg.Content = $"⚠ Error: {resp.ErrorMessage ?? "Unknown AI request failure"}";
            }
            else if (string.IsNullOrWhiteSpace(assistantMsg.Content) && !string.IsNullOrWhiteSpace(resp.Content))
            {
                assistantMsg.Content = resp.Content;
            }
        });
    }

    private string BuildEnrichedUserPrompt(string userPrompt)
    {
        var contextSb = new StringBuilder();
        if (IncludeActiveFile)
        {
            var docCtx = GetActiveDocumentContextFunc?.Invoke();
            if (docCtx.HasValue)
            {
                var (path, fullText, sel) = docCtx.Value;
                string name = string.IsNullOrEmpty(path) ? "Untitled" : path;
                if (!string.IsNullOrEmpty(sel))
                {
                    contextSb.AppendLine($"Active Selection in `{name}`:");
                    contextSb.AppendLine("```");
                    contextSb.AppendLine(sel.Length > 5000 ? sel[..5000] : sel);
                    contextSb.AppendLine("```");
                }
                else if (!string.IsNullOrEmpty(fullText))
                {
                    contextSb.AppendLine($"Active File (`{name}`):");
                    contextSb.AppendLine("```");
                    contextSb.AppendLine(fullText.Length > 8000 ? fullText[..8000] : fullText);
                    contextSb.AppendLine("```");
                }
            }
        }

        return contextSb.Length > 0 ? $"{contextSb}\nRequest:\n{userPrompt}" : userPrompt;
    }

    [RelayCommand]
    public async Task CompactHistoryAsync()
    {
        if (IsSending || IsCompacting || Messages.Count < 4) return;
        var settings = GetSettingsFunc?.Invoke() ?? new AiSettings();
        if (settings.Provider == AiProviderKind.AntigravityAcp) return;

        IsCompacting = true;
        StatusBannerText = "Summarizing conversation history...";
        try
        {
            var snapshot = Messages.ToList();
            var compacted = await _aiService.CompactHistoryAsync(settings, snapshot).ConfigureAwait(false);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                Messages.Clear();
                foreach (var msg in compacted) Messages.Add(msg);
                StatusBannerText = $"Compacted {snapshot.Count} messages → {compacted.Count}.";
                UpdateTokenBudget();
            });
        }
        catch (Exception ex)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                StatusBannerText = $"Compaction failed: {ex.Message}");
        }
        finally
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => IsCompacting = false);
        }
    }

    [RelayCommand]
    public void StopGeneration()
    {
        _activeCts?.Cancel();
        if (_acpClient != null)
        {
            DisposeAcpClient();
        }
        IsSending = false;
    }

    [RelayCommand]
    public void ClearHistory()
    {
        Messages.Clear();
        StatusBannerText = string.Empty;
        DisposeAcpClient();
        UpdateTokenBudget();
    }

    [RelayCommand]
    public void InsertCodeReply(AiChatMessage? message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.Content)) return;
        string code = AiService.StripMarkdownCodeFences(message.Content);
        int fenceStart = message.Content.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            int nl = message.Content.IndexOf('\n', fenceStart);
            int fenceEnd = nl >= 0 ? message.Content.IndexOf("```", nl + 1, StringComparison.Ordinal) : -1;
            if (nl >= 0 && fenceEnd > nl)
            {
                code = message.Content.Substring(nl + 1, fenceEnd - nl - 1).Trim('\r', '\n');
            }
        }
        InsertCodeRequested?.Invoke(this, code);
    }

    [RelayCommand]
    public async Task CopyReplyAsync(AiChatMessage? message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.Content)) return;
        await SetClipboardTextAsync(message.Content);
        StatusBannerText = "✓ Reply copied to clipboard";
    }

    [RelayCommand]
    public void OpenSettings()
    {
        OpenAiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private string ResolveWorkspaceOrCurrentDir()
    {
        string? ws = GetWorkspaceRootFunc?.Invoke();
        return !string.IsNullOrWhiteSpace(ws) && Directory.Exists(ws)
            ? ws
            : Environment.CurrentDirectory;
    }

    private void DisposeAcpClient()
    {
        if (_acpClient != null)
        {
            _ = _acpClient.DisposeAsync();
            _acpClient = null;
            _acpWorkspaceRoot = null;
        }
    }

    private static async Task SetClipboardTextAsync(string text)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var clipboard = desktop.MainWindow?.Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(text);
            }
        }
    }

    public void Dispose()
    {
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        DisposeAcpClient();
    }
}
