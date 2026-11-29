using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.App.Models;
using AgduBugdu.Core.Git;
using AgduBugdu.Core.Symbols;
using AgduBugdu.Core.Text;
using AgduBugdu.Infrastructure.Terminal;
using AgduBugdu.Plugin.Debugger;
using AgduBugdu.Plugin.TodoExplorer;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class ExplorerToolViewModel : Tool
{
    [ObservableProperty]
    private string? _currentWorkspacePath;

    [ObservableProperty]
    private string _workspaceName = "NO WORKSPACE";

    [ObservableProperty]
    private bool _hasWorkspace;

    public ObservableCollection<FileSystemItem> RootItems { get; } = new();

    [ObservableProperty]
    private FileSystemItem? _selectedItem;

    public event EventHandler<string>? FileSelected;
    public event EventHandler<string>? MarkdownPreviewRequested;
    public event EventHandler<string>? CsvPreviewRequested;
    public event EventHandler<string>? PdfPreviewRequested;
    public event EventHandler? OpenFolderRequested;
    public event EventHandler<(string LeftPath, string RightPath)>? CompareFilesRequested;

    [ObservableProperty]
    private string? _compareAnchorPath;

    public bool HasCompareAnchor => !string.IsNullOrEmpty(CompareAnchorPath);
    public string CompareWithAnchorHeader => string.IsNullOrEmpty(CompareAnchorPath)
        ? "Compare with Selected"
        : $"Compare with '{Path.GetFileName(CompareAnchorPath)}'";

    public ExplorerToolViewModel()
    {
        Id = "Explorer";
        Title = "Explorer";
    }

    public void LoadFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return;

        CurrentWorkspacePath = folderPath;
        WorkspaceName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).ToUpperInvariant();
        HasWorkspace = true;

        RootItems.Clear();

        try
        {
            var rootDir = new DirectoryInfo(folderPath);

            foreach (var dir in rootDir.GetDirectories())
            {
                if (dir.Attributes.HasFlag(FileAttributes.Hidden) || dir.Name == ".git")
                    continue;

                var item = new FileSystemItem
                {
                    Name = dir.Name,
                    FullPath = dir.FullName,
                    IsDirectory = true
                };
                item.Children.Add(new FileSystemItem { Name = "Loading..." });
                RootItems.Add(item);
            }

            foreach (var file in rootDir.GetFiles())
            {
                if (file.Attributes.HasFlag(FileAttributes.Hidden))
                    continue;

                RootItems.Add(new FileSystemItem
                {
                    Name = file.Name,
                    FullPath = file.FullName,
                    IsDirectory = false
                });
            }
        }
        catch (Exception)
        {
            // Ignore access errors
        }
    }

    [RelayCommand]
    public void OpenFolder()
    {
        OpenFolderRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ItemDoubleClicked(FileSystemItem? item)
    {
        if (item == null)
            return;

        if (item.IsDirectory)
        {
            item.IsExpanded = !item.IsExpanded;
            if (item.IsExpanded)
            {
                item.LoadChildren();
            }
        }
        else
        {
            FileSelected?.Invoke(this, item.FullPath);
        }
    }

    [RelayCommand]
    public void OpenMarkdownPreview(FileSystemItem? item)
    {
        if (item != null && !item.IsDirectory && item.FullPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            MarkdownPreviewRequested?.Invoke(this, item.FullPath);
        }
    }

    [RelayCommand]
    public void OpenCsvPreview(FileSystemItem? item)
    {
        if (item != null && !item.IsDirectory &&
            (item.FullPath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
             item.FullPath.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase)))
        {
            CsvPreviewRequested?.Invoke(this, item.FullPath);
        }
    }

    [RelayCommand]
    public void OpenPdfPreview(FileSystemItem? item)
    {
        if (item != null && !item.IsDirectory && item.FullPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            PdfPreviewRequested?.Invoke(this, item.FullPath);
        }
    }

    [RelayCommand]
    public void SelectForCompare(FileSystemItem? item)
    {
        if (item != null && !item.IsDirectory && File.Exists(item.FullPath))
        {
            CompareAnchorPath = item.FullPath;
            OnPropertyChanged(nameof(HasCompareAnchor));
            OnPropertyChanged(nameof(CompareWithAnchorHeader));
        }
    }

    [RelayCommand]
    public void CompareWithSelected(FileSystemItem? item)
    {
        if (item != null && !item.IsDirectory && !string.IsNullOrEmpty(CompareAnchorPath) && File.Exists(CompareAnchorPath) && File.Exists(item.FullPath))
        {
            CompareFilesRequested?.Invoke(this, (CompareAnchorPath, item.FullPath));
        }
    }
}

public partial class OutputToolViewModel : Tool
{
    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;

    [ObservableProperty]
    private string _outputText = "[System] AgduBugdu IDE initialized.\n[Extensibility] Extension subsystem ready.\n";

    public OutputToolViewModel()
    {
        Id = "Output";
        Title = "Output";
    }

    public void AppendLog(string message, string level = "Info")
    {
        void Action() => OutputText += $"[{DateTime.Now:HH:mm:ss}] [{level}] {message}{Environment.NewLine}";
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Action();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(Action);
        }
    }

    [RelayCommand]
    public void Clear()
    {
        OutputText = string.Empty;
    }

    [RelayCommand]
    public void ResetSize()
    {
        ResetSizeRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void Minimize()
    {
        MinimizeRequested?.Invoke(this, EventArgs.Empty);
    }
}

public partial class TerminalToolViewModel : Tool
{
    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;

    public ObservableCollection<TerminalSessionItem> Sessions { get; } = new();

    [ObservableProperty]
    private TerminalSessionItem? _selectedSession;

    [ObservableProperty]
    private TerminalSessionItem? _splitSession;

    [ObservableProperty]
    private bool _isSplitView;

    [ObservableProperty]
    private bool _isSearchVisible;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private int _searchMatchCount;

    [ObservableProperty]
    private string? _shellProgram;

    [ObservableProperty]
    private string? _shellArguments;

    public string TerminalOutput
    {
        get => SelectedSession?.TerminalOutput ?? string.Empty;
        set
        {
            if (SelectedSession != null)
                SelectedSession.TerminalOutput = value;
            OnPropertyChanged();
        }
    }

    public string CommandInput
    {
        get => SelectedSession?.CommandInput ?? string.Empty;
        set
        {
            if (SelectedSession != null)
                SelectedSession.CommandInput = value;
            OnPropertyChanged();
        }
    }

    public bool IsTuiMode
    {
        get => SelectedSession?.IsTuiMode ?? false;
        set
        {
            if (SelectedSession != null && SelectedSession.IsTuiMode != value)
            {
                SelectedSession.IsTuiMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TuiModeButtonText));
                OnPropertyChanged(nameof(TuiModeButtonBackground));
                OnPropertyChanged(nameof(TuiModeButtonBorder));
            }
        }
    }

    public string TuiModeButtonText => IsTuiMode ? "🎮 TUI: ON" : "🎮 TUI: OFF";
    public string TuiModeButtonBackground => IsTuiMode ? "#065F46" : "#2A2A2D";
    public string TuiModeButtonBorder => IsTuiMode ? "#10B981" : "#444444";

    [RelayCommand]
    public void ToggleTuiMode()
    {
        IsTuiMode = !IsTuiMode;
    }

    [RelayCommand]
    public async Task SendInterruptAsync(string? raw)
    {
        if (SelectedSession == null || string.IsNullOrEmpty(raw)) return;
        string seq = AgduBugdu.Infrastructure.Terminal.TuiKeyTranslator.ResolveTuiAction(raw);
        await SelectedSession.SendRawInputAsync(seq);
    }

    [RelayCommand]
    public async Task SendSplitInterruptAsync(string? raw)
    {
        if (SplitSession == null || string.IsNullOrEmpty(raw)) return;
        string seq = AgduBugdu.Infrastructure.Terminal.TuiKeyTranslator.ResolveTuiAction(raw);
        await SplitSession.SendRawInputAsync(seq);
    }

    public TerminalToolViewModel()
    {
        Id = "Terminal";
        Title = "Terminal";

        var defaultSession = new TerminalSessionItem("PowerShell 1", ShellType.PowerShell);
        defaultSession.IsSelected = true;
        defaultSession.PropertyChanged += OnSessionPropertyChanged;
        Sessions.Add(defaultSession);
        SelectedSession = defaultSession;
    }

    partial void OnSelectedSessionChanged(TerminalSessionItem? oldValue, TerminalSessionItem? newValue)
    {
        if (oldValue != null)
        {
            oldValue.IsSelected = false;
            oldValue.PropertyChanged -= OnSessionPropertyChanged;
        }
        if (newValue != null)
        {
            newValue.IsSelected = true;
            newValue.PropertyChanged += OnSessionPropertyChanged;
        }
        OnPropertyChanged(nameof(TerminalOutput));
        OnPropertyChanged(nameof(CommandInput));
        OnPropertyChanged(nameof(IsTuiMode));
        OnPropertyChanged(nameof(TuiModeButtonText));
        OnPropertyChanged(nameof(TuiModeButtonBackground));
        OnPropertyChanged(nameof(TuiModeButtonBorder));
    }

    private void OnSessionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TerminalSessionItem.IsTuiMode))
        {
            OnPropertyChanged(nameof(IsTuiMode));
            OnPropertyChanged(nameof(TuiModeButtonText));
            OnPropertyChanged(nameof(TuiModeButtonBackground));
            OnPropertyChanged(nameof(TuiModeButtonBorder));
        }
    }

    public void AddSession(ShellType shellType = ShellType.PowerShell, string? customProgram = null, string? workingDir = null)
    {
        int count = Sessions.Count(s => s.ShellType == shellType) + 1;
        string name = shellType switch
        {
            ShellType.PowerShell => "PowerShell",
            ShellType.CommandPrompt => "CMD",
            ShellType.GitBash => "Git Bash",
            ShellType.Wsl => "WSL",
            _ => "Terminal"
        };
        string title = $"{name} {count}";
        var session = new TerminalSessionItem(title, shellType, customProgram, null, workingDir);
        Sessions.Add(session);
        SelectedSession = session;
    }

    [RelayCommand]
    public void AddPowerShell() => AddSession(ShellType.PowerShell);

    [RelayCommand]
    public void AddCommandPrompt() => AddSession(ShellType.CommandPrompt);

    [RelayCommand]
    public void AddGitBash() => AddSession(ShellType.GitBash);

    [RelayCommand]
    public void AddWsl() => AddSession(ShellType.Wsl);

    [RelayCommand]
    public void SelectSession(TerminalSessionItem? session)
    {
        if (session != null)
        {
            SelectedSession = session;
            OnPropertyChanged(nameof(TerminalOutput));
            OnPropertyChanged(nameof(CommandInput));
        }
    }

    [RelayCommand]
    public void CloseSession(TerminalSessionItem? session)
    {
        var target = session ?? SelectedSession;
        if (target == null) return;

        target.Dispose();
        Sessions.Remove(target);

        if (SplitSession == target)
        {
            SplitSession = null;
            IsSplitView = false;
        }

        if (SelectedSession == target)
        {
            SelectedSession = Sessions.LastOrDefault();
        }

        if (Sessions.Count == 0)
        {
            AddSession();
        }

        OnPropertyChanged(nameof(TerminalOutput));
        OnPropertyChanged(nameof(CommandInput));
    }

    [RelayCommand]
    public void ToggleSplitView()
    {
        if (IsSplitView)
        {
            IsSplitView = false;
            SplitSession = null;
        }
        else
        {
            if (Sessions.Count > 1)
            {
                SplitSession = Sessions.FirstOrDefault(s => s != SelectedSession) ?? Sessions.Last();
                IsSplitView = true;
            }
            else
            {
                AddSession(SelectedSession?.ShellType ?? ShellType.PowerShell);
                SplitSession = SelectedSession;
                SelectedSession = Sessions.First();
                IsSplitView = true;
            }
        }
    }

    [RelayCommand]
    public void ToggleSearch()
    {
        IsSearchVisible = !IsSearchVisible;
        if (!IsSearchVisible)
        {
            SearchText = string.Empty;
            SearchMatchCount = 0;
        }
        else
        {
            UpdateSearchMatches();
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        UpdateSearchMatches();
    }

    public void UpdateSearchMatches()
    {
        if (string.IsNullOrEmpty(SearchText) || SelectedSession == null || string.IsNullOrEmpty(SelectedSession.TerminalOutput))
        {
            SearchMatchCount = 0;
            return;
        }

        int count = 0;
        int idx = 0;
        while ((idx = SelectedSession.TerminalOutput.IndexOf(SearchText, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            idx += SearchText.Length;
        }
        SearchMatchCount = count;
    }

    public void Restart(string? workingDirectory = null, string? shellProgram = null, string? arguments = null)
    {
        if (SelectedSession != null)
        {
            SelectedSession.Restart(workingDirectory);
        }
        else
        {
            AddSession(ShellType.PowerShell, shellProgram, workingDirectory);
        }
        OnPropertyChanged(nameof(TerminalOutput));
    }

    [RelayCommand]
    public void ResetSize() => ResetSizeRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void Minimize() => MinimizeRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public async Task SendCommandAsync()
    {
        if (SelectedSession != null)
        {
            await SelectedSession.SendCommandAsync();
            OnPropertyChanged(nameof(TerminalOutput));
            OnPropertyChanged(nameof(CommandInput));
        }
    }

    public async Task ExecuteTextAsync(string text)
    {
        if (SelectedSession == null)
        {
            AddSession();
        }

        if (SelectedSession != null)
        {
            await SelectedSession.ExecuteTextAsync(text);
            OnPropertyChanged(nameof(TerminalOutput));
        }
    }

    [RelayCommand]
    public void ClearTerminal()
    {
        SelectedSession?.Clear();
        OnPropertyChanged(nameof(TerminalOutput));
    }

    public override bool OnClose()
    {
        foreach (var s in Sessions)
        {
            s.Dispose();
        }
        Sessions.Clear();
        return base.OnClose();
    }
}

public partial class TodoToolViewModel : Tool
{
    private TodoExplorerViewModel? _model;

    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;

    [ObservableProperty]
    private string _formattedContent = "Open a workspace folder to view tasks.";

    [ObservableProperty]
    private string _statusSummary = "0 tasks";

    public ObservableCollection<TodoItem> FilteredItems { get; } = new();

    [ObservableProperty]
    private TodoItem? _selectedItem;

    public TodoToolViewModel()
    {
        Id = "TodoExplorer";
        Title = "TODO Tasks";
    }

    public void AttachModel(TodoExplorerViewModel model)
    {
        _model = model;
        _model.TasksChanged += (s, e) =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(UpdateContent);
        };
        UpdateContent();
    }

    [RelayCommand]
    public void OpenSelectedTask(TodoItem? item = null)
    {
        var target = item ?? SelectedItem;
        if (target != null)
        {
            _model?.OpenItem(target);
        }
    }

    [RelayCommand]
    public void Refresh()
    {
        _model?.Refresh();
        UpdateContent();
    }

    [RelayCommand]
    public void ResetSize()
    {
        ResetSizeRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void Minimize()
    {
        MinimizeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateContent()
    {
        if (_model != null)
        {
            StatusSummary = _model.SummaryText;
            FormattedContent = _model.ToFormattedText();
            FilteredItems.Clear();
            foreach (var item in _model.FilteredItems)
            {
                FilteredItems.Add(item);
            }
        }
    }
}

public partial class DebuggerToolViewModel : Tool
{
    private DebuggerViewModel? _model;

    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;

    [ObservableProperty]
    private string _formattedContent = "Debugger ready. Set breakpoints in any file with F9 and press Start (F5).";

    [ObservableProperty]
    private string _statusText = "Idle";

    public DebuggerToolViewModel()
    {
        Id = "Debugger";
        Title = "Run & Debug";
    }

    public void AttachModel(DebuggerViewModel model)
    {
        _model = model;
        _model.StateChanged += (s, e) =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(UpdateContent);
        };
        UpdateContent();
    }

    [RelayCommand]
    public async Task StartOrContinueAsync()
    {
        if (_model != null) await _model.StartOrContinueAsync();
    }

    [RelayCommand]
    public async Task StepOverAsync()
    {
        if (_model != null) await _model.StepOverAsync();
    }

    [RelayCommand]
    public async Task StepIntoAsync()
    {
        if (_model != null) await _model.StepIntoAsync();
    }

    [RelayCommand]
    public async Task PauseAsync()
    {
        if (_model != null) await _model.PauseAsync();
    }

    [RelayCommand]
    public async Task StopAsync()
    {
        if (_model != null) await _model.StopAsync();
    }

    [RelayCommand]
    public async Task RestartAsync()
    {
        if (_model != null) await _model.RestartAsync();
    }

    [RelayCommand]
    public void ClearBreakpoints()
    {
        _model?.ClearBreakpoints();
    }

    [RelayCommand]
    public void ResetSize()
    {
        ResetSizeRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void Minimize()
    {
        MinimizeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateContent()
    {
        if (_model != null)
        {
            StatusText = _model.StatusText;
            FormattedContent = _model.ToFormattedSummary();
        }
    }
}

public class WorkspaceFileGroupItem
{
    public string FilePath { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string FileName => Path.GetFileName(RelativePath);
    public string DirectoryPath => Path.GetDirectoryName(RelativePath) ?? string.Empty;
    public int MatchCount => Matches.Count;
    public bool IsExpanded { get; set; } = true;
    public ObservableCollection<WorkspaceSearchMatch> Matches { get; } = new();
}

public partial class SearchToolViewModel : Tool
{
    private string? _currentWorkspacePath;
    private CancellationTokenSource? _searchCts;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private string _replaceText = string.Empty;

    [ObservableProperty]
    private bool _isReplaceExpanded;

    [ObservableProperty]
    private bool _matchCase;

    [ObservableProperty]
    private bool _wholeWord;

    [ObservableProperty]
    private bool _useRegex;

    [ObservableProperty]
    private string _filesToInclude = string.Empty;

    [ObservableProperty]
    private string _filesToExclude = string.Empty;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _statusSummary = "Enter a search term and press Search";

    public ObservableCollection<WorkspaceFileGroupItem> Results { get; } = new();

    public event EventHandler<WorkspaceSearchMatch>? MatchSelected;

    public SearchToolViewModel()
    {
        Id = "Search";
        Title = "Search";
    }

    public void SetWorkspace(string? path)
    {
        _currentWorkspacePath = path;
    }

    [RelayCommand]
    public void ToggleReplace()
    {
        IsReplaceExpanded = !IsReplaceExpanded;
    }

    [RelayCommand]
    public async Task SearchAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentWorkspacePath) || !Directory.Exists(_currentWorkspacePath))
        {
            StatusSummary = "No workspace folder opened.";
            return;
        }

        if (string.IsNullOrEmpty(Query))
        {
            StatusSummary = "Search query is empty.";
            return;
        }

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        IsSearching = true;
        StatusSummary = "Searching workspace...";
        Results.Clear();

        try
        {
            var options = new WorkspaceSearchOptions(
                Query,
                MatchCase,
                WholeWord,
                UseRegex,
                string.IsNullOrWhiteSpace(FilesToInclude) ? null : FilesToInclude,
                string.IsNullOrWhiteSpace(FilesToExclude) ? null : FilesToExclude
            );

            var summary = await WorkspaceSearchEngine.SearchWorkspaceAsync(_currentWorkspacePath, options, null, ct);

            foreach (var fileResult in summary.FileResults)
            {
                var group = new WorkspaceFileGroupItem
                {
                    FilePath = fileResult.FilePath,
                    RelativePath = fileResult.RelativePath,
                    IsExpanded = true
                };
                foreach (var m in fileResult.Matches)
                {
                    group.Matches.Add(m);
                }
                Results.Add(group);
            }

            StatusSummary = summary.TotalMatchesCount == 0
                ? "No matches found"
                : $"Found {summary.TotalMatchesCount} matches in {summary.MatchingFilesCount} files ({summary.Elapsed.TotalMilliseconds:F0} ms)";
        }
        catch (OperationCanceledException)
        {
            StatusSummary = "Search cancelled.";
        }
        catch (Exception ex)
        {
            StatusSummary = $"Search error: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
        }
    }

    [RelayCommand]
    public async Task ReplaceAllAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentWorkspacePath) || !Directory.Exists(_currentWorkspacePath))
        {
            StatusSummary = "No workspace folder opened.";
            return;
        }

        if (string.IsNullOrEmpty(Query))
            return;

        IsSearching = true;
        StatusSummary = "Replacing across workspace...";

        try
        {
            var options = new WorkspaceSearchOptions(
                Query,
                MatchCase,
                WholeWord,
                UseRegex,
                string.IsNullOrWhiteSpace(FilesToInclude) ? null : FilesToInclude,
                string.IsNullOrWhiteSpace(FilesToExclude) ? null : FilesToExclude
            );

            var (totalReplacements, filesModified) = await WorkspaceSearchEngine.ReplaceAllAcrossWorkspaceAsync(
                _currentWorkspacePath,
                options,
                ReplaceText ?? string.Empty
            );

            StatusSummary = $"Replaced {totalReplacements} occurrences across {filesModified} files.";
            await SearchAsync();
        }
        catch (Exception ex)
        {
            StatusSummary = $"Replace error: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
        }
    }

    [RelayCommand]
    public void Clear()
    {
        Query = string.Empty;
        ReplaceText = string.Empty;
        Results.Clear();
        StatusSummary = "Search cleared.";
    }

    [RelayCommand]
    public void MatchDoubleClicked(WorkspaceSearchMatch? match)
    {
        if (match != null)
        {
            MatchSelected?.Invoke(this, match);
        }
    }
}

public partial class GitToolViewModel : Tool
{
    private readonly IGitService _gitService;
    private string? _currentWorkspacePath;

    [ObservableProperty]
    private string _currentBranch = "detached";

    [ObservableProperty]
    private bool _hasRepository;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = "Ready";

    [ObservableProperty]
    private string _commitMessage = string.Empty;

    [ObservableProperty]
    private string _diffOutput = string.Empty;

    public ObservableCollection<GitFileItem> StagedChanges { get; } = new();
    public ObservableCollection<GitFileItem> Changes { get; } = new();

    public event EventHandler<string>? FileSelected;
    public event EventHandler? StatusRefreshed;

    public GitToolViewModel(IGitService? gitService = null)
    {
        Id = "SourceControl";
        Title = "Source Control";
        _gitService = gitService ?? new GitService();
    }

    public void SetWorkspace(string? path)
    {
        _currentWorkspacePath = path;
        _ = RefreshAllAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentWorkspacePath) || !Directory.Exists(_currentWorkspacePath))
        {
            HasRepository = false;
            CurrentBranch = "none";
            StagedChanges.Clear();
            Changes.Clear();
            StatusText = "No workspace opened";
            return;
        }

        IsBusy = true;
        try
        {
            var status = await _gitService.GetStatusAsync(_currentWorkspacePath);
            HasRepository = status.IsGitRepository;

            if (status.IsGitRepository)
            {
                CurrentBranch = status.CurrentBranch ?? "HEAD";
                StagedChanges.Clear();
                foreach (var f in status.StagedFiles)
                {
                    StagedChanges.Add(f);
                }

                Changes.Clear();
                foreach (var f in status.UnstagedFiles.Concat(status.UntrackedFiles))
                {
                    Changes.Add(f);
                }

                StatusText = $"{status.TotalChangesCount} changes ({CurrentBranch})";
            }
            else
            {
                CurrentBranch = "not a git repo";
                StagedChanges.Clear();
                Changes.Clear();
                StatusText = "Folder is not a Git repository";
            }
            StatusRefreshed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusText = $"Git error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task StageFileAsync(GitFileItem? item)
    {
        if (item == null || string.IsNullOrEmpty(_currentWorkspacePath)) return;
        IsBusy = true;
        try
        {
            await _gitService.StageFileAsync(_currentWorkspacePath, item.RelativePath);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task StageAllAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath)) return;
        IsBusy = true;
        try
        {
            await _gitService.StageAllAsync(_currentWorkspacePath);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task UnstageFileAsync(GitFileItem? item)
    {
        if (item == null || string.IsNullOrEmpty(_currentWorkspacePath)) return;
        IsBusy = true;
        try
        {
            await _gitService.UnstageFileAsync(_currentWorkspacePath, item.RelativePath);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task UnstageAllAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath)) return;
        IsBusy = true;
        try
        {
            await _gitService.UnstageAllAsync(_currentWorkspacePath);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DiscardChangesAsync(GitFileItem? item)
    {
        if (item == null || string.IsNullOrEmpty(_currentWorkspacePath)) return;
        IsBusy = true;
        try
        {
            await _gitService.DiscardChangesAsync(_currentWorkspacePath, item.RelativePath);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [ObservableProperty]
    private int _selectedTabIndex;

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (!HasRepository) return;
        switch (value)
        {
            case 0:
                _ = RefreshAsync();
                break;
            case 1:
                _ = LoadHistoryAsync();
                break;
            case 2:
                _ = LoadBranchesAsync();
                _ = LoadTagsAsync();
                break;
            case 3:
                _ = LoadStashesAsync();
                break;
        }
    }

    [ObservableProperty]
    private bool _isAmendCommit;

    [ObservableProperty]
    private string _newBranchName = string.Empty;

    [ObservableProperty]
    private string _newTagName = string.Empty;

    [ObservableProperty]
    private string _newStashMessage = string.Empty;

    [ObservableProperty]
    private GitLogEntry? _selectedCommit;

    [ObservableProperty]
    private GitCommitDetail? _commitDetail;

    [ObservableProperty]
    private GitFileItem? _selectedFile;

    [ObservableProperty]
    private DiffFileModel? _currentParsedDiff;

    [ObservableProperty]
    private string _currentDiffTitle = "Diff Inspector";

    [ObservableProperty]
    private bool _isSideBySideDiff;

    public ObservableCollection<GitLogEntry> CommitHistory { get; } = new();
    public ObservableCollection<GitBranch> Branches { get; } = new();
    public ObservableCollection<GitTag> Tags { get; } = new();
    public ObservableCollection<GitStash> Stashes { get; } = new();
    public ObservableCollection<DiffLine> DiffLines { get; } = new();

    [RelayCommand]
    public async Task RefreshAllAsync()
    {
        await RefreshAsync();
        if (HasRepository)
        {
            await LoadHistoryAsync();
            await LoadBranchesAsync();
            await LoadTagsAsync();
            await LoadStashesAsync();
        }
    }

    [RelayCommand]
    public async Task LoadHistoryAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        try
        {
            var commits = await _gitService.GetRecentCommitsAsync(_currentWorkspacePath, 30);
            CommitHistory.Clear();
            foreach (var c in commits)
            {
                CommitHistory.Add(c);
            }
        }
        catch { }
    }

    [RelayCommand]
    public async Task SelectCommitAsync(GitLogEntry? commit)
    {
        if (commit == null || string.IsNullOrEmpty(_currentWorkspacePath)) return;
        SelectedCommit = commit;
        try
        {
            CommitDetail = await _gitService.GetCommitDetailAsync(_currentWorkspacePath, commit.Hash);
        }
        catch { }
    }

    [RelayCommand]
    public async Task LoadBranchesAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        try
        {
            var branches = await _gitService.GetBranchesAsync(_currentWorkspacePath);
            Branches.Clear();
            foreach (var b in branches)
            {
                Branches.Add(b);
            }
        }
        catch { }
    }

    [RelayCommand]
    public async Task CreateBranchAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || string.IsNullOrWhiteSpace(NewBranchName)) return;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.CreateBranchAsync(_currentWorkspacePath, NewBranchName.Trim());
            if (ok)
            {
                StatusText = $"Created and switched to branch '{NewBranchName.Trim()}'";
                NewBranchName = string.Empty;
                await RefreshAllAsync();
            }
            else
            {
                StatusText = "Failed to create branch.";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CheckoutBranchAsync(GitBranch? branch)
    {
        if (branch == null || string.IsNullOrEmpty(_currentWorkspacePath) || branch.IsCurrent) return;
        IsBusy = true;
        try
        {
            string name = branch.IsRemote && branch.Name.StartsWith("remotes/origin/")
                ? branch.Name["remotes/origin/".Length..]
                : branch.Name;

            bool ok = await _gitService.CheckoutBranchAsync(_currentWorkspacePath, name);
            if (ok)
            {
                StatusText = $"Switched to branch '{name}'";
                await RefreshAllAsync();
            }
            else
            {
                StatusText = $"Failed to checkout '{name}'";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteBranchAsync(GitBranch? branch)
    {
        if (branch == null || string.IsNullOrEmpty(_currentWorkspacePath) || branch.IsCurrent) return;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.DeleteBranchAsync(_currentWorkspacePath, branch.Name);
            if (ok)
            {
                StatusText = $"Deleted branch '{branch.Name}'";
                await LoadBranchesAsync();
            }
            else
            {
                StatusText = $"Could not delete '{branch.Name}'";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task MergeBranchAsync(GitBranch? branch)
    {
        if (branch == null || string.IsNullOrEmpty(_currentWorkspacePath) || branch.IsCurrent) return;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.MergeBranchAsync(_currentWorkspacePath, branch.Name);
            StatusText = ok ? $"Merged '{branch.Name}' into '{CurrentBranch}'" : "Merge conflict or error occurred.";
            await RefreshAllAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoadTagsAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        try
        {
            var tags = await _gitService.GetTagsAsync(_currentWorkspacePath);
            Tags.Clear();
            foreach (var t in tags)
            {
                Tags.Add(t);
            }
        }
        catch { }
    }

    [RelayCommand]
    public async Task CreateTagAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || string.IsNullOrWhiteSpace(NewTagName)) return;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.CreateTagAsync(_currentWorkspacePath, NewTagName.Trim());
            if (ok)
            {
                StatusText = $"Created tag '{NewTagName.Trim()}'";
                NewTagName = string.Empty;
                await LoadTagsAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteTagAsync(GitTag? tag)
    {
        if (tag == null || string.IsNullOrEmpty(_currentWorkspacePath)) return;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.DeleteTagAsync(_currentWorkspacePath, tag.Name);
            if (ok)
            {
                StatusText = $"Deleted tag '{tag.Name}'";
                await LoadTagsAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoadStashesAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        try
        {
            var stashes = await _gitService.GetStashesAsync(_currentWorkspacePath);
            Stashes.Clear();
            foreach (var s in stashes)
            {
                Stashes.Add(s);
            }
        }
        catch { }
    }

    [RelayCommand]
    public async Task CreateStashAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.StashSaveAsync(_currentWorkspacePath, string.IsNullOrWhiteSpace(NewStashMessage) ? null : NewStashMessage.Trim());
            if (ok)
            {
                StatusText = "Stashed changes.";
                NewStashMessage = string.Empty;
                await RefreshAllAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task PopStashAsync(GitStash? stash)
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        int idx = stash?.Index ?? 0;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.StashPopAsync(_currentWorkspacePath, idx);
            StatusText = ok ? $"Popped stash@{{{idx}}}" : "Stash pop failed.";
            await RefreshAllAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApplyStashAsync(GitStash? stash)
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        int idx = stash?.Index ?? 0;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.StashApplyAsync(_currentWorkspacePath, idx);
            StatusText = ok ? $"Applied stash@{{{idx}}}" : "Stash apply failed.";
            await RefreshAllAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DropStashAsync(GitStash? stash)
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        int idx = stash?.Index ?? 0;
        IsBusy = true;
        try
        {
            bool ok = await _gitService.StashDropAsync(_currentWorkspacePath, idx);
            StatusText = ok ? $"Dropped stash@{{{idx}}}" : "Stash drop failed.";
            await LoadStashesAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task FetchAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        IsBusy = true;
        StatusText = "Fetching remotes...";
        try
        {
            var (ok, msg) = await _gitService.FetchAsync(_currentWorkspacePath);
            StatusText = ok ? "Fetch completed successfully." : $"Fetch error: {msg}";
            await RefreshAllAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task PullAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        IsBusy = true;
        StatusText = "Pulling from origin...";
        try
        {
            var (ok, msg) = await _gitService.PullAsync(_currentWorkspacePath);
            StatusText = ok ? "Pull completed." : $"Pull error: {msg}";
            await RefreshAllAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task PushAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || !HasRepository) return;
        IsBusy = true;
        StatusText = "Pushing to origin...";
        try
        {
            var (ok, msg) = await _gitService.PushAsync(_currentWorkspacePath);
            StatusText = ok ? "Push completed." : $"Push error: {msg}";
            await RefreshAllAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CommitAsync()
    {
        if (string.IsNullOrEmpty(_currentWorkspacePath) || (string.IsNullOrWhiteSpace(CommitMessage) && !IsAmendCommit))
        {
            StatusText = "Please enter a commit message.";
            return;
        }

        if (StagedChanges.Count == 0 && !IsAmendCommit)
        {
            if (Changes.Count > 0)
            {
                await _gitService.StageAllAsync(_currentWorkspacePath);
            }
            else
            {
                StatusText = "Nothing to commit.";
                return;
            }
        }

        IsBusy = true;
        try
        {
            var res = await _gitService.CommitAsync(_currentWorkspacePath, CommitMessage.Trim(), IsAmendCommit);
            if (res.Success)
            {
                CommitMessage = string.Empty;
                DiffOutput = string.Empty;
                DiffLines.Clear();
                IsAmendCommit = false;
                StatusText = $"Committed: {res.CommitHash ?? "OK"}";
                await RefreshAllAsync();
            }
            else
            {
                StatusText = $"Commit failed: {res.Error}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ShowDiffAsync(GitFileItem? item)
    {
        if (item == null || string.IsNullOrEmpty(_currentWorkspacePath)) return;
        SelectedFile = item;
        CurrentDiffTitle = $"Diff: {item.DisplayName}";
        string rawDiff = await _gitService.GetDiffAsync(_currentWorkspacePath, item.RelativePath, item.IsStaged);
        DiffOutput = rawDiff;

        CurrentParsedDiff = _gitService.ParseDiff(rawDiff);
        DiffLines.Clear();
        foreach (var hunk in CurrentParsedDiff.Hunks)
        {
            DiffLines.Add(new DiffLine { Kind = DiffLineKind.HunkHeader, Text = hunk.Header });
            foreach (var line in hunk.Lines)
            {
                DiffLines.Add(line);
            }
        }

        FileSelected?.Invoke(this, item.FilePath);
    }

    [RelayCommand]
    public async Task ShowCommitFileDiffAsync(GitCommitFileChange? fileChange)
    {
        if (fileChange == null || SelectedCommit == null || string.IsNullOrEmpty(_currentWorkspacePath)) return;
        CurrentDiffTitle = $"Diff: {fileChange.Path} ({SelectedCommit.ShortHash})";
        string diff = await _gitService.GetDiffAsync(_currentWorkspacePath, fileChange.Path);
        DiffOutput = diff;

        CurrentParsedDiff = _gitService.ParseDiff(diff);
        DiffLines.Clear();
        foreach (var hunk in CurrentParsedDiff.Hunks)
        {
            DiffLines.Add(new DiffLine { Kind = DiffLineKind.HunkHeader, Text = hunk.Header });
            foreach (var l in hunk.Lines)
            {
                DiffLines.Add(l);
            }
        }
    }
}

public partial class OutlineToolViewModel : Tool
{
    [ObservableProperty]
    private string _activeFileName = "No Document";

    [ObservableProperty]
    private string _filterQuery = string.Empty;

    public ObservableCollection<CodeSymbol> AllSymbols { get; } = new();
    public ObservableCollection<CodeSymbol> FilteredSymbols { get; } = new();

    public event EventHandler<CodeSymbol>? SymbolSelected;

    public OutlineToolViewModel()
    {
        Id = "Outline";
        Title = "Outline";
    }

    public void UpdateSymbols(string? filePath, string? content)
    {
        AllSymbols.Clear();
        FilteredSymbols.Clear();

        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(content))
        {
            ActiveFileName = "No Document";
            return;
        }

        ActiveFileName = Path.GetFileName(filePath);
        var parsed = CodeSymbolParser.ParseSymbols(content, filePath);
        foreach (var sym in parsed)
        {
            AllSymbols.Add(sym);
        }

        ApplyFilter();
    }

    partial void OnFilterQueryChanged(string value)
    {
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        FilteredSymbols.Clear();
        string q = (FilterQuery ?? string.Empty).Trim().ToLowerInvariant();

        foreach (var sym in AllSymbols)
        {
            if (string.IsNullOrEmpty(q) ||
                sym.Name.ToLowerInvariant().Contains(q) ||
                sym.Kind.ToString().ToLowerInvariant().Contains(q) ||
                sym.Signature.ToLowerInvariant().Contains(q))
            {
                FilteredSymbols.Add(sym);
            }
        }
    }

    [RelayCommand]
    public void SelectSymbol(CodeSymbol? symbol)
    {
        if (symbol != null)
        {
            SymbolSelected?.Invoke(this, symbol);
        }
    }
}

