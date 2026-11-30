using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using AgduBugdu.App.Models;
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
        catch (Exception ex)
        {
            Trace.TraceWarning($"[ExplorerToolViewModel] Cannot enumerate workspace '{folderPath}': {ex.Message}");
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
