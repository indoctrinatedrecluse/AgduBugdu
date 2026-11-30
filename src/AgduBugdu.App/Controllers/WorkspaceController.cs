using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AgduBugdu.App.Docking;
using AgduBugdu.App.ViewModels;
using AgduBugdu.App.ViewModels.Documents;
using AgduBugdu.Core;
using AgduBugdu.Core.Lsp;
using AgduBugdu.Core.Session;
using AgduBugdu.Core.Settings;
using AgduBugdu.Infrastructure.History;
using AgduBugdu.Infrastructure.Lsp;
using AgduBugdu.Plugin.PdfLive;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;

namespace AgduBugdu.App.Controllers;

/// <summary>
/// Manages workspace folders, opening/creating/saving/closing documents,
/// preview tabs, and recent item history.
/// </summary>
public sealed class WorkspaceController
{
    private readonly MainDockFactory _dockFactory;
    private readonly AppWorkspaceService _workspaceService;
    private readonly AppEditorService _editorService;
    private readonly IRecentItemsManager _recentItemsManager;
    private readonly ISessionService _sessionService;
    private readonly ISettingsService _settingsService;
    private readonly LspManager _lspManager;
    private readonly List<string> _recentlyClosedDocuments = new();

    private readonly Action<string> _setWorkspaceName;
    private readonly Action<string> _setStatus;
    private readonly Action<EditorDocumentViewModel> _attachDocumentEvents;
    private readonly Action<EditorDocumentViewModel> _refreshCodeLens;
    private readonly Action _saveSession;
    private readonly Func<EditorDocumentViewModel?> _getActiveDocument;
    private readonly Func<TopLevel?> _getTopLevel;
    private readonly Func<bool> _isPaidLicense;
    private readonly Action _showLicenseModal;
    private readonly Func<PdfLiveExtension?> _getPdfExtension;

    public ObservableCollection<RecentEntryViewModel> RecentMenuItems { get; }

    public WorkspaceController(
        MainDockFactory dockFactory,
        AppWorkspaceService workspaceService,
        AppEditorService editorService,
        IRecentItemsManager recentItemsManager,
        ISessionService sessionService,
        ISettingsService settingsService,
        LspManager lspManager,
        ObservableCollection<RecentEntryViewModel> recentMenuItems,
        Action<string> setWorkspaceName,
        Action<string> setStatus,
        Action<EditorDocumentViewModel> attachDocumentEvents,
        Action<EditorDocumentViewModel> refreshCodeLens,
        Action saveSession,
        Func<EditorDocumentViewModel?> getActiveDocument,
        Func<TopLevel?> getTopLevel,
        Func<bool> isPaidLicense,
        Action showLicenseModal,
        Func<PdfLiveExtension?> getPdfExtension)
    {
        _dockFactory = dockFactory;
        _workspaceService = workspaceService;
        _editorService = editorService;
        _recentItemsManager = recentItemsManager;
        _sessionService = sessionService;
        _settingsService = settingsService;
        _lspManager = lspManager;
        RecentMenuItems = recentMenuItems;
        _setWorkspaceName = setWorkspaceName;
        _setStatus = setStatus;
        _attachDocumentEvents = attachDocumentEvents;
        _refreshCodeLens = refreshCodeLens;
        _saveSession = saveSession;
        _getActiveDocument = getActiveDocument;
        _getTopLevel = getTopLevel;
        _isPaidLicense = isPaidLicense;
        _showLicenseModal = showLicenseModal;
        _getPdfExtension = getPdfExtension;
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

    public void ClearRecentItems()
    {
        _recentItemsManager.ClearAll();
        RefreshRecentItems();
        _setStatus("Cleared recently opened files and workspaces");
    }

    public void CreateNewDocument(string? defaultFileName = null, string? initialContent = null)
    {
        if (_dockFactory.DocumentDock == null)
            return;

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
        _attachDocumentEvents(newDoc);
        _dockFactory.AddDockable(_dockFactory.DocumentDock, newDoc);
        _dockFactory.SetActiveDockable(newDoc);
        _setStatus($"Created {fileName}");
    }

    public void CloseActiveTab()
    {
        var activeDoc = _getActiveDocument();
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

        _saveSession();
    }

    public void ReopenClosedTab()
    {
        if (_recentlyClosedDocuments.Count > 0)
        {
            string path = _recentlyClosedDocuments[^1];
            _recentlyClosedDocuments.RemoveAt(_recentlyClosedDocuments.Count - 1);
            if (File.Exists(path))
            {
                OpenFile(path);
                _setStatus($"Reopened closed file: {Path.GetFileName(path)}");
            }
        }
    }

    public async Task OpenFileAsync()
    {
        var topLevel = _getTopLevel();
        if (topLevel?.StorageProvider == null)
            return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open File",
            AllowMultiple = false
        });

        if (files.Count > 0)
        {
            OpenFile(files[0].Path.LocalPath);
        }
    }

    public async Task OpenFolderAsync()
    {
        var topLevel = _getTopLevel();
        if (topLevel?.StorageProvider == null)
            return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Open Workspace Folder",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            OpenFolder(folders[0].Path.LocalPath);
        }
    }

    public void OpenFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return;

        var folderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        _setWorkspaceName(folderName);
        _setStatus($"Workspace: {folderName}");

        _workspaceService.SetWorkspaceDirect(folderPath);
        _dockFactory.ExplorerTool?.LoadFolder(folderPath);
        _dockFactory.SearchTool?.SetWorkspace(folderPath);
        _dockFactory.GitTool?.SetWorkspace(folderPath);
        _dockFactory.TerminalTool?.Restart(folderPath);
        _lspManager.WorkspaceRoot = folderPath;
        _dockFactory.ProblemsTool?.SetWorkspace(folderPath);
        _dockFactory.AiChatTool?.OnWorkspaceChanged(folderPath);

        _recentItemsManager.AddRecentFolder(folderPath);
        RefreshRecentItems();

        if (_dockFactory.DocumentDock?.VisibleDockables != null)
        {
            foreach (var doc in _dockFactory.DocumentDock.VisibleDockables.OfType<EditorDocumentViewModel>())
            {
                _refreshCodeLens(doc);
            }
        }
        if (_dockFactory.SecondaryDocumentDock?.VisibleDockables != null)
        {
            foreach (var doc in _dockFactory.SecondaryDocumentDock.VisibleDockables.OfType<EditorDocumentViewModel>())
            {
                _refreshCodeLens(doc);
            }
        }
    }

    public void OpenFile(string filePath, int line = 1, int column = 1)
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

        var existingPrim = _dockFactory.DocumentDock?.VisibleDockables?
            .OfType<EditorDocumentViewModel>()
            .FirstOrDefault(d => string.Equals(d.FilePath, filePath, StringComparison.OrdinalIgnoreCase));

        if (existingPrim != null)
        {
            _dockFactory.SetActiveDockable(existingPrim);
            _attachDocumentEvents(existingPrim);
            existingPrim.NavigateTo(line, column);
            _setStatus($"Switched to {existingPrim.FileName}");
            _editorService.NotifyOpened(filePath);
            _saveSession();
            return;
        }

        var existingSec = _dockFactory.SecondaryDocumentDock?.VisibleDockables?
            .OfType<EditorDocumentViewModel>()
            .FirstOrDefault(d => string.Equals(d.FilePath, filePath, StringComparison.OrdinalIgnoreCase));

        if (existingSec != null)
        {
            _dockFactory.SetActiveDockable(existingSec);
            _attachDocumentEvents(existingSec);
            existingSec.NavigateTo(line, column);
            _setStatus($"Switched to {existingSec.FileName}");
            _editorService.NotifyOpened(filePath);
            _saveSession();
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
            _attachDocumentEvents(doc);
            doc.NavigateTo(line, column);
            _dockFactory.AddDockable(targetDock, doc);
            _dockFactory.SetActiveDockable(doc);
            _setStatus($"Opened {doc.FileName}");
            _editorService.NotifyOpened(filePath);
            _saveSession();
        }
    }

    public void OpenMarkdownPreview(string filePath)
    {
        if (!File.Exists(filePath)) return;
        if (!_isPaidLicense())
        {
            _setStatus("🔒 Markdown Live Preview is locked in Trial mode. Activate an Admin, Dev, or User license to unlock.");
            _showLicenseModal();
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
        _setStatus($"Opened Visual Markdown Preview for {Path.GetFileName(filePath)}");
    }

    public void OpenCsvPreview(string filePath)
    {
        if (!File.Exists(filePath)) return;
        if (!_isPaidLicense())
        {
            _setStatus("🔒 Live Data Table is locked in Trial mode. Activate an Admin, Dev, or User license to unlock.");
            _showLicenseModal();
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
        _setStatus($"Opened Interactive Data Table for {Path.GetFileName(filePath)}");
    }

    public void OpenPdfPreview(string filePath)
    {
        if (!File.Exists(filePath)) return;
        if (!_isPaidLicense())
        {
            _setStatus("🔒 Live PDF Viewer & Editor is locked in Trial mode. Activate an Admin, Dev, or User license to unlock.");
            _showLicenseModal();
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

        var pdfExtension = _getPdfExtension();
        var textContent = pdfExtension?.GetPreviewDocument(filePath)
            ?? PdfEngine.ToFormattedSummary(PdfEngine.LoadDocument(filePath), 1);

        var previewDoc = new EditorDocumentViewModel
        {
            FileName = previewTitle,
            Title = previewTitle,
            FilePath = filePath,
            IsReadOnly = true,
            TextDocument = new AvaloniaEdit.Document.TextDocument(textContent)
        };
        _attachDocumentEvents(previewDoc);
        _dockFactory.AddDockable(_dockFactory.DocumentDock!, previewDoc);
        _dockFactory.SetActiveDockable(previewDoc);
        _setStatus($"Opened Live PDF Viewer & Editor for {Path.GetFileName(filePath)}");
    }

    public async Task SaveFileAsync()
    {
        var activeDoc = _getActiveDocument();
        if (activeDoc == null) return;

        if (string.IsNullOrEmpty(activeDoc.FilePath))
        {
            await SaveFileAsAsync();
            return;
        }

        activeDoc.Save();
        if (!string.IsNullOrEmpty(activeDoc.SwapFilePath))
        {
            _sessionService.DeleteSwapBuffer(activeDoc.SwapFilePath);
            activeDoc.SwapFilePath = null;
        }
        _saveSession();
        _setStatus($"Saved {activeDoc.FileName}");
        _editorService.NotifySaved(activeDoc.FilePath);
        if (_settingsService?.CurrentSettings.Lsp.Enabled == true)
        {
            _ = _lspManager.NotifyFileSavedAsync(activeDoc.FilePath, activeDoc.GetText());
        }
        _recentItemsManager.AddRecentFile(activeDoc.FilePath);
        RefreshRecentItems();
        _dockFactory.TodoTool?.NotifyFileSaved(activeDoc.FilePath);
        _ = _dockFactory.GitTool?.RefreshAsync();
    }

    public async Task SaveFileAsAsync()
    {
        var activeDoc = _getActiveDocument();
        if (activeDoc == null) return;

        var topLevel = _getTopLevel();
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
            _saveSession();
            _setStatus($"Saved as {activeDoc.FileName}");
            _editorService.NotifySaved(newPath);
            _recentItemsManager.AddRecentFile(newPath);
            RefreshRecentItems();
            _dockFactory.TodoTool?.NotifyFileSaved(newPath);
            _ = _dockFactory.GitTool?.RefreshAsync();
        }
    }
}
