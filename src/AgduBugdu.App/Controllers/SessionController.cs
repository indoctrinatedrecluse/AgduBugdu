using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AgduBugdu.App.Docking;
using AgduBugdu.App.ViewModels.Documents;
using AgduBugdu.Core.Session;
using AgduBugdu.Core.Settings;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace AgduBugdu.App.Controllers;

/// <summary>
/// Manages workspace session serialization, swap buffers for dirty/untitled tabs,
/// and layout restoration.
/// </summary>
public sealed class SessionController
{
    private readonly ISessionService _sessionService;
    private readonly ISettingsService _settingsService;
    private readonly MainDockFactory _dockFactory;
    private readonly Func<string?> _getWorkspaceDirectory;
    private readonly Func<EditorDocumentViewModel?> _getActiveDocument;
    private readonly Action<EditorDocumentViewModel> _attachDocumentEvents;
    private readonly Action<string> _openFolder;
    private readonly Action<string> _setStatus;

    public SessionController(
        ISessionService sessionService,
        ISettingsService settingsService,
        MainDockFactory dockFactory,
        Func<string?> getWorkspaceDirectory,
        Func<EditorDocumentViewModel?> getActiveDocument,
        Action<EditorDocumentViewModel> attachDocumentEvents,
        Action<string> openFolder,
        Action<string> setStatus)
    {
        _sessionService = sessionService;
        _settingsService = settingsService;
        _dockFactory = dockFactory;
        _getWorkspaceDirectory = getWorkspaceDirectory;
        _getActiveDocument = getActiveDocument;
        _attachDocumentEvents = attachDocumentEvents;
        _openFolder = openFolder;
        _setStatus = setStatus;
    }

    public void SaveCurrentSession()
    {
        try
        {
            var session = new WorkspaceSessionData
            {
                WorkspaceFolderPath = _getWorkspaceDirectory(),
                IsSplitActive = _dockFactory.IsSplitActive,
                IsBottomPaneMinimized = _dockFactory.IsBottomPaneMinimized,
                ActiveLeftToolId = _dockFactory.LeftDock?.ActiveDockable?.Id,
                ActiveBottomToolId = _dockFactory.BottomDock?.ActiveDockable?.Id
            };

            var activeDoc = _getActiveDocument();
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
        catch (Exception ex)
        {
            Trace.TraceWarning($"[SessionController] SaveCurrentSession failed: {ex.Message}");
        }
    }

    public void RestoreSession()
    {
        try
        {
            var session = _sessionService.LoadSession();
            if (session == null) return;

            if (!string.IsNullOrEmpty(session.WorkspaceFolderPath) && Directory.Exists(session.WorkspaceFolderPath))
            {
                _openFolder(session.WorkspaceFolderPath);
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
                        _attachDocumentEvents(doc);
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
                    _attachDocumentEvents(doc);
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

            _setStatus("Restored previous workspace session & unsaved buffers.");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[SessionController] RestoreSession failed: {ex.Message}");
        }
    }
}
