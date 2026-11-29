using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AgduBugdu.App.Docking;
using AgduBugdu.App.Themes;
using AgduBugdu.App.ViewModels.Documents;
using AgduBugdu.App.ViewModels.Tools;
using AgduBugdu.Core;
using AgduBugdu.Core.Git;
using AgduBugdu.Core.Licensing;
using AgduBugdu.Core.Session;
using AgduBugdu.Core.Snippets;
using AgduBugdu.Core.Text;
using AgduBugdu.Extensibility;
using AgduBugdu.Extensibility.Registries;
using AgduBugdu.Infrastructure.History;
using AgduBugdu.Infrastructure.Licensing;
using AgduBugdu.Infrastructure.Session;
using AgduBugdu.Infrastructure.Updates;
using AgduBugdu.Plugin.Cpp;
using AgduBugdu.Plugin.CSharp;
using AgduBugdu.Plugin.DataGridLive;
using AgduBugdu.Plugin.Debugger;
using AgduBugdu.Plugin.Go;
using AgduBugdu.Plugin.Java;
using AgduBugdu.Plugin.MarkdownLive;
using AgduBugdu.Plugin.PdfLive;
using AgduBugdu.Plugin.Python;
using AgduBugdu.Plugin.Rust;
using AgduBugdu.Plugin.RestClient;
using AgduBugdu.Plugin.HexViewer;
using AgduBugdu.Plugin.SqliteExplorer;
using AgduBugdu.Plugin.ColorPicker;
using AgduBugdu.Core.Settings;
using AgduBugdu.Core.Keymap;
using AgduBugdu.Core.Ai;
using AgduBugdu.Core.Lsp;
using AgduBugdu.Infrastructure.Ai;
using AgduBugdu.Infrastructure.Lsp;
using AgduBugdu.Infrastructure.Settings;
using AgduBugdu.Plugin.TodoExplorer;
using AgduBugdu.PluginContracts;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace AgduBugdu.App.ViewModels;

public class AppWorkspaceService : IWorkspaceService
{
    private readonly Action<string> _openFolderAction;
    public string? CurrentDirectory { get; private set; }
    public event EventHandler<WorkspaceChangedEventArgs>? WorkspaceChanged;

    public AppWorkspaceService(Action<string> openFolderAction)
    {
        _openFolderAction = openFolderAction;
    }

    public void OpenFolder(string folderPath)
    {
        CurrentDirectory = folderPath;
        WorkspaceChanged?.Invoke(this, new WorkspaceChangedEventArgs(folderPath));
        _openFolderAction(folderPath);
    }

    public void SetWorkspaceDirect(string folderPath)
    {
        CurrentDirectory = folderPath;
        WorkspaceChanged?.Invoke(this, new WorkspaceChangedEventArgs(folderPath));
    }
}

public class AppEditorService : IEditorService
{
    private readonly Action<string, int, int> _openFileAction;
    private readonly Func<EditorDocumentViewModel?> _getActiveDocument;
    private readonly Action<string?, string?> _newDocumentAction;

    public string? ActiveDocumentPath { get; private set; }
    public int? ActiveLine { get; private set; } = 1;
    public int? ActiveColumn { get; private set; } = 1;

    public event EventHandler<DocumentEventArgs>? DocumentOpened;
    public event EventHandler<DocumentEventArgs>? DocumentSaved;
    public event EventHandler<DocumentEventArgs>? DocumentClosed;
    public event EventHandler<LineNavigationEventArgs>? LineNavigationRequested;

    public AppEditorService(
        Action<string, int, int> openFileAction,
        Func<EditorDocumentViewModel?> getActiveDocument,
        Action<string?, string?> newDocumentAction)
    {
        _openFileAction = openFileAction;
        _getActiveDocument = getActiveDocument;
        _newDocumentAction = newDocumentAction;
    }

    public void OpenFile(string filePath)
    {
        OpenFile(filePath, 1, 1);
    }

    public void OpenFile(string filePath, int line, int column = 1)
    {
        _openFileAction(filePath, line, column);
        LineNavigationRequested?.Invoke(this, new LineNavigationEventArgs(filePath, line, column));
    }

    public void NotifyOpened(string path)
    {
        ActiveDocumentPath = path;
        DocumentOpened?.Invoke(this, new DocumentEventArgs(path));
    }

    public void NotifySaved(string path)
    {
        DocumentSaved?.Invoke(this, new DocumentEventArgs(path));
    }

    public void NotifyClosed(string path)
    {
        DocumentClosed?.Invoke(this, new DocumentEventArgs(path));
    }

    public void SetActive(string path, int line = 1, int column = 1)
    {
        ActiveDocumentPath = path;
        ActiveLine = line;
        ActiveColumn = column;
    }

    public void InsertText(string text)
    {
        var doc = _getActiveDocument();
        doc?.InsertText(text);
    }

    public string? GetActiveDocumentText()
    {
        return _getActiveDocument()?.GetText();
    }

    public void SetActiveDocumentText(string text)
    {
        _getActiveDocument()?.SetText(text);
    }

    public void NewDocument(string? defaultFileName = null, string? initialContent = null)
    {
        _newDocumentAction(defaultFileName, initialContent);
    }
}

public class RecentEntryViewModel
{
    public string DisplayText { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public IRelayCommand Command { get; set; } = null!;
}

public partial class MainViewModel : ObservableObject, IDisposable
{
    public void Dispose()
    {
        SaveCurrentSession();
        _dockFactory?.TerminalTool?.OnClose();
        _ = _lspManager.DisposeAsync();
        _aiService.Dispose();
        _licenseService?.Dispose();
    }

    private readonly MainDockFactory _dockFactory;
    private readonly ExtensionManager _extensionManager;
    private readonly CommandRegistry _commandRegistry;
    private readonly ToolWindowRegistry _toolRegistry;
    private readonly AppEditorService _editorService;
    private readonly AppWorkspaceService _workspaceService;
    private readonly ExtensionContext _extensionContext;
    private readonly GitHubUpdateService _updateService;
    private readonly IRecentItemsManager _recentItemsManager;
    private readonly ISessionService _sessionService;
    private readonly IGitService _gitService;
    private readonly LspManager _lspManager = new();
    private readonly IAiService _aiService = new AiService();
    private readonly HashSet<EditorDocumentViewModel> _attachedDocuments = new();
    private readonly List<string> _recentlyClosedDocuments = new();
    private MarkdownLiveExtension? _markdownExtension;
    private DataGridLiveExtension? _csvExtension;
    private PdfLiveExtension? _pdfExtension;

    public MainDockFactory DockFactory => _dockFactory;
    public IDebugService DebugService => _extensionContext.DebugService;
    public ILanguageService LanguageService => _extensionContext.Languages;
    public IRecentItemsManager RecentItemsManager => _recentItemsManager;
    public ISessionService SessionService => _sessionService;
    public ISettingsService SettingsService => _settingsService;
    public MacroRecorder MacroRecorder { get; } = new();

    [ObservableProperty]
    private bool _isMacroRecording;

    [ObservableProperty]
    private bool _isVimModeEnabled;

    [ObservableProperty]
    private string _vimStatusBadge = "NORMAL";

    public ObservableCollection<RecentEntryViewModel> RecentMenuItems { get; } = new();

    [ObservableProperty]
    private IRootDock? _layout;

    [ObservableProperty]
    private CommandPaletteViewModel _commandPalette = new();

    [ObservableProperty]
    private UpdateModalViewModel _updateModal;

    [ObservableProperty]
    private ExtensionsModalViewModel _extensionsModal = new();

    [ObservableProperty]
    private AboutModalViewModel _aboutModal = new();

    private readonly ILicenseService _licenseService;

    [ObservableProperty]
    private LicenseModalViewModel _licenseModal;

    private readonly ISettingsService _settingsService;

    [ObservableProperty]
    private SettingsModalViewModel _settingsModal;

    public event EventHandler? KeymapSynchronized;

    public string LicenseBadgeText => $"{_licenseService.CurrentLicense.BadgeIcon} {_licenseService.CurrentLicense.DisplayTitle}";

    public string LicenseBadgeBackground => _licenseService.CurrentLicense.Type switch
    {
        LicenseType.Admin => "#78350F",
        LicenseType.Dev => "#1E3A8A",
        LicenseType.User => "#065F46",
        _ => "#334155"
    };

    public string LicenseBadgeBorder => _licenseService.CurrentLicense.Type switch
    {
        LicenseType.Admin => "#F59E0B",
        LicenseType.Dev => "#38BDF8",
        LicenseType.User => "#34D399",
        _ => "#64748B"
    };

    public string LicenseBadgeForeground => _licenseService.CurrentLicense.Type switch
    {
        LicenseType.Admin => "#FEF3C7",
        LicenseType.Dev => "#E0F2FE",
        LicenseType.User => "#D1FAE5",
        _ => "#CBD5E1"
    };

    public string LicenseBadgeTooltip => $"{_licenseService.CurrentLicense.DisplayTitle} ({_licenseService.CurrentLicense.FormattedValidity})\nClick to manage software license";

    public AgduBugdu.App.ViewModels.Tools.TerminalToolViewModel? TerminalTool => _dockFactory?.TerminalTool;

    [ObservableProperty]
    private string _statusMessage = "Ready";

    [ObservableProperty]
    private string _cursorPosition = "Ln 1, Col 1";

    [ObservableProperty]
    private string _wordWrapStatus = "Wrap: Off";

    [ObservableProperty]
    private string _encoding = "UTF-8";

    [ObservableProperty]
    private string _lineEndingStatus = "CRLF";

    [ObservableProperty]
    private string _indentStatus = "Spaces: 4";

    [ObservableProperty]
    private string _activeWorkspaceName = "No Folder Opened";

    [ObservableProperty]
    private string _gitBranchName = "No Git";

    [ObservableProperty]
    private bool _hasGitRepository;

    [ObservableProperty]
    private string _gitStatusSummary = string.Empty;

    [ObservableProperty]
    private int _gitChangesCount;

    public bool HasGitChanges => GitChangesCount > 0;

    partial void OnGitChangesCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasGitChanges));
    }

    [ObservableProperty]
    private string _currentThemeName = "Lonely Dark";

    // Dynamic Theme Properties for UI Binding
    [ObservableProperty]
    private IBrush _windowBackground = new SolidColorBrush(ThemeManager.LonelyDark.WindowBackground);

    [ObservableProperty]
    private IBrush _headerBackground = new SolidColorBrush(ThemeManager.LonelyDark.HeaderBackground);

    [ObservableProperty]
    private IBrush _statusBarBackground = new SolidColorBrush(ThemeManager.LonelyDark.StatusBarBackground);

    [ObservableProperty]
    private IBrush _statusBarForeground = new SolidColorBrush(ThemeManager.LonelyDark.StatusBarForeground);

    [ObservableProperty]
    private IBrush _accentBrush = new SolidColorBrush(ThemeManager.LonelyDark.AccentColor);

    [ObservableProperty]
    private IBrush _borderBrush = new SolidColorBrush(ThemeManager.LonelyDark.BorderBrush);

    [ObservableProperty]
    private IBrush _editorBackground = new SolidColorBrush(ThemeManager.LonelyDark.EditorBackground);

    [ObservableProperty]
    private IBrush _editorForeground = new SolidColorBrush(ThemeManager.LonelyDark.EditorForeground);

    [ObservableProperty]
    private IBrush _terminalBackground = new SolidColorBrush(ThemeManager.LonelyDark.TerminalBackground);

    [ObservableProperty]
    private IBrush _terminalForeground = new SolidColorBrush(ThemeManager.LonelyDark.TerminalForeground);

    public string AppTitle => $"{AppVersionInfo.AppName} v{AppVersionInfo.CurrentVersion} • [{LicenseBadgeText}]";

    public MainViewModel()
    {
        _dockFactory = new MainDockFactory();
        Layout = _dockFactory.CreateLayout();
        _dockFactory.InitLayout(Layout);

        // Extensibility Subsystem Initialization
        _commandRegistry = new CommandRegistry();
        _toolRegistry = new ToolWindowRegistry();
        _editorService = new AppEditorService(
            (path, line, col) => OpenFile(path, line, col),
            () => GetActiveEditorDocument(),
            (name, content) => CreateNewDocument(name, content));
        _workspaceService = new AppWorkspaceService(path => OpenFolder(path));
        _extensionContext = new ExtensionContext(
            _commandRegistry,
            _toolRegistry,
            _editorService,
            _workspaceService,
            logger: (msg, lvl) => _dockFactory.OutputTool?.AppendLog(msg, lvl));
        _extensionManager = new ExtensionManager(_extensionContext);

        EditorDocumentViewModel.CommentSyntaxResolver = filePath =>
        {
            var customLang = _extensionContext.Languages.GetLanguageForFile(filePath);
            return CommentSyntax.Resolve(customLang, filePath);
        };

        _updateService = new GitHubUpdateService();
        _updateModal = new UpdateModalViewModel(_updateService);

        _licenseService = new LicenseService();
        _licenseModal = new LicenseModalViewModel(_licenseService);
        _aboutModal = new AboutModalViewModel(_licenseService);
        _licenseService.LicenseChanged += OnLicenseChanged;

        _recentItemsManager = new RecentItemsManager();
        _sessionService = new SessionService();
        _gitService = new GitService();
        _settingsService = new SettingsService();
        _settingsModal = new SettingsModalViewModel(_settingsService);
        _settingsModal.SettingsApplied += (s, e) => ApplySettingsToEnvironment();
        _settingsModal.KeymapChanged += (s, e) => KeymapSynchronized?.Invoke(this, EventArgs.Empty);

        // Register default productivity snippets across all supported languages
        foreach (var snip in BuiltInSnippets.GetDefaultSnippets())
        {
            _extensionContext.Languages.RegisterSnippet(snip);
        }

        ThemeManager.ThemeChanged += OnThemeChanged;
        ApplySettingsToEnvironment();

        HookActiveDocument();
        HookExplorer();
        HookSearch();
        HookGit();
        HookPanes();
        HookLspAndAiTools();
        RegisterDefaultCommands();
        RefreshRecentItems();

        // Restore previous workspace session
        RestoreSession();

        // Load built-in extensions & check for updates in background
        _ = InitializeExtensionsAsync();
        _ = CheckUpdatesBackgroundAsync();
    }

    private void OnThemeChanged(object? sender, ThemeDefinition theme)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            CurrentThemeName = theme.Name;
            WindowBackground = new SolidColorBrush(theme.WindowBackground);
            HeaderBackground = new SolidColorBrush(theme.HeaderBackground);
            StatusBarBackground = new SolidColorBrush(theme.StatusBarBackground);
            StatusBarForeground = new SolidColorBrush(theme.StatusBarForeground);
            AccentBrush = new SolidColorBrush(theme.AccentColor);
            BorderBrush = new SolidColorBrush(theme.BorderBrush);
            EditorBackground = new SolidColorBrush(theme.EditorBackground);
            EditorForeground = new SolidColorBrush(theme.EditorForeground);
            TerminalBackground = new SolidColorBrush(theme.TerminalBackground);
            TerminalForeground = new SolidColorBrush(theme.TerminalForeground);
            StatusMessage = $"Theme: {theme.Name}";
        });
    }

    private async Task CheckUpdatesBackgroundAsync()
    {
        await Task.Delay(2000); // Wait 2s after launch before checking
        await UpdateModal.CheckForUpdatesSilentlyAsync();
    }

    private void OnLicenseChanged(object? sender, LicenseInfo e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            OnPropertyChanged(nameof(LicenseBadgeText));
            OnPropertyChanged(nameof(LicenseBadgeBackground));
            OnPropertyChanged(nameof(LicenseBadgeBorder));
            OnPropertyChanged(nameof(LicenseBadgeForeground));
            OnPropertyChanged(nameof(LicenseBadgeTooltip));
            OnPropertyChanged(nameof(AppTitle));
            await RefreshExtensionsForLicenseAsync(e.IsPaid);
        });
    }

    private async Task RefreshExtensionsForLicenseAsync(bool isPaid)
    {
        string newStatus = isPaid ? "Active" : "🔒 Locked (Trial)";
        foreach (var ext in ExtensionsModal.Extensions)
        {
            ext.Status = newStatus;
        }

        if (isPaid)
        {
            StatusMessage = $"All extensions unlocked with {_licenseService.CurrentLicense.DisplayTitle}!";
            await InitializeExtensionsAsync();
        }
        else
        {
            StatusMessage = "Extensions locked in Trial mode. Activate a paid license to unlock.";
        }
    }

    [RelayCommand]
    public void OpenLicenseModal()
    {
        LicenseModal.Show();
    }

    private static ExtensionDisplayItem CreateExtensionDisplayItem(IExtension ext, string description, bool isPaid)
    {
        return new ExtensionDisplayItem
        {
            Id = ext.Id,
            Name = ext.Name,
            Version = ext.Version,
            Description = description,
            ExtensionInstance = ext,
            IsActive = isPaid,
            Status = isPaid ? "Active" : "🔒 Locked (Trial)",
            StatusColor = isPaid ? "#34D399" : "#F59E0B",
            StatusBgColor = isPaid ? "#064E3B" : "#451A03",
            ActionButtonText = isPaid ? "Disable" : "Locked"
        };
    }

    private async Task InitializeExtensionsAsync()
    {
        try
        {
            ExtensionsModal.Extensions.Clear();
            bool isPaid = _licenseService.CurrentLicense.IsPaid;

            // 1. Markdown Live extension
            var mdExtension = new MarkdownLiveExtension();
            mdExtension.Initialize(_extensionContext);
            if (isPaid) await mdExtension.ActivateAsync();
            _markdownExtension = mdExtension;
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                mdExtension,
                "Provides real-time Markdown side-by-side rendering and preview.",
                isPaid));

            // 2. CSV / TSV Data Table extension
            var csvExtension = new DataGridLiveExtension();
            csvExtension.Initialize(_extensionContext);
            if (isPaid) await csvExtension.ActivateAsync();
            _csvExtension = csvExtension;
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                csvExtension,
                "Interactive tabular viewer and search for CSV and TSV datasets.",
                isPaid));

            // 3. Live PDF Viewer & Editor extension
            var pdfExtension = new PdfLiveExtension();
            pdfExtension.Initialize(_extensionContext);
            if (isPaid) await pdfExtension.ActivateAsync();
            _pdfExtension = pdfExtension;
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                pdfExtension,
                "High-performance PDF reader, page layout inspector, page editor, and document merger.",
                isPaid));

            // 4. Workspace TODO & Task Explorer extension
            var todoExtension = new TodoExplorerExtension();
            todoExtension.Initialize(_extensionContext);
            if (isPaid)
            {
                await todoExtension.ActivateAsync();
                if (_toolRegistry.GetRegisteredTools().TryGetValue("todo.explorer.tool", out var todoToolDesc) &&
                    todoToolDesc.ViewModelFactory() is TodoExplorerViewModel todoVm)
                {
                    _dockFactory.TodoTool?.AttachModel(todoVm);
                }
            }
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                todoExtension,
                "Scans workspace for TODO, FIXME, BUG, and NOTE comment markers.",
                isPaid));

            // 5. Run & Debug Workbench extension
            var debugExtension = new DebuggerExtension();
            debugExtension.Initialize(_extensionContext);
            if (isPaid)
            {
                await debugExtension.ActivateAsync();
                if (_toolRegistry.GetRegisteredTools().TryGetValue("debug.workbench.tool", out var debugToolDesc) &&
                    debugToolDesc.ViewModelFactory() is DebuggerViewModel debugVm)
                {
                    _dockFactory.DebuggerTool?.AttachModel(debugVm);
                }
            }
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                debugExtension,
                "Interactive Run & Debugging workbench with breakpoints, variables, call stack, and console.",
                isPaid));

            // 6. C/C++ Language Support
            var cppExtension = new CppLanguageExtension();
            cppExtension.Initialize(_extensionContext);
            if (isPaid) await cppExtension.ActivateAsync();
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                cppExtension,
                "Syntax highlighting, language definitions, and C/C++ code snippets.",
                isPaid));

            // 7. Java Language Support
            var javaExtension = new JavaLanguageExtension();
            javaExtension.Initialize(_extensionContext);
            if (isPaid) await javaExtension.ActivateAsync();
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                javaExtension,
                "Syntax highlighting, language definitions, and Java code snippets.",
                isPaid));

            // 8. Go Language Support
            var goExtension = new GoLanguageExtension();
            goExtension.Initialize(_extensionContext);
            if (isPaid) await goExtension.ActivateAsync();
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                goExtension,
                "Syntax highlighting, language definitions, and Go code snippets.",
                isPaid));

            // 9. Rust Language Support
            var rustExtension = new RustLanguageExtension();
            rustExtension.Initialize(_extensionContext);
            if (isPaid) await rustExtension.ActivateAsync();
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                rustExtension,
                "Syntax highlighting, language definitions, and Rust code snippets.",
                isPaid));

            // 10. Python Language Support
            var pythonExtension = new PythonLanguageExtension();
            pythonExtension.Initialize(_extensionContext);
            if (isPaid) await pythonExtension.ActivateAsync();
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                pythonExtension,
                "Syntax highlighting, language definitions, and Python code snippets.",
                isPaid));

            // 11. C# / .NET Language Support
            var csharpExtension = new CSharpLanguageExtension();
            csharpExtension.Initialize(_extensionContext);
            if (isPaid) await csharpExtension.ActivateAsync();
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                csharpExtension,
                "Syntax highlighting, language definitions, and C# / .NET code snippets.",
                isPaid));

            // 12. REST Client & API Runner
            var restExtension = new RestClientExtension();
            restExtension.Initialize(_extensionContext);
            if (isPaid)
            {
                await restExtension.ActivateAsync();
                if (restExtension.ViewModel != null)
                {
                    _dockFactory.RestClientTool?.AttachModel(restExtension.ViewModel);
                }
            }
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                restExtension,
                "Interactive HTTP/.rest request runner, formatted JSON responses, and API workbench.",
                isPaid));

            // 13. Binary & Hex Inspector
            var hexExtension = new HexViewerExtension();
            hexExtension.Initialize(_extensionContext);
            if (isPaid)
            {
                await hexExtension.ActivateAsync();
                if (hexExtension.ViewModel != null)
                {
                    _dockFactory.HexViewerTool?.AttachModel(hexExtension.ViewModel);
                }
            }
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                hexExtension,
                "High-performance hex viewer, Shannon entropy analysis, byte pattern search, and dump export.",
                isPaid));

            // 14. SQLite Database Explorer
            var sqliteExtension = new SqliteExplorerExtension();
            sqliteExtension.Initialize(_extensionContext);
            if (isPaid)
            {
                await sqliteExtension.ActivateAsync();
                if (sqliteExtension.ViewModel != null)
                {
                    _dockFactory.SqliteExplorerTool?.AttachModel(sqliteExtension.ViewModel);
                }
            }
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                sqliteExtension,
                "SQLite database browser, table schema inspector, SQL runner, and Markdown table exporter.",
                isPaid));

            // 15. Color Palette & Picker
            var colorExtension = new ColorPickerExtension();
            colorExtension.Initialize(_extensionContext);
            if (isPaid)
            {
                await colorExtension.ActivateAsync();
                if (colorExtension.ViewModel != null)
                {
                    _dockFactory.ColorPickerTool?.AttachModel(colorExtension.ViewModel);
                    if (_dockFactory.ColorPickerTool != null)
                    {
                        _dockFactory.ColorPickerTool.InsertColorRequested += (s, color) =>
                        {
                            _editorService.InsertText(color);
                        };
                    }
                }
            }
            ExtensionsModal.Extensions.Add(CreateExtensionDisplayItem(
                colorExtension,
                "Interactive color picker, RGB/Hex/HSL converter, design swatches, and editor code insertion.",
                isPaid));

            // Sync all registered plugin commands into the Command Palette
            foreach (var cmd in _commandRegistry.GetRegisteredCommands())
            {
                CommandPalette.RegisterCommand(cmd.Key, cmd.Value.Title, () => cmd.Value.Execute(), cmd.Value.Shortcut);
            }

            // Register all language snippets into the Command Palette
            foreach (var snippet in _extensionContext.Languages.GetSnippets())
            {
                CommandPalette.RegisterCommand(
                    $"snippet.{snippet.Id}",
                    $"Snippet ({snippet.LanguageId.ToUpperInvariant()}): {snippet.Prefix} - {snippet.Name}",
                    () => InsertSnippet(snippet));
            }

            StatusMessage = $"AgduBugdu v{AppVersionInfo.CurrentVersion} Ready";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Extension error: {ex.Message}";
        }
    }

    private void HookActiveDocument()
    {
        if (_dockFactory.DocumentDock != null)
        {
            if (_dockFactory.DocumentDock is System.ComponentModel.INotifyPropertyChanged inpc)
            {
                inpc.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(IDocumentDock.ActiveDockable))
                    {
                        if (_dockFactory.DocumentDock.ActiveDockable is EditorDocumentViewModel activeDoc)
                        {
                            AttachDocumentEvents(activeDoc);
                        }
                        else
                        {
                            CursorPosition = "--";
                        }
                    }
                };
            }

            if (_dockFactory.DocumentDock.ActiveDockable is EditorDocumentViewModel initialDoc)
            {
                AttachDocumentEvents(initialDoc);
            }
        }
    }

    private void HookPanes()
    {
        if (_dockFactory.TerminalTool != null)
        {
            _dockFactory.TerminalTool.MinimizeRequested += (s, e) => MinimizeBottomPane();
            _dockFactory.TerminalTool.ResetSizeRequested += (s, e) => ResetPaneLayout();
        }
        if (_dockFactory.OutputTool != null)
        {
            _dockFactory.OutputTool.MinimizeRequested += (s, e) => MinimizeBottomPane();
            _dockFactory.OutputTool.ResetSizeRequested += (s, e) => ResetPaneLayout();
        }
        if (_dockFactory.OutlineTool != null)
        {
            _dockFactory.OutlineTool.SymbolSelected += (s, sym) =>
            {
                var doc = GetActiveEditorDocument();
                if (doc != null && !string.IsNullOrEmpty(doc.FilePath))
                {
                    OpenFile(doc.FilePath, sym.LineNumber, sym.Column);
                }
            };
        }
    }

    [RelayCommand]
    public void ResetPaneLayout()
    {
        _dockFactory.ResetPaneSizes();
        StatusMessage = "Pane layout reset to default sizes";
    }

    private void HookExplorer()
    {
        if (_dockFactory.ExplorerTool != null)
        {
            _dockFactory.ExplorerTool.FileSelected += (s, path) =>
            {
                if (File.Exists(path))
                {
                    OpenFile(path);
                }
            };
            _dockFactory.ExplorerTool.MarkdownPreviewRequested += (s, path) => OpenMarkdownPreview(path);
            _dockFactory.ExplorerTool.CsvPreviewRequested += (s, path) => OpenCsvPreview(path);
            _dockFactory.ExplorerTool.PdfPreviewRequested += (s, path) => OpenPdfPreview(path);
            _dockFactory.ExplorerTool.OpenFolderRequested += (s, e) => { _ = OpenFolderAsync(); };
            _dockFactory.ExplorerTool.CompareFilesRequested += (s, pair) => CompareFiles(pair.LeftPath, pair.RightPath);
        }
    }

    private void HookSearch()
    {
        if (_dockFactory.SearchTool != null)
        {
            _dockFactory.SearchTool.MatchSelected += (s, match) =>
            {
                OpenFile(match.FilePath, match.LineNumber, match.ColumnNumber);
            };
        }
    }

    private void HookGit()
    {
        if (_dockFactory.GitTool != null)
        {
            _dockFactory.GitTool.FileSelected += (s, path) =>
            {
                if (File.Exists(path))
                {
                    OpenFile(path);
                }
            };
            _dockFactory.GitTool.StatusRefreshed += (s, e) =>
            {
                UpdateGitStatusBar();
            };
        }
    }

    private void UpdateGitStatusBar()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_dockFactory.GitTool != null)
            {
                HasGitRepository = _dockFactory.GitTool.HasRepository;
                GitBranchName = _dockFactory.GitTool.CurrentBranch;
                GitChangesCount = _dockFactory.GitTool.StagedChanges.Count + _dockFactory.GitTool.Changes.Count;
                GitStatusSummary = HasGitRepository ? $"{GitBranchName} ({GitChangesCount} changes)" : string.Empty;
            }
        });
    }

    public void RefreshRecentItems()
    {
        RecentMenuItems.Clear();

        var folders = _recentItemsManager.GetRecentFolders(6);
        foreach (var dir in folders)
        {
            var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            RecentMenuItems.Add(new RecentEntryViewModel
            {
                DisplayText = $"📁 {name} ({dir})",
                FullPath = dir,
                Command = new RelayCommand(() => OpenFolder(dir))
            });
        }

        var files = _recentItemsManager.GetRecentFiles(10);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            RecentMenuItems.Add(new RecentEntryViewModel
            {
                DisplayText = $"📄 {name} ({file})",
                FullPath = file,
                Command = new RelayCommand(() => OpenFile(file))
            });
        }

        if (RecentMenuItems.Count > 0)
        {
            RecentMenuItems.Add(new RecentEntryViewModel
            {
                DisplayText = "🧹 Clear Recently Opened",
                FullPath = string.Empty,
                Command = new RelayCommand(ClearRecentItems)
            });
        }
    }

    [RelayCommand]
    public void ClearRecentItems()
    {
        _recentItemsManager.ClearAll();
        RefreshRecentItems();
        StatusMessage = "Cleared recently opened files and workspaces";
    }

    private void AttachDocumentEvents(EditorDocumentViewModel doc)
    {
        if (!_attachedDocuments.Contains(doc))
        {
            _attachedDocuments.Add(doc);

            doc.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(EditorDocumentViewModel.Line) ||
                    e.PropertyName == nameof(EditorDocumentViewModel.Column))
                {
                    CursorPosition = $"Ln {doc.Line}, Col {doc.Column}";
                    if (!string.IsNullOrEmpty(doc.FilePath))
                    {
                        _editorService.SetActive(doc.FilePath, doc.Line, doc.Column);
                    }
                }
                else if (e.PropertyName == nameof(EditorDocumentViewModel.WordWrap))
                {
                    WordWrapStatus = doc.WordWrap ? "Wrap: On" : "Wrap: Off";
                }
                else if (e.PropertyName == nameof(EditorDocumentViewModel.LineEnding))
                {
                    LineEndingStatus = doc.LineEnding;
                }
                else if (e.PropertyName == nameof(EditorDocumentViewModel.TabSize) ||
                         e.PropertyName == nameof(EditorDocumentViewModel.UseSpacesForTabs))
                {
                    IndentStatus = doc.UseSpacesForTabs ? $"Spaces: {doc.TabSize}" : $"Tabs: {doc.TabSize}";
                }
                else if (e.PropertyName == nameof(EditorDocumentViewModel.EncodingName))
                {
                    Encoding = doc.EncodingName;
                }
                else if (e.PropertyName == nameof(EditorDocumentViewModel.VimModeBadge))
                {
                    VimStatusBadge = doc.VimModeBadge;
                }
            };

            doc.TextDocument.TextChanged += (s, e) =>
            {
                _dockFactory.OutlineTool?.UpdateSymbols(doc.FilePath, doc.GetText());
                if (_settingsService?.CurrentSettings.Lsp.Enabled == true && !string.IsNullOrEmpty(doc.FilePath))
                {
                    _ = _lspManager.NotifyFileChangedAsync(doc.FilePath, doc.GetText());
                }
                SaveCurrentSession();
            };

            doc.RunTestRequested += (s, testName) => ExecuteTestRunner(testName);
            doc.FindReferencesRequested += (s, symbolName) =>
            {
                if (_dockFactory.SearchTool != null)
                {
                    _dockFactory.SearchTool.Query = symbolName;
                    _dockFactory.SearchTool.WholeWord = true;
                    _ = _dockFactory.SearchTool.SearchAsync();
                    FocusSearch();
                }
            };
            doc.ResolveMergeConflictsRequested += (s, e) => OpenMergeConflictResolver(doc);
            doc.VimExCommandRequested += (s, cmd) => ExecuteVimExCommand(doc, cmd);
            doc.LspGoToDefinitionRequested += (s, e) => { _ = HandleLspGoToDefinitionAsync(doc); };
            doc.LspFindReferencesRequested += (s, e) => { _ = HandleLspFindReferencesAsync(doc); };
            doc.LspRenameRequested += (s, newName) => { _ = HandleLspRenameAsync(doc, newName); };
            doc.LspCompletionRequested += (s, e) => { _ = HandleLspCompletionAsync(doc); };
            doc.LspHoverRequested += (s, pos) => { _ = HandleLspHoverAsync(doc, pos.Line, pos.Column); };
            doc.AiInlineEditSubmitted += (s, req) => { _ = HandleAiInlineEditAsync(doc, req.SelectedCode, req.Prompt); };
            doc.AiGhostCompletionRequested += (s, e) => { _ = HandleAiGhostCompletionAsync(doc); };
        }

        VimStatusBadge = doc.VimModeBadge;

        CursorPosition = $"Ln {doc.Line}, Col {doc.Column}";
        WordWrapStatus = doc.WordWrap ? "Wrap: On" : "Wrap: Off";
        LineEndingStatus = doc.LineEnding;
        IndentStatus = doc.UseSpacesForTabs ? $"Spaces: {doc.TabSize}" : $"Tabs: {doc.TabSize}";
        Encoding = doc.EncodingName;
        if (!string.IsNullOrEmpty(doc.FilePath))
        {
            _editorService.SetActive(doc.FilePath, doc.Line, doc.Column);
        }

        _dockFactory.OutlineTool?.UpdateSymbols(doc.FilePath, doc.GetText());
        RefreshDocumentAuthorAndCodeLens(doc);

        if (_settingsService?.CurrentSettings.Lsp.Enabled == true && !string.IsNullOrEmpty(doc.FilePath) && File.Exists(doc.FilePath))
        {
            _ = _lspManager.NotifyFileOpenedAsync(doc.FilePath, doc.GetText());
        }
    }

    private async void RefreshDocumentAuthorAndCodeLens(EditorDocumentViewModel doc)
    {
        string? author = null;
        var wsDir = _workspaceService.CurrentDirectory;
        if (!string.IsNullOrEmpty(doc.FilePath) && !string.IsNullOrEmpty(wsDir) && Directory.Exists(wsDir))
        {
            try
            {
                author = await _gitService.GetFileLastAuthorAsync(wsDir, doc.FilePath);
            }
            catch
            {
                author = null;
            }
        }

        Func<string, int>? workspaceCounter = null;
        if (!string.IsNullOrEmpty(wsDir) && Directory.Exists(wsDir))
        {
            workspaceCounter = (symbol) =>
            {
                try
                {
                    int count = 0;
                    var files = Directory.EnumerateFiles(wsDir, "*.*", SearchOption.AllDirectories)
                        .Where(f => !f.Contains(".git") && !f.Contains("bin") && !f.Contains("obj") && !f.Contains("node_modules"))
                        .Take(50);
                    foreach (var f in files)
                    {
                        var ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext is ".cs" or ".cpp" or ".c" or ".h" or ".java" or ".go" or ".rs" or ".py" or ".js" or ".ts")
                        {
                            var content = File.ReadAllText(f);
                            count += System.Text.RegularExpressions.Regex.Matches(content, $@"\b{System.Text.RegularExpressions.Regex.Escape(symbol)}\b").Count;
                        }
                    }
                    return Math.Max(0, count - 1);
                }
                catch
                {
                    return 0;
                }
            };
        }

        doc.RefreshCodeLenses(author, workspaceCounter);
    }

    private async void ExecuteTestRunner(string testName)
    {
        var workspaceDir = _workspaceService.CurrentDirectory;
        if (string.IsNullOrEmpty(workspaceDir) || !Directory.Exists(workspaceDir))
        {
            StatusMessage = $"Cannot run test '{testName}': no workspace directory opened.";
            return;
        }

        StatusMessage = $"Running test '{testName}'...";
        _dockFactory.OutputTool?.AppendLog($"[TestRunner] Starting: dotnet test --filter \"FullyQualifiedName~{testName.Replace("\"", "\\\"")}\"", "Info");
        FocusOutput();

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"test --filter \"FullyQualifiedName~{testName.Replace("\"", "\\\"")}\"",
                WorkingDirectory = workspaceDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = new System.Diagnostics.Process { StartInfo = psi };
            process.OutputDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    _dockFactory.OutputTool?.AppendLog(e.Data, "Info");
                }
            };
            process.ErrorDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    _dockFactory.OutputTool?.AppendLog(e.Data, "Error");
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync();

            if (process.ExitCode == 0)
            {
                StatusMessage = $"Test '{testName}' PASSED";
                _dockFactory.OutputTool?.AppendLog($"[TestRunner] Test '{testName}' PASSED (Exit Code: 0)", "Info");
            }
            else
            {
                StatusMessage = $"Test '{testName}' FAILED (Exit Code: {process.ExitCode})";
                _dockFactory.OutputTool?.AppendLog($"[TestRunner] Test '{testName}' FAILED (Exit Code: {process.ExitCode})", "Error");
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error running test '{testName}': {ex.Message}";
            _dockFactory.OutputTool?.AppendLog($"[TestRunner] Execution failed: {ex.Message}", "Error");
        }
    }

    private void RegisterDefaultCommands()
    {
        CommandPalette.RegisterCommand("file.new", "File: New File", () => NewFile(), "Ctrl+N");
        CommandPalette.RegisterCommand("file.new.cpp", "File: New C++ Source File (main.cpp)", () => CreateNewDocument("main.cpp", CppLanguageExtension.Snippets[0].Body));
        CommandPalette.RegisterCommand("file.new.c", "File: New C Source File (main.c)", () => CreateNewDocument("main.c", CppLanguageExtension.Snippets[1].Body));
        CommandPalette.RegisterCommand("file.new.java", "File: New Java Source File (Main.java)", () => CreateNewDocument("Main.java", JavaLanguageExtension.Snippets[0].Body));
        CommandPalette.RegisterCommand("file.new.go", "File: New Go Source File (main.go)", () => CreateNewDocument("main.go", GoLanguageExtension.Snippets[0].Body));
        CommandPalette.RegisterCommand("file.new.rust", "File: New Rust Source File (main.rs)", () => CreateNewDocument("main.rs", RustLanguageExtension.Snippets[0].Body));
        CommandPalette.RegisterCommand("file.new.python", "File: New Python Script (main.py)", () => CreateNewDocument("main.py", PythonLanguageExtension.Snippets[0].Body));
        CommandPalette.RegisterCommand("file.new.csharp", "File: New C# Program File (Program.cs)", () => CreateNewDocument("Program.cs", CSharpLanguageExtension.Snippets[9].Body));
        CommandPalette.RegisterCommand("file.open", "File: Open File...", () => { _ = OpenFileAsync(); }, "Ctrl+O");
        CommandPalette.RegisterCommand("file.openFolder", "File: Open Folder...", () => { _ = OpenFolderAsync(); }, "Ctrl+K, Ctrl+O");
        CommandPalette.RegisterCommand("file.save", "File: Save", () => { _ = SaveFileAsync(); }, "Ctrl+S");
        CommandPalette.RegisterCommand("file.saveAs", "File: Save As...", () => { _ = SaveFileAsAsync(); }, "Ctrl+Shift+S");
        CommandPalette.RegisterCommand("terminal.restart", "Terminal: Restart Shell in Workspace", () => RestartTerminal(), "Ctrl+`");
        CommandPalette.RegisterCommand("terminal.clear", "Terminal: Clear Screen", () => _dockFactory.TerminalTool?.ClearTerminal());
        CommandPalette.RegisterCommand("edit.find", "Edit: Find in File", () => OpenFind(), "Ctrl+F");
        CommandPalette.RegisterCommand("edit.replace", "Edit: Replace in File", () => OpenReplace(), "Ctrl+H");
        CommandPalette.RegisterCommand("edit.goToLine", "Edit: Go to Line / Column", () => OpenGoToLine(), "Ctrl+G");
        CommandPalette.RegisterCommand("edit.goToMatchingBracket", "Edit: Go to Matching Bracket", () => GoToMatchingBracket(), "Ctrl+M");
        CommandPalette.RegisterCommand("edit.toggleLineComment", "Edit: Toggle Line Comment", () => ToggleLineComment(), "Ctrl+/");
        CommandPalette.RegisterCommand("edit.toggleBlockComment", "Edit: Toggle Block Comment", () => ToggleBlockComment(), "Shift+Alt+A");
        CommandPalette.RegisterCommand("edit.moveLineUp", "Edit: Move Line Up", () => MoveLineUp(), "Alt+Up");
        CommandPalette.RegisterCommand("edit.moveLineDown", "Edit: Move Line Down", () => MoveLineDown(), "Alt+Down");
        CommandPalette.RegisterCommand("edit.duplicateLineUp", "Edit: Duplicate Line Up", () => DuplicateLineUp(), "Shift+Alt+Up");
        CommandPalette.RegisterCommand("edit.duplicateLineDown", "Edit: Duplicate Line Down", () => DuplicateLineDown(), "Shift+Alt+Down");
        CommandPalette.RegisterCommand("edit.deleteLine", "Edit: Delete Line", () => DeleteLine(), "Ctrl+Shift+L");
        CommandPalette.RegisterCommand("edit.joinLines", "Edit: Join Lines", () => JoinLines(), "Ctrl+Shift+J");
        CommandPalette.RegisterCommand("edit.transformUppercase", "Edit: Transform to Uppercase", () => TransformUppercase(), "Ctrl+Shift+U");
        CommandPalette.RegisterCommand("edit.transformLowercase", "Edit: Transform to Lowercase", () => TransformLowercase(), "Ctrl+U");
        CommandPalette.RegisterCommand("edit.sortLinesAsc", "Edit: Sort Lines Ascending", () => SortLinesAscending());
        CommandPalette.RegisterCommand("edit.sortLinesDesc", "Edit: Sort Lines Descending", () => SortLinesDescending());
        CommandPalette.RegisterCommand("edit.sortLinesNumeric", "Edit: Sort Lines Numerically", () => SortLinesNumeric());
        CommandPalette.RegisterCommand("edit.sortLinesCaseInsensitive", "Edit: Sort Lines Case-Insensitive", () => SortLinesCaseInsensitive());
        CommandPalette.RegisterCommand("edit.deduplicateLines", "Edit: Remove Duplicate Lines", () => DeduplicateLines());
        CommandPalette.RegisterCommand("edit.removeEmptyLines", "Edit: Remove Empty Lines", () => RemoveEmptyLines());
        CommandPalette.RegisterCommand("edit.trimTrailingWhitespace", "Edit: Trim Trailing Whitespace", () => TrimTrailingWhitespace());
        CommandPalette.RegisterCommand("edit.caseCamel", "Edit: Convert Case to camelCase", () => TransformToCamelCase());
        CommandPalette.RegisterCommand("edit.casePascal", "Edit: Convert Case to PascalCase", () => TransformToPascalCase());
        CommandPalette.RegisterCommand("edit.caseSnake", "Edit: Convert Case to snake_case", () => TransformToSnakeCase());
        CommandPalette.RegisterCommand("edit.caseKebab", "Edit: Convert Case to kebab-case", () => TransformToKebabCase());
        CommandPalette.RegisterCommand("edit.caseConstant", "Edit: Convert Case to CONSTANT_CASE", () => TransformToConstantCase());
        CommandPalette.RegisterCommand("edit.caseTitle", "Edit: Convert Case to Title Case", () => TransformToTitleCase());
        CommandPalette.RegisterCommand("edit.encodeBase64", "Edit: Base64 Encode Selection/Document", () => EncodeBase64());
        CommandPalette.RegisterCommand("edit.decodeBase64", "Edit: Base64 Decode Selection/Document", () => DecodeBase64());
        CommandPalette.RegisterCommand("edit.encodeUrl", "Edit: URL Encode Selection/Document", () => EncodeUrl());
        CommandPalette.RegisterCommand("edit.decodeUrl", "Edit: URL Decode Selection/Document", () => DecodeUrl());
        CommandPalette.RegisterCommand("edit.encodeHtml", "Edit: HTML Encode Selection/Document", () => EncodeHtml());
        CommandPalette.RegisterCommand("edit.decodeHtml", "Edit: HTML Decode Selection/Document", () => DecodeHtml());
        CommandPalette.RegisterCommand("edit.encodeHex", "Edit: Hex Encode Selection/Document", () => EncodeHex());
        CommandPalette.RegisterCommand("edit.decodeHex", "Edit: Hex Decode Selection/Document", () => DecodeHex());
        CommandPalette.RegisterCommand("edit.inspectJwt", "Edit: Decode & Inspect JWT Token", () => InspectJwtSelection());
        CommandPalette.RegisterCommand("edit.formatJson", "Edit: Format / Beautify JSON", () => FormatJsonText());
        CommandPalette.RegisterCommand("edit.minifyJson", "Edit: Minify JSON", () => MinifyJsonText());
        CommandPalette.RegisterCommand("edit.formatXml", "Edit: Format / Beautify XML", () => FormatXmlText());
        CommandPalette.RegisterCommand("edit.minifyXml", "Edit: Minify XML", () => MinifyXmlText());
        CommandPalette.RegisterCommand("edit.toggleMacroRecord", "Macro: Start / Stop Recording", () => ToggleMacroRecording(), "Ctrl+Shift+R");
        CommandPalette.RegisterCommand("edit.playMacro", "Macro: Play Last Recorded Macro", () => PlayLastMacro(), "Ctrl+Shift+Q");
        CommandPalette.RegisterCommand("terminal.sendSelection", "Terminal: Send Selection / Line to Terminal", () => { _ = SendSelectionToTerminalAsync(); }, "Ctrl+Alt+Enter");
        CommandPalette.RegisterCommand("edit.compareClipboard", "Compare: Active File with Clipboard", () => { _ = CompareWithClipboardAsync(); });
        CommandPalette.RegisterCommand("edit.compareSaved", "Compare: Active File with Saved on Disk", () => CompareWithSavedOnDisk());
        CommandPalette.RegisterCommand("edit.resolveConflicts", "Git: Resolve Merge Conflicts Visually", () => ResolveMergeConflictsInActiveFile());
        CommandPalette.RegisterCommand("editor.toggleVimMode", "Editor: Toggle Vim Modal Editing Mode", () => ToggleVimMode(), "Ctrl+Alt+V");
        CommandPalette.RegisterCommand("view.toggleProblems", "View: Focus Problems & Build Tasks", () => FocusDockable(_dockFactory.ProblemsTool));
        CommandPalette.RegisterCommand("ai.chat", "View: Focus AI Coding Assistant", () => FocusAiChat(), "Ctrl+Alt+I");
        CommandPalette.RegisterCommand("ai.inlineEdit", "AI: Inline Code Edit", () => GetActiveEditorDocument()?.OpenAiInlineEdit(), "Ctrl+K");
        CommandPalette.RegisterCommand("ai.ghostTrigger", "AI: Trigger Inline Ghost Autocomplete", () => { var d = GetActiveEditorDocument(); if (d != null) _ = HandleAiGhostCompletionAsync(d); }, "Alt+OemBackslash");
        CommandPalette.RegisterCommand("lsp.definition", "Code: Go to Definition (LSP)", () => { var d = GetActiveEditorDocument(); if (d != null) _ = HandleLspGoToDefinitionAsync(d); }, "F12");
        CommandPalette.RegisterCommand("lsp.references", "Code: Find All References (LSP)", () => { var d = GetActiveEditorDocument(); if (d != null) _ = HandleLspFindReferencesAsync(d); }, "Shift+F12");
        CommandPalette.RegisterCommand("lsp.rename", "Code: Rename Symbol (LSP)", () => GetActiveEditorDocument()?.OpenRenameOverlay(), "F2");
        CommandPalette.RegisterCommand("lsp.completion", "Code: Trigger Code Completion (LSP)", () => { var d = GetActiveEditorDocument(); if (d != null) _ = HandleLspCompletionAsync(d); }, "Ctrl+Space");
        CommandPalette.RegisterCommand("build.runTask", "Build: Run Project Build Task", () => RunWorkspaceBuildTask(), "Ctrl+Alt+B");
        CommandPalette.RegisterCommand("view.toggleWordWrap", "View: Toggle Word Wrap", () => ToggleWordWrap(), "Alt+Z");
        CommandPalette.RegisterCommand("view.toggleBottomPanel", "View: Toggle Bottom Panel", () => ToggleBottomPane(), "Ctrl+J");
        CommandPalette.RegisterCommand("view.resetPanes", "View: Reset Panel to Default sizes", () => ResetPaneLayout());
        CommandPalette.RegisterCommand("view.extensions", "View: Manage Extensions...", () => ShowExtensionsModal());
        CommandPalette.RegisterCommand("theme.lonelyDark", "Preferences: Color Theme - Lonely Dark", () => SetLonelyDarkTheme());
        CommandPalette.RegisterCommand("theme.solarizedContrast", "Preferences: Color Theme - Solarized Contrast", () => SetSolarizedContrastTheme());
        CommandPalette.RegisterCommand("app.checkForUpdates", "Help: Check for Updates...", () => { _ = CheckForUpdatesExplicitAsync(); });
        CommandPalette.RegisterCommand("app.license", "Help: Software License & Entitlements...", () => OpenLicenseModal());
        CommandPalette.RegisterCommand("view.commandpalette", "View: Open Command Palette", () => CommandPalette.Open(), "Ctrl+P");
        CommandPalette.RegisterCommand("view.toggleExplorer", "View: Focus Explorer", () => FocusDockable(_dockFactory.ExplorerTool));
        CommandPalette.RegisterCommand("view.toggleTerminal", "View: Focus Terminal", () => FocusDockable(_dockFactory.TerminalTool));
        CommandPalette.RegisterCommand("view.toggleOutput", "View: Focus Output", () => FocusDockable(_dockFactory.OutputTool));
        CommandPalette.RegisterCommand("edit.undo", "Edit: Undo", () => Undo(), "Ctrl+Z");
        CommandPalette.RegisterCommand("edit.redo", "Edit: Redo", () => Redo(), "Ctrl+Y");
        CommandPalette.RegisterCommand("edit.cut", "Edit: Cut", () => Cut(), "Ctrl+X");
        CommandPalette.RegisterCommand("edit.copy", "Edit: Copy", () => Copy(), "Ctrl+C");
        CommandPalette.RegisterCommand("edit.paste", "Edit: Paste", () => Paste(), "Ctrl+V");
        CommandPalette.RegisterCommand("edit.selectAll", "Edit: Select All", () => SelectAll(), "Ctrl+A");
        CommandPalette.RegisterCommand("editor.fold", "Editor: Fold Current Block", () => FoldCurrentBlock(), "Ctrl+Shift+OemOpenBrackets");
        CommandPalette.RegisterCommand("editor.unfold", "Editor: Unfold Current Block", () => UnfoldCurrentBlock(), "Ctrl+Shift+OemCloseBrackets");
        CommandPalette.RegisterCommand("editor.foldAll", "Editor: Fold All Blocks", () => FoldAll());
        CommandPalette.RegisterCommand("editor.unfoldAll", "Editor: Unfold All Blocks", () => UnfoldAll());
        CommandPalette.RegisterCommand("view.toggleTodo", "View: Focus TODO Tasks", () => FocusDockable(_dockFactory.TodoTool));
        CommandPalette.RegisterCommand("view.toggleDebugger", "View: Focus Run & Debug", () => FocusDockable(_dockFactory.DebuggerTool));
        CommandPalette.RegisterCommand("view.toggleNetworkSuite", "View: Focus Network & Sockets Workbench", () => FocusDockable(_dockFactory.NetworkSuiteTool));
        CommandPalette.RegisterCommand("view.toggleDocker", "View: Focus Docker & Container Workbench", () => FocusDockable(_dockFactory.DockerTool), "Ctrl+Shift+K");
        CommandPalette.RegisterCommand("view.toggleRegex", "View: Focus RegEx & Text Utility Laboratory", () => FocusDockable(_dockFactory.RegexTool));
        CommandPalette.RegisterCommand("view.toggleSqlStudio", "View: Focus SQL & Database Studio", () => FocusDockable(_dockFactory.SqlStudioTool), "Ctrl+Shift+B");
        CommandPalette.RegisterCommand("view.toggleDiagnostics", "View: Focus Process Diagnostics & Profiler", () => FocusDockable(_dockFactory.DiagnosticsTool), "Ctrl+Shift+M");
        CommandPalette.RegisterCommand("view.toggleMockServer", "View: Focus API Mock Server & Traffic Studio", () => FocusDockable(_dockFactory.MockServerTool));
        CommandPalette.RegisterCommand("view.toggleRestClient", "View: Focus REST Client & API Runner", () => FocusRestClient(), "Ctrl+Alt+R");
        CommandPalette.RegisterCommand("view.toggleHexViewer", "View: Focus Binary & Hex Inspector", () => FocusHexViewer(), "Ctrl+Shift+H");
        CommandPalette.RegisterCommand("view.toggleSqliteExplorer", "View: Focus SQLite Database Explorer", () => FocusSqliteExplorer());
        CommandPalette.RegisterCommand("view.toggleColorPicker", "View: Focus Color Palette & Picker", () => FocusColorPicker(), "Ctrl+Alt+C");
        CommandPalette.RegisterCommand("view.toggleSearch", "View: Focus Search in Files", () => FocusSearch(), "Ctrl+Shift+F");
        CommandPalette.RegisterCommand("view.toggleGit", "View: Focus Source Control", () => FocusGit(), "Ctrl+Shift+G");
        CommandPalette.RegisterCommand("git.refresh", "Git: Refresh Status", () => { _ = _dockFactory.GitTool?.RefreshAsync(); });
        CommandPalette.RegisterCommand("git.stageAll", "Git: Stage All Changes", () => { _ = _dockFactory.GitTool?.StageAllAsync(); });
        CommandPalette.RegisterCommand("git.unstageAll", "Git: Unstage All Changes", () => { _ = _dockFactory.GitTool?.UnstageAllAsync(); });
        CommandPalette.RegisterCommand("git.commit", "Git: Commit Staged Changes", () => { _ = _dockFactory.GitTool?.CommitAsync(); });
        CommandPalette.RegisterCommand("file.clearRecent", "File: Clear Recently Opened", () => ClearRecentItems());
        CommandPalette.RegisterCommand("file.closeTab", "File: Close Active Tab", () => CloseActiveTab(), "Ctrl+W");
        CommandPalette.RegisterCommand("file.reopenClosedTab", "File: Reopen Closed Tab", () => ReopenClosedTab(), "Ctrl+Shift+T");
        CommandPalette.RegisterCommand("file.restoreSession", "File: Restore Previous Session", () => RestorePreviousSession());
        CommandPalette.RegisterCommand("view.splitRight", "View: Split Editor Right", () => SplitEditorRight(), "Ctrl+OemBackslash");
        CommandPalette.RegisterCommand("view.splitDown", "View: Split Editor Down", () => SplitEditorDown());
        CommandPalette.RegisterCommand("view.toggleSplit", "View: Toggle Split Editor", () => ToggleSplitEditor());
        CommandPalette.RegisterCommand("view.moveDocumentToOtherPane", "View: Move Tab to Other Pane", () => MoveDocumentToOtherPane(), "Ctrl+Alt+Right");
        CommandPalette.RegisterCommand("view.outline", "View: Focus Symbol Outline", () => FocusOutline(), "Ctrl+Shift+O");
        CommandPalette.RegisterCommand("view.toggleMinimap", "View: Toggle Code Minimap", () => ToggleMinimap(), "Alt+M");
        CommandPalette.RegisterCommand("view.toggleCodeLens", "View: Toggle Semantic CodeLens", () => ToggleCodeLens());
        CommandPalette.RegisterCommand("view.settings", "Preferences: Open Settings (Ctrl+,)", () => OpenSettings(), "Ctrl+OemComma");
        CommandPalette.RegisterCommand("view.keymap", "Preferences: Keyboard Shortcuts", () => OpenKeymapSettings());
        CommandPalette.RegisterCommand("app.about", "Help: About AgduBugdu", () => ShowAboutModal());
    }

    [RelayCommand]
    public void OpenSettings(string? category = null)
    {
        SettingsModal.Open(category);
    }

    [RelayCommand]
    public void OpenKeymapSettings()
    {
        SettingsModal.Open("Keymap");
    }

    public IEnumerable<EditorDocumentViewModel> GetAllEditorDocuments()
    {
        if (_dockFactory.DocumentDock?.VisibleDockables != null)
        {
            foreach (var doc in _dockFactory.DocumentDock.VisibleDockables.OfType<EditorDocumentViewModel>())
                yield return doc;
        }

        if (_dockFactory.SecondaryDocumentDock?.VisibleDockables != null)
        {
            foreach (var doc in _dockFactory.SecondaryDocumentDock.VisibleDockables.OfType<EditorDocumentViewModel>())
                yield return doc;
        }
    }

    public void ApplySettingsToEnvironment()
    {
        var settings = _settingsService?.CurrentSettings;
        if (settings == null) return;

        // Apply theme
        if (settings.Theme.ThemeMode == "SolarizedContrast")
        {
            SetSolarizedContrastTheme();
        }
        else
        {
            SetLonelyDarkTheme();
        }

        // Apply custom accent color if valid
        if (!string.IsNullOrWhiteSpace(settings.Theme.AccentColorHex) && Avalonia.Media.Color.TryParse(settings.Theme.AccentColorHex, out var customAccent))
        {
            AccentBrush = new Avalonia.Media.SolidColorBrush(customAccent);
        }

        // Apply editor settings to all open documents
        IsVimModeEnabled = settings.Editor.EnableVimMode;
        foreach (var doc in GetAllEditorDocuments())
        {
            doc.ApplySettings(settings.Editor);
        }
        var active = GetActiveEditorDocument();
        if (active != null) VimStatusBadge = active.VimModeBadge;
        _dockFactory.AiChatTool?.RefreshProviderBadge();
    }

    [RelayCommand]
    public void Undo() => GetActiveEditorDocument()?.Undo();

    [RelayCommand]
    public void Redo() => GetActiveEditorDocument()?.Redo();

    [RelayCommand]
    public void Cut() => GetActiveEditorDocument()?.RequestCut();

    [RelayCommand]
    public void Copy() => GetActiveEditorDocument()?.RequestCopy();

    [RelayCommand]
    public void Paste() => GetActiveEditorDocument()?.RequestPaste();

    [RelayCommand]
    public void SelectAll() => GetActiveEditorDocument()?.RequestSelectAll();

    [RelayCommand]
    public void OpenFind()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            var sel = doc.GetSelectedTextFunc?.Invoke();
            doc.OpenFind(!string.IsNullOrEmpty(sel) ? sel : null);
        }
    }

    [RelayCommand]
    public void OpenReplace()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            var sel = doc.GetSelectedTextFunc?.Invoke();
            doc.OpenReplace(!string.IsNullOrEmpty(sel) ? sel : null);
        }
    }

    [RelayCommand]
    public void OpenGoToLine()
    {
        GetActiveEditorDocument()?.OpenGoToLine();
    }

    [RelayCommand]
    public void GoToMatchingBracket()
    {
        GetActiveEditorDocument()?.GoToMatchingBracket();
    }

    [RelayCommand]
    public void ToggleWordWrap()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.ToggleWordWrap();
            WordWrapStatus = doc.WordWrap ? "Wrap: On" : "Wrap: Off";
        }
    }

    // --- Phase 1: Text Power Tools, Macro Recorder & Terminal REPL ---

    [RelayCommand] public void SortLinesAscending() { GetActiveEditorDocument()?.SortLinesAscending(); StatusMessage = "Sorted lines (ascending)"; }
    [RelayCommand] public void SortLinesDescending() { GetActiveEditorDocument()?.SortLinesDescending(); StatusMessage = "Sorted lines (descending)"; }
    [RelayCommand] public void SortLinesNumeric() { GetActiveEditorDocument()?.SortLinesNumeric(); StatusMessage = "Sorted lines (numeric)"; }
    [RelayCommand] public void SortLinesCaseInsensitive() { GetActiveEditorDocument()?.SortLinesCaseInsensitive(); StatusMessage = "Sorted lines (case-insensitive)"; }
    [RelayCommand] public void DeduplicateLines() { GetActiveEditorDocument()?.DeduplicateLines(); StatusMessage = "Removed duplicate lines"; }
    [RelayCommand] public void RemoveEmptyLines() { GetActiveEditorDocument()?.RemoveEmptyLines(); StatusMessage = "Removed empty lines"; }
    [RelayCommand] public void TrimTrailingWhitespace() { GetActiveEditorDocument()?.TrimTrailingWhitespace(); StatusMessage = "Trimmed trailing whitespace"; }

    [RelayCommand] public void TransformToCamelCase() => GetActiveEditorDocument()?.TransformToCamelCase();
    [RelayCommand] public void TransformToPascalCase() => GetActiveEditorDocument()?.TransformToPascalCase();
    [RelayCommand] public void TransformToSnakeCase() => GetActiveEditorDocument()?.TransformToSnakeCase();
    [RelayCommand] public void TransformToKebabCase() => GetActiveEditorDocument()?.TransformToKebabCase();
    [RelayCommand] public void TransformToConstantCase() => GetActiveEditorDocument()?.TransformToConstantCase();
    [RelayCommand] public void TransformToTitleCase() => GetActiveEditorDocument()?.TransformToTitleCase();

    [RelayCommand] public void EncodeBase64() => GetActiveEditorDocument()?.EncodeBase64();
    [RelayCommand] public void DecodeBase64() => GetActiveEditorDocument()?.DecodeBase64();
    [RelayCommand] public void EncodeUrl() => GetActiveEditorDocument()?.EncodeUrl();
    [RelayCommand] public void DecodeUrl() => GetActiveEditorDocument()?.DecodeUrl();
    [RelayCommand] public void EncodeHtml() => GetActiveEditorDocument()?.EncodeHtml();
    [RelayCommand] public void DecodeHtml() => GetActiveEditorDocument()?.DecodeHtml();
    [RelayCommand] public void EncodeHex() => GetActiveEditorDocument()?.EncodeHex();
    [RelayCommand] public void DecodeHex() => GetActiveEditorDocument()?.DecodeHex();
    [RelayCommand] public void FormatJsonText() => GetActiveEditorDocument()?.FormatJsonText();
    [RelayCommand] public void MinifyJsonText() => GetActiveEditorDocument()?.MinifyJsonText();
    [RelayCommand] public void FormatXmlText() => GetActiveEditorDocument()?.FormatXmlText();
    [RelayCommand] public void MinifyXmlText() => GetActiveEditorDocument()?.MinifyXmlText();

    [RelayCommand]
    public void InspectJwtSelection()
    {
        var doc = GetActiveEditorDocument();
        if (doc == null) return;

        string candidate = doc.SelectedLength > 0
            ? (doc.GetSelectedTextFunc?.Invoke() ?? doc.GetSelectionOrCurrentLine(out _, out _))
            : doc.GetSelectionOrCurrentLine(out _, out _);

        var jwt = AgduBugdu.Core.Utilities.TextUtilitiesEngine.DecodeJwt(candidate);
        if (!jwt.IsValid)
        {
            StatusMessage = jwt.ErrorMessage ?? "Invalid JWT token";
            return;
        }

        string report =
            $"// JWT Inspection Result\n" +
            $"// Algorithm: {jwt.Algorithm}\n" +
            $"// Issued At (UTC): {jwt.IssuedAt?.ToString("u") ?? "N/A"}\n" +
            $"// Expires (UTC): {jwt.Expiration?.ToString("u") ?? "N/A"} {(jwt.IsExpired ? "[EXPIRED]" : "[VALID]")}\n\n" +
            $"// Header:\n{jwt.HeaderJson}\n\n" +
            $"// Payload:\n{jwt.PayloadJson}\n";

        CreateNewDocument("jwt-decoded.json", report);
        StatusMessage = jwt.IsExpired ? "JWT decoded (EXPIRED)" : "JWT decoded successfully";
    }

    [RelayCommand]
    public void ToggleMacroRecording()
    {
        bool recording = MacroRecorder.ToggleRecording();
        IsMacroRecording = recording;
        StatusMessage = recording
            ? "● Macro Recording started — press Ctrl+Shift+R to stop"
            : $"■ Macro Recorded ({MacroRecorder.CurrentStepCount} step(s)) — press Ctrl+Shift+Q to replay";
    }

    [RelayCommand]
    public void PlayLastMacro()
    {
        if (MacroRecorder.IsRecording)
        {
            MacroRecorder.StopRecording();
            IsMacroRecording = false;
        }

        if (!MacroRecorder.HasMacro)
        {
            StatusMessage = "No macro recorded yet. Press Ctrl+Shift+R to record.";
            return;
        }

        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.RequestMacroPlayback(MacroRecorder.LastMacro);
            StatusMessage = $"Replayed macro ({MacroRecorder.LastMacro.Count} step(s))";
        }
    }

    [RelayCommand]
    public async Task SendSelectionToTerminalAsync()
    {
        var doc = GetActiveEditorDocument();
        if (doc == null || _dockFactory.TerminalTool == null) return;

        string text = doc.GetSelectionOrCurrentLine(out bool hadSelection, out int nextLine);
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusMessage = "Nothing to send to terminal.";
            return;
        }

        FocusTerminal();
        await _dockFactory.TerminalTool.ExecuteTextAsync(text);

        if (!hadSelection && nextLine != doc.Line)
        {
            doc.NavigateTo(nextLine, 1);
        }

        StatusMessage = hadSelection ? "Sent selection to active terminal" : "Sent line to active terminal";
    }

    // --- Phase 2: Universal Diff, 3-Way Merge Conflicts & Vim Mode ---

    public void CompareFiles(string leftPath, string rightPath)
    {
        if (!File.Exists(leftPath) || !File.Exists(rightPath))
        {
            StatusMessage = "Cannot compare: one or both files do not exist.";
            return;
        }

        var diffDoc = new DiffDocumentViewModel();
        diffDoc.LoadComparison(
            Path.GetFileName(leftPath), File.ReadAllText(leftPath),
            Path.GetFileName(rightPath), File.ReadAllText(rightPath),
            leftPath, rightPath);

        _dockFactory.AddDockable(_dockFactory.DocumentDock!, diffDoc);
        _dockFactory.SetActiveDockable(diffDoc);
        StatusMessage = $"Comparing {Path.GetFileName(leftPath)} ↔ {Path.GetFileName(rightPath)}";
    }

    [RelayCommand]
    public async Task CompareWithClipboardAsync()
    {
        var doc = GetActiveEditorDocument();
        if (doc == null) return;

        var topLevel = GetTopLevel();
        string? clipText = topLevel?.Clipboard != null ? await topLevel.Clipboard.GetTextAsync() : null;
        if (clipText == null)
        {
            StatusMessage = "Clipboard does not contain text to compare.";
            return;
        }

        var diffDoc = new DiffDocumentViewModel();
        diffDoc.LoadComparison("Clipboard", clipText, doc.FileName, doc.GetText());
        _dockFactory.AddDockable(_dockFactory.DocumentDock!, diffDoc);
        _dockFactory.SetActiveDockable(diffDoc);
        StatusMessage = $"Comparing Clipboard ↔ {doc.FileName}";
    }

    [RelayCommand]
    public void CompareWithSavedOnDisk()
    {
        var doc = GetActiveEditorDocument();
        if (doc == null || string.IsNullOrEmpty(doc.FilePath) || !File.Exists(doc.FilePath))
        {
            StatusMessage = "Active document is not saved on disk.";
            return;
        }

        var diffDoc = new DiffDocumentViewModel();
        diffDoc.LoadComparison($"{doc.FileName} (On Disk)", File.ReadAllText(doc.FilePath), $"{doc.FileName} (Working)", doc.GetText());
        _dockFactory.AddDockable(_dockFactory.DocumentDock!, diffDoc);
        _dockFactory.SetActiveDockable(diffDoc);
        StatusMessage = $"Comparing {doc.FileName} (Disk ↔ Working)";
    }

    [RelayCommand]
    public void ResolveMergeConflictsInActiveFile()
    {
        var doc = GetActiveEditorDocument();
        if (doc == null) return;
        OpenMergeConflictResolver(doc);
    }

    public void OpenMergeConflictResolver(EditorDocumentViewModel doc)
    {
        string text = doc.GetText();
        if (!TextDiffEngine.HasMergeConflicts(text))
        {
            StatusMessage = $"No Git merge conflict markers found in {doc.FileName}.";
            return;
        }

        var diffDoc = new DiffDocumentViewModel();
        diffDoc.LoadMergeConflicts(doc.FileName, text, doc.FilePath);
        diffDoc.MergeApplied += (s, args) =>
        {
            doc.SetText(args.ResolvedText);
            if (!string.IsNullOrEmpty(args.FilePath) && File.Exists(args.FilePath))
            {
                doc.Save();
            }
            doc.RefreshMergeConflictState();
            StatusMessage = $"Merge resolution applied to {doc.FileName}.";
        };

        _dockFactory.AddDockable(_dockFactory.DocumentDock!, diffDoc);
        _dockFactory.SetActiveDockable(diffDoc);
        StatusMessage = $"Opened Visual Merge Conflict Resolver for {doc.FileName}";
    }

    [RelayCommand]
    public void ToggleVimMode()
    {
        IsVimModeEnabled = !IsVimModeEnabled;
        if (_settingsService != null)
        {
            _settingsService.CurrentSettings.Editor.EnableVimMode = IsVimModeEnabled;
            _settingsService.SaveSettings(_settingsService.CurrentSettings);
        }

        foreach (var doc in GetAllEditorDocuments())
        {
            doc.IsVimModeEnabled = IsVimModeEnabled;
            if (!IsVimModeEnabled)
            {
                doc.VimEngine.ResetToNormal();
            }
            doc.RefreshVimStatus();
        }

        var active = GetActiveEditorDocument();
        VimStatusBadge = active?.VimModeBadge ?? "NORMAL";
        StatusMessage = IsVimModeEnabled ? "Vim Modal Editing enabled (Esc = Normal, i = Insert, :w = Save)" : "Vim Modal Editing disabled";
    }

    private async void ExecuteVimExCommand(EditorDocumentViewModel doc, string cmd)
    {
        switch (cmd)
        {
            case "w":
                await SaveFileAsync();
                break;
            case "q":
                CloseActiveTab();
                break;
            case "q!":
                CloseActiveTab();
                break;
            case "wq":
            case "x":
                await SaveFileAsync();
                CloseActiveTab();
                break;
            case "set nu":
            case "set number":
                doc.ShowLineNumbers = true;
                StatusMessage = "Vim: line numbers enabled";
                break;
            case "set nonu":
            case "set nonumber":
                doc.ShowLineNumbers = false;
                StatusMessage = "Vim: line numbers disabled";
                break;
            default:
                StatusMessage = $"Unknown Vim command: :{cmd}";
                break;
        }
    }

    // --- Phase 3: LSP Intelligence, Native AI Engine & Build Tasks ---

    private void HookLspAndAiTools()
    {
        _lspManager.DiagnosticsUpdated += (s, filePath) =>
        {
            var all = _lspManager.GetAllDiagnostics();
            var forFile = _lspManager.GetDiagnosticsForFile(filePath);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _dockFactory.ProblemsTool?.UpdateDiagnostics(all);
                foreach (var openDoc in GetAllEditorDocuments())
                {
                    if (string.Equals(openDoc.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                    {
                        openDoc.UpdateDiagnostics(forFile);
                    }
                }
            });
        };

        _lspManager.ServerStatusChanged += (s, status) =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_dockFactory.ProblemsTool != null)
                    _dockFactory.ProblemsTool.LspStatusText = status;
                StatusMessage = status;
            });
        };

        if (_dockFactory.ProblemsTool != null)
        {
            _dockFactory.ProblemsTool.DiagnosticSelected += (s, diag) =>
            {
                if (!string.IsNullOrEmpty(diag.FilePath) && File.Exists(diag.FilePath))
                {
                    OpenFile(diag.FilePath, diag.OneBasedLine, diag.OneBasedColumn);
                }
            };
            _dockFactory.ProblemsTool.BuildDiagnosticsUpdated += (s, list) =>
            {
                foreach (var grp in list.GroupBy(d => d.FilePath, StringComparer.OrdinalIgnoreCase))
                {
                    _lspManager.SetDiagnosticsForFile(grp.Key, grp.ToList());
                }
            };
        }

        if (_dockFactory.AiChatTool != null)
        {
            _dockFactory.AiChatTool.GetSettingsFunc = () => _settingsService.CurrentSettings.Ai;
            _dockFactory.AiChatTool.SaveSettingsAction = aiSettings =>
            {
                _settingsService.CurrentSettings.Ai = aiSettings.Clone();
                _settingsService.SaveSettings(_settingsService.CurrentSettings);
            };
            _dockFactory.AiChatTool.GetWorkspaceRootFunc = () => _workspaceService.CurrentDirectory;
            _dockFactory.AiChatTool.GetDiagnosticsFunc = () => _lspManager.GetAllDiagnostics();
            _dockFactory.AiChatTool.GetActiveDocumentContextFunc = () =>
            {
                var d = GetActiveEditorDocument();
                if (d == null) return null;
                string sel = d.SelectedLength > 0 ? (d.GetSelectedTextFunc?.Invoke() ?? string.Empty) : string.Empty;
                return (d.FilePath, d.GetText(), sel);
            };
            _dockFactory.AiChatTool.InsertCodeRequested += (s, code) =>
            {
                GetActiveEditorDocument()?.InsertText(code);
                StatusMessage = "Inserted AI code snippet at cursor.";
            };
            _dockFactory.AiChatTool.OpenAiSettingsRequested += (s, e) => OpenSettings("AI");
            _dockFactory.AiChatTool.RefreshProviderBadge();
        }
    }

    [RelayCommand]
    public void FocusProblems()
    {
        _dockFactory.RestoreBottomPane(_dockFactory.ProblemsTool);
        StatusMessage = "Focused Problems & Build Tasks";
    }

    [RelayCommand]
    public void FocusAiChat()
    {
        _dockFactory.RestoreLeftPane(_dockFactory.AiChatTool);
        StatusMessage = "Focused AI Coding Assistant";
    }

    [RelayCommand]
    public void RunWorkspaceBuildTask()
    {
        if (_dockFactory.ProblemsTool == null) return;
        _dockFactory.RestoreBottomPane(_dockFactory.ProblemsTool);
        _ = _dockFactory.ProblemsTool.RunSelectedTaskAsync();
    }

    [RelayCommand]
    public void TriggerLspDefinition()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null) _ = HandleLspGoToDefinitionAsync(doc);
    }

    [RelayCommand]
    public void TriggerLspReferences()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null) _ = HandleLspFindReferencesAsync(doc);
    }

    [RelayCommand]
    public void TriggerLspRename() => GetActiveEditorDocument()?.OpenRenameOverlay();

    [RelayCommand]
    public void TriggerLspCompletion()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null) _ = HandleLspCompletionAsync(doc);
    }

    [RelayCommand]
    public void TriggerAiInlineEdit() => GetActiveEditorDocument()?.OpenAiInlineEdit();

    [RelayCommand]
    public void TriggerAiGhostCompletion()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null) _ = HandleAiGhostCompletionAsync(doc);
    }

    private async Task HandleLspGoToDefinitionAsync(EditorDocumentViewModel doc)
    {
        if (string.IsNullOrEmpty(doc.FilePath) || _settingsService.CurrentSettings.Lsp.Enabled == false)
        {
            StatusMessage = "LSP requires a saved file and LSP enabled in Settings.";
            return;
        }

        var client = await _lspManager.EnsureClientForFileAsync(doc.FilePath);
        if (client == null) return;

        var locations = await client.GetDefinitionAsync(doc.FilePath, doc.Line, doc.Column);
        if (locations.Count > 0)
        {
            var first = locations[0];
            OpenFile(first.FilePath, first.Range.Start.Line + 1, first.Range.Start.Character + 1);
            StatusMessage = $"Jumped to definition in {Path.GetFileName(first.FilePath)}:{first.Range.Start.Line + 1}";
        }
        else
        {
            StatusMessage = "No definition found by LSP.";
        }
    }

    private async Task HandleLspFindReferencesAsync(EditorDocumentViewModel doc)
    {
        if (string.IsNullOrEmpty(doc.FilePath)) return;
        var client = await _lspManager.EnsureClientForFileAsync(doc.FilePath);
        if (client == null) return;

        var refs = await client.GetReferencesAsync(doc.FilePath, doc.Line, doc.Column);
        if (refs.Count == 0)
        {
            StatusMessage = "No references returned by LSP.";
            return;
        }

        var diags = refs.Select(r => new LspDiagnostic
        {
            FilePath = r.FilePath,
            Range = r.Range,
            Severity = LspDiagnosticSeverity.Information,
            Source = "Reference",
            Message = $"Symbol reference ({Path.GetFileName(r.FilePath)}:{r.Range.Start.Line + 1})"
        }).ToList();

        _dockFactory.ProblemsTool?.UpdateDiagnostics(diags);
        FocusProblems();
        StatusMessage = $"Found {refs.Count} reference(s)";
    }

    private async Task HandleLspRenameAsync(EditorDocumentViewModel doc, string newName)
    {
        if (string.IsNullOrEmpty(doc.FilePath)) return;
        var client = await _lspManager.EnsureClientForFileAsync(doc.FilePath);
        if (client == null) return;

        var wsEdit = await client.RenameSymbolAsync(doc.FilePath, doc.Line, doc.Column, newName);
        if (wsEdit == null || wsEdit.Changes.Count == 0)
        {
            StatusMessage = "LSP returned no edits for rename.";
            return;
        }

        int totalEdits = 0;
        foreach (var kvp in wsEdit.Changes)
        {
            string targetPath = kvp.Key;
            var edits = kvp.Value
                .OrderByDescending(e => e.Range.Start.Line)
                .ThenByDescending(e => e.Range.Start.Character)
                .ToList();

            var openDoc = GetAllEditorDocuments().FirstOrDefault(d => string.Equals(d.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
            if (openDoc != null)
            {
                ApplyLspEditsToTextDocument(openDoc.TextDocument, edits);
                openDoc.CheckModified();
                totalEdits += edits.Count;
            }
            else if (File.Exists(targetPath))
            {
                var td = new AvaloniaEdit.Document.TextDocument(File.ReadAllText(targetPath));
                ApplyLspEditsToTextDocument(td, edits);
                File.WriteAllText(targetPath, td.Text);
                totalEdits += edits.Count;
            }
        }

        StatusMessage = $"Renamed symbol to '{newName}' ({totalEdits} edit(s) across {wsEdit.Changes.Count} file(s))";
    }

    private static void ApplyLspEditsToTextDocument(AvaloniaEdit.Document.TextDocument td, List<LspTextEdit> descendingEdits)
    {
        td.BeginUpdate();
        try
        {
            foreach (var edit in descendingEdits)
            {
                int sLine = Math.Clamp(edit.Range.Start.Line + 1, 1, td.LineCount);
                int eLine = Math.Clamp(edit.Range.End.Line + 1, 1, td.LineCount);
                var sDocLine = td.GetLineByNumber(sLine);
                var eDocLine = td.GetLineByNumber(eLine);
                int startOff = Math.Clamp(sDocLine.Offset + edit.Range.Start.Character, sDocLine.Offset, sDocLine.EndOffset);
                int endOff = Math.Clamp(eDocLine.Offset + edit.Range.End.Character, eDocLine.Offset, eDocLine.EndOffset);
                if (endOff >= startOff)
                {
                    td.Replace(startOff, endOff - startOff, edit.NewText);
                }
            }
        }
        finally
        {
            td.EndUpdate();
        }
    }

    private async Task HandleLspCompletionAsync(EditorDocumentViewModel doc)
    {
        if (string.IsNullOrEmpty(doc.FilePath)) return;
        var client = await _lspManager.EnsureClientForFileAsync(doc.FilePath);
        if (client == null) return;

        var items = await client.GetCompletionsAsync(doc.FilePath, doc.Line, doc.Column);
        doc.LspCompletions.Clear();
        foreach (var item in items.Take(40))
        {
            doc.LspCompletions.Add(item);
        }

        doc.IsLspCompletionVisible = doc.LspCompletions.Count > 0;
        if (!doc.IsLspCompletionVisible)
        {
            StatusMessage = "No completion items available at cursor.";
        }
    }

    private async Task HandleLspHoverAsync(EditorDocumentViewModel doc, int line, int col)
    {
        if (string.IsNullOrEmpty(doc.FilePath)) return;
        var client = await _lspManager.EnsureClientForFileAsync(doc.FilePath);
        if (client == null) return;

        string? hover = await client.GetHoverAsync(doc.FilePath, line, col);
        if (!string.IsNullOrWhiteSpace(hover))
        {
            doc.HoverTooltipText = hover;
            doc.IsHoverTooltipVisible = true;
        }
    }

    private async Task HandleAiInlineEditAsync(EditorDocumentViewModel doc, string targetCode, string prompt)
    {
        var resp = await _aiService.EditCodeAsync(_settingsService.CurrentSettings.Ai, doc.FilePath, targetCode, prompt);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            doc.IsAiInlineBusy = false;
            if (resp.Success)
            {
                doc.AiInlineProposedCode = resp.Content;
                doc.HasAiInlineProposal = true;
                doc.AiInlineStatus = $"Ready ({resp.ModelUsed})";
            }
            else
            {
                doc.HasAiInlineProposal = false;
                doc.AiInlineStatus = $"⚠ {resp.ErrorMessage}";
            }
        });
    }

    private async Task HandleAiGhostCompletionAsync(EditorDocumentViewModel doc)
    {
        string full = doc.GetText();
        int offset = Math.Clamp(doc.CaretOffset, 0, full.Length);
        string prefix = full.Substring(0, offset);
        string suffix = full.Substring(offset);

        StatusMessage = "AI: Requesting inline completion...";
        var resp = await _aiService.CompleteInlineAsync(_settingsService.CurrentSettings.Ai, doc.FilePath, prefix, suffix);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (resp.Success && !string.IsNullOrEmpty(resp.Content))
            {
                doc.GhostSuggestionOffset = Math.Clamp(doc.CaretOffset, 0, doc.GetText().Length);
                doc.GhostSuggestion = resp.Content;
                StatusMessage = "AI ghost completion ready (Tab to accept, Esc to dismiss)";
            }
            else
            {
                doc.DismissGhostText();
                StatusMessage = resp.ErrorMessage ?? "No inline completion returned.";
            }
        });
    }

    [RelayCommand]
    public void ToggleLineComment()
    {
        GetActiveEditorDocument()?.ToggleLineComment();
    }

    [RelayCommand]
    public void ToggleBlockComment()
    {
        GetActiveEditorDocument()?.ToggleBlockComment();
    }

    [RelayCommand]
    public void MoveLineUp()
    {
        GetActiveEditorDocument()?.MoveLineUp();
    }

    [RelayCommand]
    public void MoveLineDown()
    {
        GetActiveEditorDocument()?.MoveLineDown();
    }

    [RelayCommand]
    public void DuplicateLineUp()
    {
        GetActiveEditorDocument()?.DuplicateLineUp();
    }

    [RelayCommand]
    public void DuplicateLineDown()
    {
        GetActiveEditorDocument()?.DuplicateLineDown();
    }

    [RelayCommand]
    public void DeleteLine()
    {
        GetActiveEditorDocument()?.DeleteLine();
    }

    [RelayCommand]
    public void JoinLines()
    {
        GetActiveEditorDocument()?.JoinLines();
    }

    [RelayCommand]
    public void TransformUppercase()
    {
        GetActiveEditorDocument()?.TransformUppercase();
    }

    [RelayCommand]
    public void TransformLowercase()
    {
        GetActiveEditorDocument()?.TransformLowercase();
    }

    [RelayCommand]
    public void FoldCurrentBlock() => GetActiveEditorDocument()?.FoldCurrentBlock();

    [RelayCommand]
    public void UnfoldCurrentBlock() => GetActiveEditorDocument()?.UnfoldCurrentBlock();

    [RelayCommand]
    public void FoldAll() => GetActiveEditorDocument()?.FoldAll();

    [RelayCommand]
    public void UnfoldAll() => GetActiveEditorDocument()?.UnfoldAll();

    [RelayCommand]
    public void ConvertToCrlf()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.ConvertToCrlf();
            LineEndingStatus = doc.LineEnding;
            StatusMessage = "Converted line endings to CRLF";
        }
    }

    [RelayCommand]
    public void ConvertToLf()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.ConvertToLf();
            LineEndingStatus = doc.LineEnding;
            StatusMessage = "Converted line endings to LF";
        }
    }

    [RelayCommand]
    public void SetTabSize(string sizeStr)
    {
        if (int.TryParse(sizeStr, out int size))
        {
            var doc = GetActiveEditorDocument();
            if (doc != null)
            {
                doc.SetTabSize(size);
                IndentStatus = doc.UseSpacesForTabs ? $"Spaces: {doc.TabSize}" : $"Tabs: {doc.TabSize}";
                StatusMessage = $"Set Tab Size to {size}";
            }
        }
    }

    [RelayCommand]
    public void ConvertTabsToSpaces()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.ConvertTabsToSpaces();
            IndentStatus = $"Spaces: {doc.TabSize}";
            StatusMessage = "Converted tabs to spaces";
        }
    }

    [RelayCommand]
    public void ConvertSpacesToTabs()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.ConvertSpacesToTabs();
            IndentStatus = $"Tabs: {doc.TabSize}";
            StatusMessage = "Converted spaces to tabs";
        }
    }

    [RelayCommand]
    public void SetEncoding(string encoding)
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.SetEncoding(encoding);
            Encoding = doc.EncodingName;
            StatusMessage = $"Encoding: {encoding}";
        }
    }

    [RelayCommand]
    public void MinimizeBottomPane()
    {
        _dockFactory.MinimizeBottomPane();
        StatusMessage = "Bottom panel minimized";
    }

    [RelayCommand]
    public void ToggleBottomPane()
    {
        _dockFactory.ToggleBottomPane();
        StatusMessage = _dockFactory.IsBottomPaneMinimized ? "Bottom panel minimized" : "Bottom panel restored";
    }

    [RelayCommand]
    public void FocusExplorer() => FocusDockable(_dockFactory.ExplorerTool);

    [RelayCommand]
    public void FocusSearch() => FocusDockable(_dockFactory.SearchTool);

    [RelayCommand]
    public void FocusGit() => FocusDockable(_dockFactory.GitTool);

    [RelayCommand]
    public void FocusTerminal() => FocusDockable(_dockFactory.TerminalTool);

    [RelayCommand]
    public void FocusOutput() => FocusDockable(_dockFactory.OutputTool);

    [RelayCommand]
    public void FocusTodo() => FocusDockable(_dockFactory.TodoTool);

    [RelayCommand]
    public void FocusDebugger() => FocusDockable(_dockFactory.DebuggerTool);

    [RelayCommand]
    public void FocusNetworkSuite() => FocusDockable(_dockFactory.NetworkSuiteTool);

    [RelayCommand]
    public void FocusDocker() => FocusDockable(_dockFactory.DockerTool);

    [RelayCommand]
    public void FocusRegexTool() => FocusDockable(_dockFactory.RegexTool);

    [RelayCommand]
    public void FocusSqlStudio() => FocusDockable(_dockFactory.SqlStudioTool);

    [RelayCommand]
    public void FocusDiagnostics() => FocusDockable(_dockFactory.DiagnosticsTool);

    [RelayCommand]
    public void FocusMockServer() => FocusDockable(_dockFactory.MockServerTool);

    [RelayCommand]
    public void FocusRestClient() => FocusDockable(_dockFactory.RestClientTool);

    [RelayCommand]
    public void FocusHexViewer() => FocusDockable(_dockFactory.HexViewerTool);

    [RelayCommand]
    public void FocusSqliteExplorer() => FocusDockable(_dockFactory.SqliteExplorerTool);

    [RelayCommand]
    public void FocusColorPicker() => FocusDockable(_dockFactory.ColorPickerTool);

    [RelayCommand]
    public void ShowExtensionsModal()
    {
        ExtensionsModal.Show();
    }

    [RelayCommand]
    public void ShowAboutModal()
    {
        AboutModal.Show();
    }

    [RelayCommand]
    public void SetLonelyDarkTheme()
    {
        ThemeManager.ApplyTheme(AppThemeMode.LonelyDark);
    }

    [RelayCommand]
    public void SetSolarizedContrastTheme()
    {
        ThemeManager.ApplyTheme(AppThemeMode.SolarizedContrast);
    }

    [RelayCommand]
    public void ToggleTheme()
    {
        if (ThemeManager.CurrentTheme.Mode == AppThemeMode.LonelyDark)
        {
            ThemeManager.ApplyTheme(AppThemeMode.SolarizedContrast);
        }
        else
        {
            ThemeManager.ApplyTheme(AppThemeMode.LonelyDark);
        }
    }

    [RelayCommand]
    public async Task CheckForUpdatesExplicitAsync()
    {
        StatusMessage = "Checking for updates...";
        var result = await _updateService.CheckForUpdatesAsync();
        if (result.IsUpdateAvailable)
        {
            UpdateModal.ShowUpdate(result);
            StatusMessage = $"Update v{result.LatestVersion} available!";
        }
        else
        {
            StatusMessage = $"You're on the latest version (v{AppVersionInfo.CurrentVersion})";
        }
    }

    [RelayCommand]
    public void OpenCommandPalette()
    {
        CommandPalette.Open();
    }

    [RelayCommand]
    public void RestartTerminal()
    {
        var terminalSettings = _settingsService?.CurrentSettings.Terminal;
        var dir = !string.IsNullOrWhiteSpace(terminalSettings?.StartDirectory) && Directory.Exists(terminalSettings.StartDirectory)
            ? terminalSettings.StartDirectory
            : _workspaceService.CurrentDirectory;

        _dockFactory.TerminalTool?.Restart(dir, terminalSettings?.ShellProgram, terminalSettings?.CustomArguments);
        StatusMessage = "Terminal restarted";
    }

    [RelayCommand]
    public async Task StartOrContinueDebuggingAsync()
    {
        if (_dockFactory.DebuggerTool != null)
        {
            FocusDockable(_dockFactory.DebuggerTool);
            await _dockFactory.DebuggerTool.StartOrContinueAsync();
        }
    }

    [RelayCommand]
    public async Task StepOverDebuggingAsync()
    {
        if (_dockFactory.DebuggerTool != null)
        {
            await _dockFactory.DebuggerTool.StepOverAsync();
        }
    }

    [RelayCommand]
    public async Task StepIntoDebuggingAsync()
    {
        if (_dockFactory.DebuggerTool != null)
        {
            await _dockFactory.DebuggerTool.StepIntoAsync();
        }
    }

    [RelayCommand]
    public async Task StopDebuggingAsync()
    {
        if (_dockFactory.DebuggerTool != null)
        {
            await _dockFactory.DebuggerTool.StopAsync();
        }
    }

    private void FocusDockable(IDockable? dockable)
    {
        if (dockable != null)
        {
            if (dockable == _dockFactory.ExplorerTool || dockable == _dockFactory.SearchTool ||
                dockable == _dockFactory.GitTool || dockable == _dockFactory.OutlineTool ||
                dockable == _dockFactory.SqliteExplorerTool || dockable == _dockFactory.ColorPickerTool)
            {
                _dockFactory.RestoreLeftPane(dockable);
            }
            if (dockable == _dockFactory.TerminalTool || dockable == _dockFactory.OutputTool ||
                dockable == _dockFactory.TodoTool || dockable == _dockFactory.DebuggerTool ||
                dockable == _dockFactory.NetworkSuiteTool || dockable == _dockFactory.DockerTool ||
                dockable == _dockFactory.RegexTool || dockable == _dockFactory.SqlStudioTool ||
                dockable == _dockFactory.DiagnosticsTool || dockable == _dockFactory.MockServerTool ||
                dockable == _dockFactory.RestClientTool || dockable == _dockFactory.HexViewerTool)
            {
                _dockFactory.RestoreBottomPane(dockable);
            }
            _dockFactory.SetActiveDockable(dockable);
            if (dockable.Owner is IDock ownerDock)
            {
                _dockFactory.SetFocusedDockable(ownerDock, dockable);
            }
        }
    }

    [RelayCommand]
    public void NewFile()
    {
        CreateNewDocument("Untitled.txt", string.Empty);
    }

    public void CreateNewDocument(string? defaultFileName = null, string? initialContent = null)
    {
        if (_dockFactory.DocumentDock != null)
        {
            var fileName = string.IsNullOrWhiteSpace(defaultFileName) ? "Untitled.txt" : defaultFileName;
            var newDoc = new EditorDocumentViewModel
            {
                FileName = fileName,
                Title = fileName,
                TextDocument = new AvaloniaEdit.Document.TextDocument(initialContent ?? string.Empty)
            };
            if (_settingsService?.CurrentSettings != null)
            {
                newDoc.ApplySettings(_settingsService.CurrentSettings.Editor);
            }
            AttachDocumentEvents(newDoc);
            _dockFactory.AddDockable(_dockFactory.DocumentDock, newDoc);
            _dockFactory.SetActiveDockable(newDoc);
            StatusMessage = $"Created {fileName}";
        }
    }

    public EditorDocumentViewModel? GetActiveEditorDocument()
    {
        if (_dockFactory.SecondaryDocumentDock?.ActiveDockable is EditorDocumentViewModel secDoc &&
            _dockFactory.ActiveDockable == secDoc)
        {
            return secDoc;
        }

        if (_dockFactory.DocumentDock?.ActiveDockable is EditorDocumentViewModel primDoc)
        {
            return primDoc;
        }

        if (_dockFactory.SecondaryDocumentDock?.ActiveDockable is EditorDocumentViewModel secFallback)
        {
            return secFallback;
        }

        return null;
    }

    public void SaveCurrentSession()
    {
        try
        {
            var session = new WorkspaceSessionData
            {
                WorkspaceFolderPath = _workspaceService.CurrentDirectory,
                IsSplitActive = _dockFactory.IsSplitActive,
                IsBottomPaneMinimized = _dockFactory.IsBottomPaneMinimized,
                ActiveLeftToolId = _dockFactory.LeftDock?.ActiveDockable?.Id,
                ActiveBottomToolId = _dockFactory.BottomDock?.ActiveDockable?.Id
            };

            var activeDoc = GetActiveEditorDocument();
            session.ActiveDocumentPath = activeDoc?.FilePath;
            session.ActiveDocumentId = activeDoc?.DocumentId;

            var activeSwaps = new List<string>();

            DocumentSessionData BuildDocData(EditorDocumentViewModel doc)
            {
                bool isUntitled = string.IsNullOrEmpty(doc.FilePath);
                bool needsSwap = doc.IsModified || (isUntitled && !doc.IsDefaultWelcomeBuffer);
                string? swapPath = null;
                if (needsSwap)
                {
                    swapPath = _sessionService.SaveSwapBuffer(doc.DocumentId, doc.GetText());
                    doc.SwapFilePath = swapPath;
                    activeSwaps.Add(swapPath);
                }
                else if (!string.IsNullOrEmpty(doc.SwapFilePath))
                {
                    _sessionService.DeleteSwapBuffer(doc.SwapFilePath);
                    doc.SwapFilePath = null;
                }

                return new DocumentSessionData
                {
                    DocumentId = doc.DocumentId,
                    FilePath = doc.FilePath,
                    FileName = doc.FileName,
                    IsUntitled = isUntitled,
                    IsDirty = doc.IsModified,
                    SwapFilePath = swapPath,
                    EncodingName = doc.EncodingName,
                    LineEnding = doc.LineEnding,
                    CaretLine = doc.Line,
                    CaretColumn = doc.Column,
                    IsPinned = doc.IsPinned
                };
            }

            if (_dockFactory.DocumentDock?.VisibleDockables != null)
            {
                foreach (var doc in _dockFactory.DocumentDock.VisibleDockables.OfType<EditorDocumentViewModel>())
                {
                    if (doc.IsDefaultWelcomeBuffer && !doc.IsModified)
                        continue;

                    if (doc.IsUntitled || File.Exists(doc.FilePath))
                    {
                        session.PrimaryDocuments.Add(BuildDocData(doc));
                    }
                }
            }

            if (_dockFactory.SecondaryDocumentDock?.VisibleDockables != null)
            {
                foreach (var doc in _dockFactory.SecondaryDocumentDock.VisibleDockables.OfType<EditorDocumentViewModel>())
                {
                    if (doc.IsUntitled || File.Exists(doc.FilePath))
                    {
                        session.SecondaryDocuments.Add(BuildDocData(doc));
                    }
                }
            }

            _sessionService.SaveSession(session);
            _sessionService.PruneOrphanedSwapBuffers(activeSwaps);
        }
        catch { }
    }

    public void RestoreSession()
    {
        try
        {
            var session = _sessionService.LoadSession();
            if (session == null) return;

            if (!string.IsNullOrEmpty(session.WorkspaceFolderPath) && Directory.Exists(session.WorkspaceFolderPath))
            {
                OpenFolder(session.WorkspaceFolderPath);
            }

            if (session.IsSplitActive)
            {
                _dockFactory.SplitEditor(string.Equals(session.SplitOrientation, "Vertical", StringComparison.OrdinalIgnoreCase)
                    ? Orientation.Vertical
                    : Orientation.Horizontal);
            }

            EditorDocumentViewModel? RestoreDocIntoDock(DocumentSessionData docData, IDocumentDock targetDock)
            {
                EditorDocumentViewModel? doc = null;
                if (!docData.IsUntitled && !string.IsNullOrEmpty(docData.FilePath) && File.Exists(docData.FilePath))
                {
                    doc = targetDock.VisibleDockables?
                        .OfType<EditorDocumentViewModel>()
                        .FirstOrDefault(d => string.Equals(d.FilePath, docData.FilePath, StringComparison.OrdinalIgnoreCase));

                    if (doc == null)
                    {
                        doc = EditorDocumentViewModel.FromFile(docData.FilePath);
                        if (_settingsService?.CurrentSettings != null)
                            doc.ApplySettings(_settingsService.CurrentSettings.Editor);
                        AttachDocumentEvents(doc);
                        _dockFactory.AddDockable(targetDock, doc);
                    }
                }
                else if (docData.IsUntitled)
                {
                    doc = new EditorDocumentViewModel
                    {
                        DocumentId = string.IsNullOrEmpty(docData.DocumentId) ? Guid.NewGuid().ToString("N") : docData.DocumentId,
                        FileName = string.IsNullOrEmpty(docData.FileName) ? "Scratchpad.txt" : docData.FileName,
                        Title = string.IsNullOrEmpty(docData.FileName) ? "Scratchpad.txt" : docData.FileName
                    };
                    if (_settingsService?.CurrentSettings != null)
                        doc.ApplySettings(_settingsService.CurrentSettings.Editor);
                    AttachDocumentEvents(doc);
                    _dockFactory.AddDockable(targetDock, doc);
                }

                if (doc != null)
                {
                    doc.DocumentId = string.IsNullOrEmpty(docData.DocumentId) ? doc.DocumentId : docData.DocumentId;
                    doc.IsPinned = docData.IsPinned;
                    if (!string.IsNullOrEmpty(docData.SwapFilePath))
                    {
                        var swapContent = _sessionService.LoadSwapBuffer(docData.SwapFilePath);
                        if (swapContent != null)
                        {
                            doc.SwapFilePath = docData.SwapFilePath;
                            doc.RestoreUnsavedContent(swapContent);
                        }
                    }
                    doc.NavigateTo(docData.CaretLine, docData.CaretColumn);
                }

                return doc;
            }

            EditorDocumentViewModel? docToFocus = null;
            bool restoredAny = false;

            if (_dockFactory.DocumentDock != null)
            {
                foreach (var docData in session.PrimaryDocuments)
                {
                    var restored = RestoreDocIntoDock(docData, _dockFactory.DocumentDock);
                    if (restored != null)
                    {
                        restoredAny = true;
                        if (restored.DocumentId == session.ActiveDocumentId ||
                            (!string.IsNullOrEmpty(session.ActiveDocumentPath) && string.Equals(restored.FilePath, session.ActiveDocumentPath, StringComparison.OrdinalIgnoreCase)))
                        {
                            docToFocus = restored;
                        }
                    }
                }
            }

            if (session.IsSplitActive && _dockFactory.SecondaryDocumentDock != null)
            {
                foreach (var docData in session.SecondaryDocuments)
                {
                    var restored = RestoreDocIntoDock(docData, _dockFactory.SecondaryDocumentDock);
                    if (restored != null)
                    {
                        restoredAny = true;
                        if (restored.DocumentId == session.ActiveDocumentId ||
                            (!string.IsNullOrEmpty(session.ActiveDocumentPath) && string.Equals(restored.FilePath, session.ActiveDocumentPath, StringComparison.OrdinalIgnoreCase)))
                        {
                            docToFocus = restored;
                        }
                    }
                }
            }

            // Remove untouched default Welcome tab if we restored user documents
            if (restoredAny && _dockFactory.DocumentDock?.VisibleDockables != null)
            {
                var welcome = _dockFactory.DocumentDock.VisibleDockables
                    .OfType<EditorDocumentViewModel>()
                    .FirstOrDefault(d => d.IsDefaultWelcomeBuffer && !d.IsModified);
                if (welcome != null)
                {
                    _dockFactory.DocumentDock.VisibleDockables.Remove(welcome);
                }
            }

            if (docToFocus != null)
            {
                _dockFactory.SetActiveDockable(docToFocus);
            }

            StatusMessage = "Restored previous workspace session & unsaved buffers.";
        }
        catch { }
    }

    [RelayCommand]
    public void SplitEditorRight()
    {
        _dockFactory.SplitEditor(Orientation.Horizontal);
        StatusMessage = "Editor split horizontally (Side-by-Side)";
        SaveCurrentSession();
    }

    [RelayCommand]
    public void SplitEditorDown()
    {
        _dockFactory.SplitEditor(Orientation.Vertical);
        StatusMessage = "Editor split vertically";
        SaveCurrentSession();
    }

    [RelayCommand]
    public void ToggleSplitEditor()
    {
        _dockFactory.ToggleSplitEditor();
        StatusMessage = _dockFactory.IsSplitActive ? "Editor split active" : "Editor split closed";
        SaveCurrentSession();
    }

    [RelayCommand]
    public void MoveDocumentToOtherPane()
    {
        _dockFactory.MoveActiveDocumentToOtherPane();
        StatusMessage = "Moved document to other pane";
        SaveCurrentSession();
    }

    [RelayCommand]
    public void FocusOutline()
    {
        _dockFactory.RestoreLeftPane(_dockFactory.OutlineTool);
        StatusMessage = "Focused Symbol Outline";
    }

    [RelayCommand]
    public void ToggleMinimap()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.ToggleMinimap();
            StatusMessage = doc.IsMinimapVisible ? "Minimap shown" : "Minimap hidden";
        }
    }

    [RelayCommand]
    public void ToggleCodeLens()
    {
        var doc = GetActiveEditorDocument();
        if (doc != null)
        {
            doc.ToggleCodeLens();
            StatusMessage = doc.ShowCodeLens ? "CodeLens enabled" : "CodeLens disabled";
        }
    }

    [RelayCommand]
    public void CloseActiveTab()
    {
        var activeDoc = GetActiveEditorDocument();
        if (activeDoc == null) return;

        if (!string.IsNullOrEmpty(activeDoc.SwapFilePath))
        {
            _sessionService.DeleteSwapBuffer(activeDoc.SwapFilePath);
            activeDoc.SwapFilePath = null;
        }

        if (!string.IsNullOrEmpty(activeDoc.FilePath))
        {
            _recentlyClosedDocuments.Add(activeDoc.FilePath);
            _editorService.NotifyClosed(activeDoc.FilePath);
        }

        if (_dockFactory.DocumentDock?.VisibleDockables?.Contains(activeDoc) == true)
        {
            _dockFactory.DocumentDock.VisibleDockables.Remove(activeDoc);
        }
        else if (_dockFactory.SecondaryDocumentDock?.VisibleDockables?.Contains(activeDoc) == true)
        {
            _dockFactory.SecondaryDocumentDock.VisibleDockables.Remove(activeDoc);
            if (_dockFactory.SecondaryDocumentDock.VisibleDockables.Count == 0)
            {
                _dockFactory.CloseSplit();
            }
        }

        SaveCurrentSession();
    }

    [RelayCommand]
    public void ReopenClosedTab()
    {
        if (_recentlyClosedDocuments.Count > 0)
        {
            string path = _recentlyClosedDocuments[^1];
            _recentlyClosedDocuments.RemoveAt(_recentlyClosedDocuments.Count - 1);
            if (File.Exists(path))
            {
                OpenFile(path);
                StatusMessage = $"Reopened closed file: {Path.GetFileName(path)}";
            }
        }
    }

    [RelayCommand]
    public void RestorePreviousSession()
    {
        RestoreSession();
    }

    public void InsertSnippet(Snippet snippet)
    {
        var activeDoc = GetActiveEditorDocument();
        if (activeDoc != null)
        {
            activeDoc.InsertText(snippet.Body);
            StatusMessage = $"Inserted snippet: {snippet.Name}";
        }
        else
        {
            var langDef = LanguageService.GetLanguageById(snippet.LanguageId);
            var ext = langDef?.FileExtensions.FirstOrDefault() ?? ".txt";
            var fileName = $"snippet_{snippet.Prefix}{ext}";
            CreateNewDocument(fileName, snippet.Body);
            StatusMessage = $"Created {fileName} from snippet {snippet.Name}";
        }
    }

    [RelayCommand]
    public async Task OpenFileAsync()
    {
        var topLevel = GetTopLevel();
        if (topLevel?.StorageProvider == null)
            return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open File",
            AllowMultiple = false
        });

        if (files.Count > 0)
        {
            var filePath = files[0].Path.LocalPath;
            OpenFile(filePath);
        }
    }

    [RelayCommand]
    public async Task OpenFolderAsync()
    {
        var topLevel = GetTopLevel();
        if (topLevel?.StorageProvider == null)
            return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Open Workspace Folder",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            var folderPath = folders[0].Path.LocalPath;
            OpenFolder(folderPath);
        }
    }

    public void OpenFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return;

        var folderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        ActiveWorkspaceName = folderName;
        StatusMessage = $"Workspace: {folderName}";

        _workspaceService.SetWorkspaceDirect(folderPath);
        _dockFactory.ExplorerTool?.LoadFolder(folderPath);
        _dockFactory.SearchTool?.SetWorkspace(folderPath);
        _dockFactory.GitTool?.SetWorkspace(folderPath);
        _dockFactory.TerminalTool?.Restart(folderPath);
        _lspManager.WorkspaceRoot = folderPath;
        _dockFactory.ProblemsTool?.SetWorkspace(folderPath);

        _recentItemsManager.AddRecentFolder(folderPath);
        RefreshRecentItems();

        if (_dockFactory.DocumentDock?.VisibleDockables != null)
        {
            foreach (var doc in _dockFactory.DocumentDock.VisibleDockables.OfType<EditorDocumentViewModel>())
            {
                RefreshDocumentAuthorAndCodeLens(doc);
            }
        }
        if (_dockFactory.SecondaryDocumentDock?.VisibleDockables != null)
        {
            foreach (var doc in _dockFactory.SecondaryDocumentDock.VisibleDockables.OfType<EditorDocumentViewModel>())
            {
                RefreshDocumentAuthorAndCodeLens(doc);
            }
        }
    }

    public void OpenFile(string filePath)
    {
        OpenFile(filePath, 1, 1);
    }

    public void OpenFile(string filePath, int line, int column = 1)
    {
        if (!File.Exists(filePath))
            return;

        _recentItemsManager.AddRecentFile(filePath);
        RefreshRecentItems();

        if (filePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            OpenPdfPreview(filePath);
            return;
        }

        // Check if already opened in primary dock
        var existingPrim = _dockFactory.DocumentDock?.VisibleDockables?
            .OfType<EditorDocumentViewModel>()
            .FirstOrDefault(d => string.Equals(d.FilePath, filePath, StringComparison.OrdinalIgnoreCase));

        if (existingPrim != null)
        {
            _dockFactory.SetActiveDockable(existingPrim);
            AttachDocumentEvents(existingPrim);
            existingPrim.NavigateTo(line, column);
            StatusMessage = $"Switched to {existingPrim.FileName}";
            _editorService.NotifyOpened(filePath);
            SaveCurrentSession();
            return;
        }

        // Check if already opened in secondary dock
        var existingSec = _dockFactory.SecondaryDocumentDock?.VisibleDockables?
            .OfType<EditorDocumentViewModel>()
            .FirstOrDefault(d => string.Equals(d.FilePath, filePath, StringComparison.OrdinalIgnoreCase));

        if (existingSec != null)
        {
            _dockFactory.SetActiveDockable(existingSec);
            AttachDocumentEvents(existingSec);
            existingSec.NavigateTo(line, column);
            StatusMessage = $"Switched to {existingSec.FileName}";
            _editorService.NotifyOpened(filePath);
            SaveCurrentSession();
            return;
        }

        IDocumentDock? targetDock = _dockFactory.DocumentDock;
        if (_dockFactory.IsSplitActive && _dockFactory.SecondaryDocumentDock != null &&
            _dockFactory.ActiveDockable != null &&
            _dockFactory.SecondaryDocumentDock.VisibleDockables?.Contains(_dockFactory.ActiveDockable) == true)
        {
            targetDock = _dockFactory.SecondaryDocumentDock;
        }

        if (targetDock != null)
        {
            var doc = EditorDocumentViewModel.FromFile(filePath);
            if (_settingsService?.CurrentSettings != null)
            {
                doc.ApplySettings(_settingsService.CurrentSettings.Editor);
            }
            AttachDocumentEvents(doc);
            doc.NavigateTo(line, column);
            _dockFactory.AddDockable(targetDock, doc);
            _dockFactory.SetActiveDockable(doc);
            StatusMessage = $"Opened {doc.FileName}";
            _editorService.NotifyOpened(filePath);
            SaveCurrentSession();
        }
    }

    public void OpenMarkdownPreview(string filePath)
    {
        if (!File.Exists(filePath)) return;
        if (!_licenseService.CurrentLicense.IsPaid)
        {
            StatusMessage = "🔒 Markdown Live Preview is locked in Trial mode. Activate an Admin, Dev, or User license to unlock.";
            LicenseModal.Show();
            return;
        }

        var previewTitle = $"Preview: {Path.GetFileName(filePath)}";
        var existing = _dockFactory.DocumentDock?.VisibleDockables?
            .OfType<MarkdownDocumentViewModel>()
            .FirstOrDefault(d => d.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase) || d.Title == previewTitle);

        if (existing != null)
        {
            existing.Reload();
            _dockFactory.SetActiveDockable(existing);
            return;
        }

        var previewDoc = new MarkdownDocumentViewModel();
        previewDoc.LoadFile(filePath);
        _dockFactory.AddDockable(_dockFactory.DocumentDock!, previewDoc);
        _dockFactory.SetActiveDockable(previewDoc);
        StatusMessage = $"Opened Visual Markdown Preview for {Path.GetFileName(filePath)}";
    }

    public void OpenCsvPreview(string filePath)
    {
        if (!File.Exists(filePath)) return;
        if (!_licenseService.CurrentLicense.IsPaid)
        {
            StatusMessage = "🔒 Live Data Table is locked in Trial mode. Activate an Admin, Dev, or User license to unlock.";
            LicenseModal.Show();
            return;
        }

        var previewTitle = $"Table: {Path.GetFileName(filePath)}";
        var existing = _dockFactory.DocumentDock?.VisibleDockables?
            .OfType<CsvDocumentViewModel>()
            .FirstOrDefault(d => d.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase) || d.Title == previewTitle);

        if (existing != null)
        {
            existing.Reload();
            _dockFactory.SetActiveDockable(existing);
            return;
        }

        var previewDoc = new CsvDocumentViewModel();
        previewDoc.LoadFile(filePath);
        _dockFactory.AddDockable(_dockFactory.DocumentDock!, previewDoc);
        _dockFactory.SetActiveDockable(previewDoc);
        StatusMessage = $"Opened Interactive Data Table for {Path.GetFileName(filePath)}";
    }

    public void OpenPdfPreview(string filePath)
    {
        if (!File.Exists(filePath)) return;
        if (!_licenseService.CurrentLicense.IsPaid)
        {
            StatusMessage = "🔒 Live PDF Viewer & Editor is locked in Trial mode. Activate an Admin, Dev, or User license to unlock.";
            LicenseModal.Show();
            return;
        }

        var previewTitle = $"PDF: {Path.GetFileName(filePath)}";
        var existing = _dockFactory.DocumentDock?.VisibleDockables?
            .OfType<EditorDocumentViewModel>()
            .FirstOrDefault(d => d.Title == previewTitle);

        if (existing != null)
        {
            _dockFactory.SetActiveDockable(existing);
            return;
        }

        var textContent = _pdfExtension?.GetPreviewDocument(filePath) 
            ?? PdfEngine.ToFormattedSummary(PdfEngine.LoadDocument(filePath), 1);

        var previewDoc = new EditorDocumentViewModel
        {
            FileName = previewTitle,
            Title = previewTitle,
            FilePath = filePath,
            IsReadOnly = true,
            TextDocument = new AvaloniaEdit.Document.TextDocument(textContent)
        };
        AttachDocumentEvents(previewDoc);
        _dockFactory.AddDockable(_dockFactory.DocumentDock!, previewDoc);
        _dockFactory.SetActiveDockable(previewDoc);
        StatusMessage = $"Opened Live PDF Viewer & Editor for {Path.GetFileName(filePath)}";
    }

    [RelayCommand]
    public async Task SaveFileAsync()
    {
        var activeDoc = GetActiveEditorDocument();
        if (activeDoc != null)
        {
            if (string.IsNullOrEmpty(activeDoc.FilePath))
            {
                await SaveFileAsAsync();
            }
            else
            {
                activeDoc.Save();
                if (!string.IsNullOrEmpty(activeDoc.SwapFilePath))
                {
                    _sessionService.DeleteSwapBuffer(activeDoc.SwapFilePath);
                    activeDoc.SwapFilePath = null;
                }
                SaveCurrentSession();
                StatusMessage = $"Saved {activeDoc.FileName}";
                _editorService.NotifySaved(activeDoc.FilePath);
                if (_settingsService?.CurrentSettings.Lsp.Enabled == true)
                {
                    _ = _lspManager.NotifyFileSavedAsync(activeDoc.FilePath, activeDoc.GetText());
                }
                _recentItemsManager.AddRecentFile(activeDoc.FilePath);
                RefreshRecentItems();
                _ = _dockFactory.GitTool?.RefreshAsync();
            }
        }
    }

    [RelayCommand]
    public async Task SaveFileAsAsync()
    {
        var activeDoc = GetActiveEditorDocument();
        if (activeDoc != null)
        {
            var topLevel = GetTopLevel();
            if (topLevel?.StorageProvider == null)
                return;

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save File As",
                SuggestedFileName = activeDoc.FileName.TrimEnd('*')
            });

            if (file != null)
            {
                var newPath = file.Path.LocalPath;
                activeDoc.SaveAs(newPath);
                if (!string.IsNullOrEmpty(activeDoc.SwapFilePath))
                {
                    _sessionService.DeleteSwapBuffer(activeDoc.SwapFilePath);
                    activeDoc.SwapFilePath = null;
                }
                SaveCurrentSession();
                StatusMessage = $"Saved as {activeDoc.FileName}";
                _editorService.NotifySaved(newPath);
                _recentItemsManager.AddRecentFile(newPath);
                RefreshRecentItems();
                _ = _dockFactory.GitTool?.RefreshAsync();
            }
        }
    }

    private static TopLevel? GetTopLevel()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow;
        }
        return null;
    }
}
