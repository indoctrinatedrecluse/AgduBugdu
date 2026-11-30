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
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using Microsoft.Extensions.AI;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class AiChatToolViewModel : Tool, IDisposable
{
    private readonly IAiService _aiService;
    private readonly AiChatHistoryService _historyService;
    private readonly object _approvalLock = new();

    private CancellationTokenSource? _activeCts;
    private AntigravityAcpClient? _acpClient;
    private string? _acpWorkspaceRoot;
    private IList<AITool>? _cachedTools;
    private string? _cachedToolsRoot;
    private AiActionTracker? _activeRunTracker;
    private TaskCompletionSource<bool>? _pendingApprovalTcs;
    private string _currentSessionId = Guid.NewGuid().ToString("N");
    private string? _loadedWorkspaceRoot;
    private string? _loadedBucketName;
    private bool _suppressPresetSync;
    private bool _suppressModeSync;

    public IReadOnlyList<AiProviderPreset> Providers => AiProviderCatalog.All;
    public IReadOnlyList<AiOperationModeOption> OperationModes => AiOperationModeCatalog.All;
    public ObservableCollection<AiChatMessage> Messages { get; } = new();
    public ObservableCollection<AiChatSessionSummary> ArchivedSessions { get; } = new();

    [ObservableProperty] private AiProviderPreset _selectedProviderPreset = AiProviderCatalog.GetPreset(AiProviderKind.Ollama);
    [ObservableProperty] private AiOperationModeOption _selectedOperationModeOption = AiOperationModeCatalog.GetOption(AiOperationMode.Default);
    [ObservableProperty] private string _promptInput = string.Empty;
    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private bool _isCompacting;
    [ObservableProperty] private bool _includeActiveFile = true;
    [ObservableProperty] private bool _includeWorkspaceContext = true;
    [ObservableProperty] private bool _includeHistoryContext = true;
    [ObservableProperty] private string _providerSummary = "Ollama: qwen2.5-coder:7b";
    [ObservableProperty] private string _workspaceScopeLabel = "Global Scratchpad";
    [ObservableProperty] private string _tokenBudgetSummary = "0 tokens";
    [ObservableProperty] private string _statusBannerText = string.Empty;

    // Workspace-scoped archived history panel
    [ObservableProperty] private bool _isHistoryDrawerOpen;
    [ObservableProperty] private string _historyEmptyText = "No archived chats for this workspace yet.";

    // Pending operation-mode confirmation banner (Commands in Default mode; Writes+Commands in ReadOnly mode)
    [ObservableProperty] private bool _hasPendingApproval;
    [ObservableProperty] private AiToolApprovalRequest? _pendingApprovalRequest;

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
    public bool HasArchivedSessions => ArchivedSessions.Count > 0;
    public string ActiveModeBadge => SelectedOperationModeOption.Label;

    public Func<AiSettings>? GetSettingsFunc { get; set; }
    public Action<AiSettings>? SaveSettingsAction { get; set; }
    public Func<(string FilePath, string FullText, string SelectedText)?>? GetActiveDocumentContextFunc { get; set; }
    public Func<string?>? GetWorkspaceRootFunc { get; set; }
    public Func<IReadOnlyList<LspDiagnostic>>? GetDiagnosticsFunc { get; set; }
    public Func<string?, AgyInstallStatus>? DetectAgyFunc { get; set; }

    public event EventHandler<string>? InsertCodeRequested;
    public event EventHandler? OpenAiSettingsRequested;

    public AiChatToolViewModel(IAiService? aiService = null, AiChatHistoryService? historyService = null)
    {
        Id = "AiChat";
        Title = "AI Assistant";
        _aiService = aiService ?? new AiService();
        _historyService = historyService ?? new AiChatHistoryService();
        Messages.CollectionChanged += (_, _) => UpdateTokenBudget();
        ArchivedSessions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasArchivedSessions));
        RefreshProviderBadge();
    }

    partial void OnSelectedProviderPresetChanged(AiProviderPreset value)
    {
        OnPropertyChanged(nameof(IsAntigravityMode));
        OnPropertyChanged(nameof(ShowByokFooterControls));

        if (_suppressPresetSync) return;

        // Archive/save current bucket session before switching provider/model bucket
        SaveCurrentBucketSession(isArchived: true);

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
        LoadLatestWorkspaceSessionIfNeeded(forceReload: true);
    }

    partial void OnSelectedOperationModeOptionChanged(AiOperationModeOption value)
    {
        OnPropertyChanged(nameof(ActiveModeBadge));
        if (_suppressModeSync || value == null) return;

        var settings = GetSettingsFunc?.Invoke();
        if (settings != null && settings.OperationMode != value.Mode)
        {
            settings.OperationMode = value.Mode;
            SaveSettingsAction?.Invoke(settings);
        }
    }

    partial void OnStatusBannerTextChanged(string value) => OnPropertyChanged(nameof(HasStatusBanner));
    partial void OnCopyFeedbackTextChanged(string value) => OnPropertyChanged(nameof(HasCopyFeedback));

    /// <summary>
    /// Called whenever the active workspace folder opens or changes.
    /// Archives the previous workspace's chat safely and opens the latest archived chat ONLY from the new workspace.
    /// </summary>
    public void OnWorkspaceChanged(string? newWorkspaceRoot)
    {
        if (string.Equals(_loadedWorkspaceRoot, newWorkspaceRoot, StringComparison.OrdinalIgnoreCase))
            return;

        // Save previous workspace conversation cleanly before switching
        SaveCurrentBucketSession(isArchived: true);
        CancelPendingApproval(false);
        DisposeAcpClient();
        _cachedTools = null;
        _cachedToolsRoot = null;

        _loadedWorkspaceRoot = newWorkspaceRoot;
        WorkspaceScopeLabel = AiChatHistoryService.ResolveWorkspaceBucketName(newWorkspaceRoot);
        LoadLatestWorkspaceSessionIfNeeded(forceReload: true);
    }

    public void RefreshProviderBadge()
    {
        var s = GetSettingsFunc?.Invoke() ?? new AiSettings();

        _suppressPresetSync = true;
        _suppressModeSync = true;
        try
        {
            SelectedProviderPreset = AiProviderCatalog.GetPreset(s.Provider);
            SelectedOperationModeOption = AiOperationModeCatalog.GetOption(s.OperationMode);
            IncludeHistoryContext = s.IncludeHistoryContext;
        }
        finally
        {
            _suppressPresetSync = false;
            _suppressModeSync = false;
        }

        string? wsRoot = GetWorkspaceRootFunc?.Invoke() ?? _loadedWorkspaceRoot;
        _loadedWorkspaceRoot = wsRoot;
        WorkspaceScopeLabel = AiChatHistoryService.ResolveWorkspaceBucketName(wsRoot);

        OnPropertyChanged(nameof(IsAntigravityMode));
        OnPropertyChanged(nameof(ShowByokFooterControls));
        OnPropertyChanged(nameof(ActiveModeBadge));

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
                if (StatusBannerText.Contains("Antigravity", StringComparison.OrdinalIgnoreCase))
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

        // If the model/provider bucket changed (e.g. from Settings modal), sync workspace history to that bucket
        string newBucket = AiChatHistoryService.ResolveProviderBucketName(s);
        if (_loadedBucketName != null && !string.Equals(_loadedBucketName, newBucket, StringComparison.OrdinalIgnoreCase))
        {
            LoadLatestWorkspaceSessionIfNeeded(forceReload: true);
        }
        else if (_loadedBucketName == null)
        {
            LoadLatestWorkspaceSessionIfNeeded(forceReload: false);
        }

        UpdateTokenBudget();
    }

    private void LoadLatestWorkspaceSessionIfNeeded(bool forceReload)
    {
        var s = GetSettingsFunc?.Invoke() ?? new AiSettings();
        string? wsRoot = GetWorkspaceRootFunc?.Invoke() ?? _loadedWorkspaceRoot;
        string bucket = AiChatHistoryService.ResolveProviderBucketName(s);

        if (!forceReload && string.Equals(_loadedBucketName, bucket, StringComparison.OrdinalIgnoreCase))
            return;

        _loadedBucketName = bucket;
        Messages.Clear();

        var latest = _historyService.LoadLatestSession(wsRoot, s);
        if (latest.HasValue)
        {
            _currentSessionId = latest.Value.SessionId;
            foreach (var msg in latest.Value.Messages)
            {
                Messages.Add(msg);
            }
            StatusBannerText = $"Loaded workspace history ({Messages.Count} messages in {WorkspaceScopeLabel} / {bucket}).";
        }
        else
        {
            _currentSessionId = Guid.NewGuid().ToString("N");
        }

        RefreshArchivedSessionsList();
        UpdateTokenBudget();
    }

    public void RefreshArchivedSessionsList()
    {
        var s = GetSettingsFunc?.Invoke() ?? new AiSettings();
        string? wsRoot = GetWorkspaceRootFunc?.Invoke() ?? _loadedWorkspaceRoot;
        var list = _historyService.ListSessions(wsRoot, s);

        ArchivedSessions.Clear();
        foreach (var item in list)
        {
            ArchivedSessions.Add(item);
        }

        HistoryEmptyText = list.Count == 0
            ? $"No archived chats yet for '{WorkspaceScopeLabel}' ({AiChatHistoryService.ResolveProviderBucketName(s)})."
            : string.Empty;
    }

    [RelayCommand]
    public void StartNewChat()
    {
        if (IsSending) return;

        if (Messages.Count > 0)
        {
            SaveCurrentBucketSession(isArchived: true);
        }

        Messages.Clear();
        _currentSessionId = Guid.NewGuid().ToString("N");
        DisposeAcpClient();
        IsHistoryDrawerOpen = false;
        RefreshArchivedSessionsList();
        StatusBannerText = "Archived previous chat and started a fresh session.";
        UpdateTokenBudget();
    }

    [RelayCommand]
    public void ToggleHistoryDrawer()
    {
        IsHistoryDrawerOpen = !IsHistoryDrawerOpen;
        if (IsHistoryDrawerOpen)
        {
            RefreshArchivedSessionsList();
        }
    }

    [RelayCommand]
    public void OpenArchivedSession(AiChatSessionSummary? summary)
    {
        if (summary == null || IsSending) return;

        if (Messages.Count > 0 && !string.Equals(_currentSessionId, summary.SessionId, StringComparison.OrdinalIgnoreCase))
        {
            SaveCurrentBucketSession(isArchived: true);
        }

        var loaded = _historyService.LoadSessionByPath(summary.FilePath);
        if (!loaded.HasValue)
        {
            StatusBannerText = "Unable to load selected archived session.";
            return;
        }

        Messages.Clear();
        _currentSessionId = loaded.Value.SessionId;
        foreach (var msg in loaded.Value.Messages)
        {
            Messages.Add(msg);
        }

        DisposeAcpClient();
        IsHistoryDrawerOpen = false;
        StatusBannerText = $"Restored '{summary.Title}' ({Messages.Count} messages).";
        UpdateTokenBudget();
    }

    [RelayCommand]
    public void DeleteArchivedSession(AiChatSessionSummary? summary)
    {
        if (summary == null) return;
        if (_historyService.DeleteSession(summary.FilePath))
        {
            if (string.Equals(_currentSessionId, summary.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                Messages.Clear();
                _currentSessionId = Guid.NewGuid().ToString("N");
            }
            RefreshArchivedSessionsList();
            StatusBannerText = $"Deleted archived session '{summary.Title}'.";
        }
    }

    [RelayCommand]
    public void ApprovePendingTool() => ResolvePendingApproval(true);

    [RelayCommand]
    public void DenyPendingTool() => ResolvePendingApproval(false);

    [RelayCommand]
    public void ApproveAndSwitchToTurbo()
    {
        SelectedOperationModeOption = AiOperationModeCatalog.GetOption(AiOperationMode.Turbo);
        ResolvePendingApproval(true);
    }

    private Task<bool> RequestToolApprovalAsync(AiToolApprovalRequest request)
    {
        TaskCompletionSource<bool> tcs;
        lock (_approvalLock)
        {
            _pendingApprovalTcs?.TrySetResult(false);
            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingApprovalTcs = tcs;
        }

        PostUi(() =>
        {
            PendingApprovalRequest = request;
            HasPendingApproval = true;
        });

        return tcs.Task;
    }

    private void ResolvePendingApproval(bool approved)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_approvalLock)
        {
            tcs = _pendingApprovalTcs;
            _pendingApprovalTcs = null;
        }

        PostUi(() =>
        {
            HasPendingApproval = false;
            PendingApprovalRequest = null;
        });

        tcs?.TrySetResult(approved);
    }

    private void CancelPendingApproval(bool result) => ResolvePendingApproval(result);

    public void UpdateTokenBudget()
    {
        var s = GetSettingsFunc?.Invoke() ?? new AiSettings();
        if (s.Provider == AiProviderKind.AntigravityAcp)
        {
            TokenBudgetSummary = $"agy acp • {Messages.Count} msg(s)";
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
            var client = StartConfiguredAcpClient(AgyStatus.ExecutablePath!, wsRoot);
            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            bool ok = await client.InitializeAndStartSessionAsync(wsRoot, connectCts.Token).ConfigureAwait(false);

            await InvokeUiAsync(() =>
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
            await InvokeUiAsync(() =>
            {
                ShowAntigravitySetupCard = true;
                AgySetupHeadline = "Antigravity CLI Detected — Setup / Login Needed";
                AgySetupDescription = $"Connection error: {ex.Message}\n\nMake sure you have signed in by running `agy` in a terminal, then click Reload.";
                StatusBannerText = ex.Message;
            });
        }
    }

    private AntigravityAcpClient StartConfiguredAcpClient(string exePath, string wsRoot)
    {
        var client = AntigravityAcpClient.StartProcess(exePath, wsRoot);
        client.GetOperationMode = () => GetSettingsFunc?.Invoke().OperationMode ?? SelectedOperationModeOption.Mode;
        client.RequestApprovalAsync = RequestToolApprovalAsync;
        return client;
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
        settings.OperationMode = SelectedOperationModeOption.Mode;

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
        IsHistoryDrawerOpen = false;

        bool isFirstTurnInSession = Messages.Count == 0;
        var userMsg = new AiChatMessage { Role = "user", Content = userPrompt };
        var assistantMsg = new AiChatMessage
        {
            Role = "assistant",
            ModelBadge = settings.Provider == AiProviderKind.AntigravityAcp
                ? "Antigravity"
                : (string.IsNullOrWhiteSpace(settings.ModelName) ? settings.Provider.ToString() : settings.ModelName),
            Content = string.Empty
        };

        Messages.Add(userMsg);
        Messages.Add(assistantMsg);

        // Enforce runtime length cap (~half truncation when huge)
        EnforceActiveMessagesLimit();

        IsSending = true;
        _activeCts?.Cancel();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        _activeRunTracker = new AiActionTracker();

        try
        {
            string enrichedPrompt = BuildEnrichedUserPrompt(userPrompt, settings, isFirstTurnInSession);

            if (settings.Provider == AiProviderKind.AntigravityAcp)
            {
                await SendViaAntigravityAcpAsync(enrichedPrompt, assistantMsg, _activeRunTracker, ct).ConfigureAwait(false);
            }
            else
            {
                await SendViaMeaiAsync(settings, enrichedPrompt, assistantMsg, _activeRunTracker, ct).ConfigureAwait(false);
            }

            string runSummary = _activeRunTracker.BuildWriteAndCommandSummary();
            if (!string.IsNullOrWhiteSpace(runSummary))
            {
                await InvokeUiAsync(() => assistantMsg.ActionSummaryText = runSummary);
            }
        }
        catch (OperationCanceledException)
        {
            await InvokeUiAsync(() =>
            {
                if (string.IsNullOrWhiteSpace(assistantMsg.Content))
                    assistantMsg.Content = "_Generation stopped._";
            });
        }
        catch (Exception ex)
        {
            await InvokeUiAsync(() =>
            {
                assistantMsg.Content = $"⚠ Error: {ex.Message}";
            });
        }
        finally
        {
            CancelPendingApproval(false);
            await InvokeUiAsync(() =>
            {
                IsSending = false;
                SaveCurrentBucketSession(isArchived: false);
                RefreshArchivedSessionsList();
                UpdateTokenBudget();
            });
        }
    }

    private async Task SendViaAntigravityAcpAsync(
        string prompt,
        AiChatMessage assistantMsg,
        AiActionTracker tracker,
        CancellationToken ct)
    {
        string wsRoot = ResolveWorkspaceOrCurrentDir();

        if (_acpClient == null || !_acpClient.IsInitialized || !string.Equals(_acpWorkspaceRoot, wsRoot, StringComparison.Ordinal))
        {
            await InvokeUiAsync(() => assistantMsg.ToolActivity = "Connecting to `agy acp` session...");

            DisposeAcpClient();
            var client = StartConfiguredAcpClient(AgyStatus.ExecutablePath!, wsRoot);
            bool ok = await client.InitializeAndStartSessionAsync(wsRoot, ct).ConfigureAwait(false);
            if (!ok)
            {
                await client.DisposeAsync();
                await InvokeUiAsync(() =>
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

        _acpClient.ActiveRunTracker = tracker;

        var resp = await _acpClient.SendPromptAsync(
            prompt,
            onTextDelta: delta => PostUi(() => assistantMsg.Content += delta),
            onThoughtDelta: delta => PostUi(() => assistantMsg.Thoughts += delta),
            onToolEvent: tool => PostUi(() => assistantMsg.ToolActivity = tool),
            ct: ct).ConfigureAwait(false);

        _acpClient.ActiveRunTracker = null;

        await InvokeUiAsync(() =>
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

    private async Task SendViaMeaiAsync(
        AiSettings settings,
        string enrichedUserPrompt,
        AiChatMessage assistantMsg,
        AiActionTracker tracker,
        CancellationToken ct)
    {
        // Auto-compact prior messages if history exceeds configured context budget
        var historySnapshot = Messages.Take(Math.Max(0, Messages.Count - 2)).ToList();
        if (TokenBudgetManager.ShouldCompact(historySnapshot, settings))
        {
            await InvokeUiAsync(() => StatusBannerText = "Auto-compacting older conversation messages...");

            var compacted = await _aiService.CompactHistoryAsync(settings, historySnapshot, ct).ConfigureAwait(false);
            if (compacted.Count > 0 && compacted.Count < historySnapshot.Count)
            {
                await InvokeUiAsync(() =>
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
                Content =
                    "You are AgduBugdu's embedded coding assistant. Give accurate, idiomatic software engineering help formatted in clean Markdown. " +
                    "Use workspace tools (`read_workspace_file`, `list_workspace_files`, `search_workspace`, `get_active_diagnostics`, `write_workspace_file`, `edit_workspace_file`, `run_workspace_command`) when appropriate instead of guessing."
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
            string? wsRoot = GetWorkspaceRootFunc?.Invoke() ?? _loadedWorkspaceRoot;
            if (!string.IsNullOrEmpty(wsRoot) && Directory.Exists(wsRoot))
            {
                if (_cachedTools == null || !string.Equals(_cachedToolsRoot, wsRoot, StringComparison.Ordinal))
                {
                    _cachedTools = new WorkspaceAiTools(
                        () => GetWorkspaceRootFunc?.Invoke() ?? _loadedWorkspaceRoot,
                        GetDiagnosticsFunc,
                        () => GetSettingsFunc?.Invoke().OperationMode ?? SelectedOperationModeOption.Mode,
                        RequestToolApprovalAsync,
                        () => _activeRunTracker).CreateTools();
                    _cachedToolsRoot = wsRoot;
                }
                tools = _cachedTools;
            }
        }

        var resp = await _aiService.ChatStreamAsync(
            settings,
            payloadMessages,
            tools,
            onTextDelta: delta => PostUi(() => assistantMsg.Content += delta),
            onThoughtDelta: delta => PostUi(() => assistantMsg.Thoughts += delta),
            onToolStatus: status => PostUi(() => assistantMsg.ToolActivity = status),
            ct: ct).ConfigureAwait(false);

        await InvokeUiAsync(() =>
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

    private string BuildEnrichedUserPrompt(string userPrompt, AiSettings settings, bool includePriorHistoryContext)
    {
        var contextSb = new StringBuilder();

        if (includePriorHistoryContext && settings.IncludeHistoryContext && IncludeHistoryContext)
        {
            string? wsRoot = GetWorkspaceRootFunc?.Invoke() ?? _loadedWorkspaceRoot;
            string priorCtx = _historyService.BuildConservativeHistoryContext(wsRoot, settings, _currentSessionId);
            if (!string.IsNullOrWhiteSpace(priorCtx))
            {
                contextSb.AppendLine(priorCtx);
                contextSb.AppendLine();
            }
        }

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
            await InvokeUiAsync(() =>
            {
                Messages.Clear();
                foreach (var msg in compacted) Messages.Add(msg);
                SaveCurrentBucketSession(isArchived: false);
                StatusBannerText = $"Compacted {snapshot.Count} messages → {compacted.Count}.";
                UpdateTokenBudget();
            });
        }
        catch (Exception ex)
        {
            await InvokeUiAsync(() => StatusBannerText = $"Compaction failed: {ex.Message}");
        }
        finally
        {
            await InvokeUiAsync(() => IsCompacting = false);
        }
    }

    [RelayCommand]
    public void StopGeneration()
    {
        CancelPendingApproval(false);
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
        if (Messages.Count > 0)
        {
            SaveCurrentBucketSession(isArchived: true);
        }
        Messages.Clear();
        _currentSessionId = Guid.NewGuid().ToString("N");
        StatusBannerText = string.Empty;
        DisposeAcpClient();
        RefreshArchivedSessionsList();
        UpdateTokenBudget();
    }

    [RelayCommand]
    public void InsertCodeReply(AiChatMessage? message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.Content)) return;
        var firstCodeBlock = message.RenderedBlocks.OfType<AiMarkdownCodeBlock>().FirstOrDefault();
        string code = firstCodeBlock != null ? firstCodeBlock.Code : AiService.StripMarkdownCodeFences(message.Content);
        InsertCodeRequested?.Invoke(this, code);
    }

    [RelayCommand]
    public void InsertCodeBlock(AiMarkdownCodeBlock? block)
    {
        if (block == null || string.IsNullOrWhiteSpace(block.Code)) return;
        InsertCodeRequested?.Invoke(this, block.Code);
    }

    [RelayCommand]
    public async Task CopyCodeBlockAsync(AiMarkdownCodeBlock? block)
    {
        if (block == null || string.IsNullOrWhiteSpace(block.Code)) return;
        await SetClipboardTextAsync(block.Code);
        StatusBannerText = $"✓ Copied {block.LanguageLabel} snippet to clipboard";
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

    public void SaveCurrentBucketSession(bool isArchived)
    {
        if (Messages.Count == 0) return;
        var s = GetSettingsFunc?.Invoke() ?? new AiSettings();
        string? wsRoot = GetWorkspaceRootFunc?.Invoke() ?? _loadedWorkspaceRoot;
        _historyService.SaveSession(wsRoot, s, _currentSessionId, Messages.ToList(), isArchived);
    }

    private void EnforceActiveMessagesLimit()
    {
        var truncated = AiChatHistoryService.TruncateIfOversized(Messages.ToList());
        if (truncated.Count < Messages.Count)
        {
            Messages.Clear();
            foreach (var m in truncated) Messages.Add(m);
        }
    }

    private string ResolveWorkspaceOrCurrentDir()
    {
        string? ws = GetWorkspaceRootFunc?.Invoke() ?? _loadedWorkspaceRoot;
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

    private static void PostUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private static Task InvokeUiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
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
        SaveCurrentBucketSession(isArchived: false);
        CancelPendingApproval(false);
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        DisposeAcpClient();
    }
}
