using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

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
