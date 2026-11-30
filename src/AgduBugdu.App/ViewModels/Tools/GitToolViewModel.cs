using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AgduBugdu.Core.Git;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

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
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GitToolViewModel] LoadHistoryAsync failed: {ex.Message}");
        }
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
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GitToolViewModel] SelectCommitAsync failed: {ex.Message}");
        }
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
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GitToolViewModel] LoadBranchesAsync failed: {ex.Message}");
        }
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
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GitToolViewModel] LoadTagsAsync failed: {ex.Message}");
        }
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
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GitToolViewModel] LoadStashesAsync failed: {ex.Message}");
        }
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
