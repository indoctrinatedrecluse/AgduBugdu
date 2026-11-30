using System;
using System.Collections.ObjectModel;
using AgduBugdu.Plugin.TodoExplorer;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class TodoToolViewModel : Tool
{
    private TodoExplorerViewModel? _model;

    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;
    public event EventHandler<string>? ExportMarkdownRequested;

    [ObservableProperty]
    private string _formattedContent = "Open a workspace folder to view tasks.";

    [ObservableProperty]
    private string _statusSummary = "0 tasks";

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedTagFilter = "ALL";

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
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                UpdateContent();
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(UpdateContent);
        };
        UpdateContent();
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (_model != null)
        {
            _model.SearchQuery = value ?? string.Empty;
            UpdateContent();
        }
    }

    partial void OnSelectedTagFilterChanged(string value)
    {
        if (_model != null)
        {
            _model.SelectedTagFilter = value ?? "ALL";
            UpdateContent();
        }
    }

    public void NotifyFileSaved(string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            _model?.UpdateFile(filePath);
        }
    }

    [RelayCommand]
    public void SetTagFilter(string? tag)
    {
        SelectedTagFilter = string.IsNullOrWhiteSpace(tag) ? "ALL" : tag;
    }

    [RelayCommand]
    public void ExportMarkdown()
    {
        if (_model == null) return;
        ExportMarkdownRequested?.Invoke(this, _model.ToFormattedText());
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
