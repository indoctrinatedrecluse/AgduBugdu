using System;
using System.Collections.ObjectModel;
using System.IO;
using AgduBugdu.Core.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Documents;

public partial class ConflictBlockViewModel : ObservableObject
{
    public int Index { get; init; }
    public string HeaderSummary { get; init; } = string.Empty;
    public string CurrentLabel { get; init; } = string.Empty;
    public string IncomingLabel { get; init; } = string.Empty;
    public string CurrentContent { get; init; } = string.Empty;
    public string? BaseContent { get; init; }
    public string IncomingContent { get; init; } = string.Empty;
    public bool HasBase => BaseContent != null;

    public Action<int, ConflictResolutionChoice>? ResolveAction { get; init; }

    [RelayCommand] public void AcceptCurrent() => ResolveAction?.Invoke(Index, ConflictResolutionChoice.CurrentOurs);
    [RelayCommand] public void AcceptIncoming() => ResolveAction?.Invoke(Index, ConflictResolutionChoice.IncomingTheirs);
    [RelayCommand] public void AcceptBoth() => ResolveAction?.Invoke(Index, ConflictResolutionChoice.BothOursThenTheirs);
}

public partial class DiffDocumentViewModel : Document
{
    [ObservableProperty] private string _leftTitle = "Left";
    [ObservableProperty] private string _rightTitle = "Right";
    [ObservableProperty] private string _leftText = string.Empty;
    [ObservableProperty] private string _rightText = string.Empty;
    [ObservableProperty] private string? _leftFilePath;
    [ObservableProperty] private string? _rightFilePath;

    [ObservableProperty] private bool _isSideBySide = true;
    [ObservableProperty] private string _unifiedDiffText = string.Empty;
    [ObservableProperty] private string _diffSummary = "0 changes";

    [ObservableProperty] private bool _isMergeConflictMode;
    [ObservableProperty] private string? _targetMergeFilePath;
    [ObservableProperty] private string _mergeSourceText = string.Empty;
    [ObservableProperty] private int _remainingConflictsCount;
    [ObservableProperty] private string _mergeStatusText = string.Empty;

    public ObservableCollection<SideBySideDiffRow> DiffRows { get; } = new();
    public ObservableCollection<ConflictBlockViewModel> Conflicts { get; } = new();

    public event EventHandler<(string? FilePath, string ResolvedText)>? MergeApplied;

    public DiffDocumentViewModel()
    {
        Id = $"diff_{Guid.NewGuid():N}";
        Title = "Compare";
    }

    public void LoadComparison(string leftTitle, string leftText, string rightTitle, string rightText, string? leftPath = null, string? rightPath = null)
    {
        IsMergeConflictMode = false;
        LeftTitle = leftTitle;
        RightTitle = rightTitle;
        LeftText = leftText ?? string.Empty;
        RightText = rightText ?? string.Empty;
        LeftFilePath = leftPath;
        RightFilePath = rightPath;
        Title = $"Diff: {leftTitle} ↔ {rightTitle}";
        RecomputeDiff();
    }

    public void LoadMergeConflicts(string title, string sourceText, string? targetFilePath = null)
    {
        IsMergeConflictMode = true;
        TargetMergeFilePath = targetFilePath;
        MergeSourceText = sourceText ?? string.Empty;
        Title = $"Merge Conflicts: {title}";
        RefreshMergeConflicts();
    }

    private void RefreshMergeConflicts()
    {
        Conflicts.Clear();
        var parsed = TextDiffEngine.ParseConflicts(MergeSourceText);
        foreach (var c in parsed)
        {
            Conflicts.Add(new ConflictBlockViewModel
            {
                Index = c.Index,
                HeaderSummary = $"Conflict #{c.Index + 1} (Lines {c.StartLine}–{c.EndLine})",
                CurrentLabel = c.CurrentLabel,
                IncomingLabel = c.IncomingLabel,
                CurrentContent = c.CurrentContent,
                BaseContent = c.BaseContent,
                IncomingContent = c.IncomingContent,
                ResolveAction = ResolveSingleConflict
            });
        }

        RemainingConflictsCount = Conflicts.Count;
        MergeStatusText = RemainingConflictsCount == 0
            ? "✅ All merge conflicts resolved! Click 'Apply & Save' to commit resolution."
            : $"⚠ {RemainingConflictsCount} unresolved merge conflict(s) remaining.";

        // Also show unified/side-by-side preview of resolved buffer vs original
        LeftTitle = "Original with Markers";
        RightTitle = "Resolved Preview";
        LeftText = MergeSourceText;
        RightText = MergeSourceText;
        RecomputeDiff();
    }

    private void ResolveSingleConflict(int conflictIndex, ConflictResolutionChoice choice)
    {
        MergeSourceText = TextDiffEngine.ResolveConflict(MergeSourceText, conflictIndex, choice);
        RefreshMergeConflicts();
    }

    [RelayCommand]
    public void ApplyAndSaveMerge()
    {
        if (!string.IsNullOrEmpty(TargetMergeFilePath))
        {
            File.WriteAllText(TargetMergeFilePath, MergeSourceText);
        }
        MergeApplied?.Invoke(this, (TargetMergeFilePath, MergeSourceText));
        MergeStatusText = "✅ Resolution applied" + (!string.IsNullOrEmpty(TargetMergeFilePath) ? $" and saved to {Path.GetFileName(TargetMergeFilePath)}." : " to active document.");
    }

    [RelayCommand]
    public void RecomputeDiff()
    {
        if (!string.IsNullOrEmpty(LeftFilePath) && File.Exists(LeftFilePath) && !IsMergeConflictMode)
        {
            LeftText = File.ReadAllText(LeftFilePath);
        }
        if (!string.IsNullOrEmpty(RightFilePath) && File.Exists(RightFilePath) && !IsMergeConflictMode)
        {
            RightText = File.ReadAllText(RightFilePath);
        }

        var result = TextDiffEngine.ComputeDiff(LeftTitle, RightTitle, LeftText, RightText);
        DiffRows.Clear();
        foreach (var r in result.Rows)
        {
            DiffRows.Add(r);
        }
        UnifiedDiffText = result.UnifiedDiffText;
        DiffSummary = result.AreIdentical
            ? "Files are identical"
            : $"+{result.AdditionsCount} added  •  -{result.DeletionsCount} removed  •  ~{result.ModificationsCount} modified";
    }

    [RelayCommand]
    public void ToggleViewMode()
    {
        IsSideBySide = !IsSideBySide;
    }

    [RelayCommand]
    public void SwapSides()
    {
        (LeftTitle, RightTitle) = (RightTitle, LeftTitle);
        (LeftText, RightText) = (RightText, LeftText);
        (LeftFilePath, RightFilePath) = (RightFilePath, LeftFilePath);
        Title = $"Diff: {LeftTitle} ↔ {RightTitle}";
        RecomputeDiff();
    }
}
