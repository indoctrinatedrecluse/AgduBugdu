using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using AgduBugdu.Plugin.SqliteExplorer;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class SqliteExplorerToolViewModel : Tool
{
    private SqliteExplorerViewModel? _model;

    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;
    public event EventHandler<(string FileName, string Content)>? ExportDocumentRequested;

    [ObservableProperty]
    private string _databaseName = "No Database Opened";

    [ObservableProperty]
    private string _databasePath = string.Empty;

    [ObservableProperty]
    private string _queryText = "SELECT * FROM sqlite_master LIMIT 50;";

    [ObservableProperty]
    private string _statusMessage = "Ready";

    [ObservableProperty]
    private string _resultFormattedText = "Execute a query or select a table to view data.";

    [ObservableProperty]
    private SqliteTableSchema? _selectedTable;

    public ObservableCollection<SqliteTableSchema> Tables { get; } = new();

    public SqliteExplorerToolViewModel()
    {
        Id = "SqliteExplorer";
        Title = "SQLite Explorer";
    }

    public void AttachModel(SqliteExplorerViewModel model)
    {
        _model = model;
        _model.DatabaseOpened += (s, e) => Avalonia.Threading.Dispatcher.UIThread.Post(SyncFromModel);
        _model.QueryExecuted += (s, e) => Avalonia.Threading.Dispatcher.UIThread.Post(SyncFromModel);
        SyncFromModel();
    }

    public void OpenDatabase(string path)
    {
        if (_model == null) _model = new SqliteExplorerViewModel();
        _model.OpenDatabase(path);
        SyncFromModel();
    }

    [RelayCommand]
    public async Task OpenDatabaseFileAsync()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow?.StorageProvider is not { } storage)
            return;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open SQLite Database",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("SQLite Database") { Patterns = new[] { "*.db", "*.sqlite", "*.sqlite3" } },
                FilePickerFileTypes.All
            }
        });

        if (files.Count > 0)
        {
            OpenDatabase(files[0].Path.LocalPath);
        }
    }

    [RelayCommand]
    public async Task CopyMarkdownResultsAsync()
    {
        if (_model == null) return;
        string md = _model.FormatResultAsMarkdownTable();
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(md);
            StatusMessage = "Copied Markdown table to clipboard.";
        }
    }

    [RelayCommand]
    public void ExportCsvResults()
    {
        if (_model == null) return;
        string csv = _model.FormatResultAsCsv();
        if (!string.IsNullOrEmpty(csv))
        {
            ExportDocumentRequested?.Invoke(this, ("QueryResults.csv", csv));
            StatusMessage = "Exported query results as QueryResults.csv";
        }
    }

    [RelayCommand]
    public async Task RunQueryAsync()
    {
        if (_model == null) _model = new SqliteExplorerViewModel();
        _model.CurrentQueryText = QueryText;
        await _model.ExecuteQueryAsync(QueryText);
        SyncFromModel();
    }

    [RelayCommand]
    public void SelectTable(SqliteTableSchema? table)
    {
        if (table == null || _model == null) return;
        SelectedTable = table;
        QueryText = $"SELECT * FROM \"{table.TableName}\" LIMIT 100;";
        _ = RunQueryAsync();
    }

    private void SyncFromModel()
    {
        if (_model == null) return;

        DatabaseName = _model.DatabaseName;
        DatabasePath = _model.DatabasePath ?? string.Empty;
        StatusMessage = _model.StatusMessage;

        if (_model.LastQueryResult != null)
        {
            ResultFormattedText = _model.FormatResultAsMarkdownTable();
        }

        Tables.Clear();
        foreach (var t in _model.Tables)
        {
            Tables.Add(t);
        }
    }

    [RelayCommand]
    public void ResetSize() => ResetSizeRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void Minimize() => MinimizeRequested?.Invoke(this, EventArgs.Empty);
}
