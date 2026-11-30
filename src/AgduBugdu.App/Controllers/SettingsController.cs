using System;
using System.Collections.Generic;
using AgduBugdu.App.Docking;
using AgduBugdu.App.ViewModels.Documents;
using AgduBugdu.Core.Settings;
using Avalonia.Media;

namespace AgduBugdu.App.Controllers;

/// <summary>
/// Propagates saved/loaded AppSettings into themes, editor tabs, AI tools,
/// and surfaces settings persistence failures to Output &amp; StatusBar.
/// </summary>
public sealed class SettingsController
{
    private readonly ISettingsService _settingsService;
    private readonly MainDockFactory _dockFactory;
    private readonly Func<IEnumerable<EditorDocumentViewModel>> _getAllDocuments;
    private readonly Func<EditorDocumentViewModel?> _getActiveDocument;
    private readonly Action _setLonelyDarkTheme;
    private readonly Action _setSolarizedContrastTheme;
    private readonly Action<IBrush> _setAccentBrush;
    private readonly Action<bool> _setIsVimModeEnabled;
    private readonly Action<string> _setVimStatusBadge;
    private readonly Action<string> _setStatusMessage;

    public SettingsController(
        ISettingsService settingsService,
        MainDockFactory dockFactory,
        Func<IEnumerable<EditorDocumentViewModel>> getAllDocuments,
        Func<EditorDocumentViewModel?> getActiveDocument,
        Action setLonelyDarkTheme,
        Action setSolarizedContrastTheme,
        Action<IBrush> setAccentBrush,
        Action<bool> setIsVimModeEnabled,
        Action<string> setVimStatusBadge,
        Action<string> setStatusMessage)
    {
        _settingsService = settingsService;
        _dockFactory = dockFactory;
        _getAllDocuments = getAllDocuments;
        _getActiveDocument = getActiveDocument;
        _setLonelyDarkTheme = setLonelyDarkTheme;
        _setSolarizedContrastTheme = setSolarizedContrastTheme;
        _setAccentBrush = setAccentBrush;
        _setIsVimModeEnabled = setIsVimModeEnabled;
        _setVimStatusBadge = setVimStatusBadge;
        _setStatusMessage = setStatusMessage;

        _settingsService.PersistenceErrorOccurred += (_, msg) =>
        {
            _dockFactory.OutputTool?.AppendLog($"[Settings] {msg}", "Error");
            _setStatusMessage($"⚠ {msg}");
        };
    }

    public void ApplySettingsToEnvironment()
    {
        var settings = _settingsService.CurrentSettings;
        if (settings == null) return;

        if (settings.Theme.ThemeMode == "SolarizedContrast")
        {
            _setSolarizedContrastTheme();
        }
        else
        {
            _setLonelyDarkTheme();
        }

        if (!string.IsNullOrWhiteSpace(settings.Theme.AccentColorHex) &&
            Color.TryParse(settings.Theme.AccentColorHex, out var customAccent))
        {
            _setAccentBrush(new SolidColorBrush(customAccent));
        }

        _setIsVimModeEnabled(settings.Editor.EnableVimMode);
        foreach (var doc in _getAllDocuments())
        {
            doc.ApplySettings(settings.Editor);
        }

        var active = _getActiveDocument();
        if (active != null)
        {
            _setVimStatusBadge(active.VimModeBadge);
        }

        _dockFactory.AiChatTool?.RefreshProviderBadge();
    }
}
