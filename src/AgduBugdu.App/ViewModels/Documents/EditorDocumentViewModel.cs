using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using AgduBugdu.Core.Symbols;
using AgduBugdu.Core.Text;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Documents;

public partial class EditorDocumentViewModel : Document
{
    private string _originalText = string.Empty;

    public string DocumentId { get; set; } = Guid.NewGuid().ToString("N");
    public bool IsUntitled => string.IsNullOrEmpty(FilePath);
    public string? SwapFilePath { get; set; }
    public bool IsPinned { get; set; }
    public bool IsDefaultWelcomeBuffer { get; set; }

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private string _fileName = "Untitled";

    [ObservableProperty]
    private bool _isModified;

    [ObservableProperty]
    private TextDocument _textDocument = new();

    [ObservableProperty]
    private int _line = 1;

    [ObservableProperty]
    private int _column = 1;

    [ObservableProperty]
    private int _caretOffset;

    [ObservableProperty]
    private int _selectedLength;

    [ObservableProperty]
    private int _selectionStart;

    [ObservableProperty]
    private bool _wordWrap = false;

    // --- Phase 3: Status & Formatting Controls ---
    [ObservableProperty]
    private string _lineEnding = "CRLF";

    [ObservableProperty]
    private int _tabSize = 4;

    [ObservableProperty]
    private bool _useSpacesForTabs = true;

    [ObservableProperty]
    private string _encodingName = "UTF-8";

    [ObservableProperty]
    private bool _isReadOnly;

    [ObservableProperty]
    private string _fontFamily = "Cascadia Code, Consolas, Courier New, monospace";

    [ObservableProperty]
    private double _fontSize = 14.0;

    [ObservableProperty]
    private bool _showLineNumbers = true;

    [ObservableProperty]
    private bool _isMinimapVisible = true;

    [ObservableProperty]
    private bool _isVimModeEnabled = false;

    [ObservableProperty]
    private string _vimStatusText = "-- NORMAL --";

    [ObservableProperty]
    private string _vimModeBadge = "NORMAL";

    [ObservableProperty]
    private bool _hasMergeConflicts = false;

    public VimModeEngine VimEngine { get; } = new();

    // --- Phase 3: LSP Diagnostics, Ghost Text, AI Inline Edit & Rename ---
    public ObservableCollection<AgduBugdu.Core.Lsp.LspDiagnostic> FileDiagnostics { get; } = new();

    [ObservableProperty] private string _ghostSuggestion = string.Empty;
    [ObservableProperty] private int _ghostSuggestionOffset;

    [ObservableProperty] private bool _isAiInlineEditVisible;
    [ObservableProperty] private string _aiInlinePrompt = string.Empty;
    [ObservableProperty] private string _aiInlineProposedCode = string.Empty;
    [ObservableProperty] private bool _hasAiInlineProposal;
    [ObservableProperty] private bool _isAiInlineBusy;
    [ObservableProperty] private string _aiInlineStatus = string.Empty;
    private int _aiEditStartOffset;
    private int _aiEditLength;

    [ObservableProperty] private bool _isRenameOverlayVisible;
    [ObservableProperty] private string _renameNewName = string.Empty;

    [ObservableProperty] private bool _isLspCompletionVisible;
    public ObservableCollection<AgduBugdu.Core.Lsp.LspCompletionItem> LspCompletions { get; } = new();
    [ObservableProperty] private AgduBugdu.Core.Lsp.LspCompletionItem? _selectedLspCompletion;

    [ObservableProperty] private string _hoverTooltipText = string.Empty;
    [ObservableProperty] private bool _isHoverTooltipVisible;

    public event EventHandler<string>? VimExCommandRequested;
    public event EventHandler? ResolveMergeConflictsRequested;
    public event EventHandler? LspGoToDefinitionRequested;
    public event EventHandler? LspFindReferencesRequested;
    public event EventHandler<string>? LspRenameRequested;
    public event EventHandler? LspCompletionRequested;
    public event EventHandler<(int Line, int Column)>? LspHoverRequested;
    public event EventHandler<(string SelectedCode, string Prompt)>? AiInlineEditSubmitted;
    public event EventHandler? AiGhostCompletionRequested;
    public event EventHandler? FocusAiInlineBoxRequested;
    public event EventHandler? FocusRenameBoxRequested;

    public void RequestVimExCommand(string cmd) => VimExCommandRequested?.Invoke(this, cmd);
    public void RequestLspGoToDefinition() => LspGoToDefinitionRequested?.Invoke(this, EventArgs.Empty);
    public void RequestLspFindReferences() => LspFindReferencesRequested?.Invoke(this, EventArgs.Empty);
    public void RequestLspCompletion() => LspCompletionRequested?.Invoke(this, EventArgs.Empty);
    public void RequestLspHover(int line, int col) => LspHoverRequested?.Invoke(this, (line, col));
    public void RequestAiGhostCompletion() => AiGhostCompletionRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void OpenAiInlineEdit()
    {
        IsAiInlineEditVisible = true;
        HasAiInlineProposal = false;
        AiInlineProposedCode = string.Empty;
        AiInlineStatus = string.Empty;
        if (SelectedLength > 0)
        {
            _aiEditStartOffset = Math.Clamp(SelectionStart, 0, TextDocument.TextLength);
            _aiEditLength = Math.Clamp(SelectedLength, 0, TextDocument.TextLength - _aiEditStartOffset);
        }
        else
        {
            int lineNum = Math.Clamp(Line, 1, TextDocument.LineCount);
            var docLine = TextDocument.GetLineByNumber(lineNum);
            _aiEditStartOffset = docLine.Offset;
            _aiEditLength = docLine.Length;
        }
        FocusAiInlineBoxRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void SubmitAiInlineEdit()
    {
        if (string.IsNullOrWhiteSpace(AiInlinePrompt) || IsAiInlineBusy) return;
        string targetCode = _aiEditLength > 0 && _aiEditStartOffset + _aiEditLength <= TextDocument.TextLength
            ? TextDocument.GetText(_aiEditStartOffset, _aiEditLength)
            : TextDocument.Text;
        IsAiInlineBusy = true;
        AiInlineStatus = "Generating edit...";
        AiInlineEditSubmitted?.Invoke(this, (targetCode, AiInlinePrompt));
    }

    [RelayCommand]
    public void AcceptAiInlineEdit()
    {
        if (!HasAiInlineProposal) return;
        if (_aiEditStartOffset >= 0 && _aiEditStartOffset + _aiEditLength <= TextDocument.TextLength)
        {
            TextDocument.Replace(_aiEditStartOffset, _aiEditLength, AiInlineProposedCode);
            CheckModified();
        }
        CancelAiInlineEdit();
    }

    [RelayCommand]
    public void CancelAiInlineEdit()
    {
        IsAiInlineEditVisible = false;
        HasAiInlineProposal = false;
        IsAiInlineBusy = false;
        AiInlinePrompt = string.Empty;
        AiInlineProposedCode = string.Empty;
        AiInlineStatus = string.Empty;
        FocusEditorRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void OpenRenameOverlay()
    {
        var (start, len) = TextManipulations.FindWordBoundaries(TextDocument.Text, CaretOffset);
        RenameNewName = len > 0 ? TextDocument.GetText(start, len) : string.Empty;
        IsRenameOverlayVisible = true;
        FocusRenameBoxRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ConfirmRenameSymbol()
    {
        if (!string.IsNullOrWhiteSpace(RenameNewName))
        {
            LspRenameRequested?.Invoke(this, RenameNewName.Trim());
        }
        IsRenameOverlayVisible = false;
        FocusEditorRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void CancelRenameOverlay()
    {
        IsRenameOverlayVisible = false;
        FocusEditorRequested?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateDiagnostics(IEnumerable<AgduBugdu.Core.Lsp.LspDiagnostic> diagnostics)
    {
        FileDiagnostics.Clear();
        foreach (var d in diagnostics) FileDiagnostics.Add(d);
    }

    public void DismissGhostText()
    {
        GhostSuggestion = string.Empty;
    }

    public void CloseLspCompletion()
    {
        IsLspCompletionVisible = false;
        LspCompletions.Clear();
    }

    [RelayCommand]
    public void RequestResolveMergeConflicts() => ResolveMergeConflictsRequested?.Invoke(this, EventArgs.Empty);

    public void RefreshMergeConflictState()
    {
        HasMergeConflicts = TextDocument != null && TextDiffEngine.HasMergeConflicts(TextDocument.Text);
    }

    public void ApplySettings(AgduBugdu.Core.Settings.EditorSettings settings)
    {
        if (settings == null) return;
        FontFamily = settings.FontFamily;
        FontSize = settings.FontSize;
        WordWrap = settings.WordWrap;
        TabSize = settings.TabSize;
        UseSpacesForTabs = settings.InsertSpaces;
        IsMinimapVisible = settings.ShowMinimap;
        ShowLineNumbers = settings.ShowLineNumbers;
        IsVimModeEnabled = settings.EnableVimMode;
        if (!IsVimModeEnabled)
        {
            VimEngine.ResetToNormal();
        }
        RefreshVimStatus();
    }

    public void RefreshVimStatus()
    {
        VimModeBadge = VimEngine.ModeBadge;
        VimStatusText = VimEngine.StatusPrompt;
    }

    [RelayCommand]
    public void ToggleMinimap()
    {
        IsMinimapVisible = !IsMinimapVisible;
    }

    // --- Breadcrumbs & Sticky Context Scroll ---
    public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = new();

    [ObservableProperty]
    private bool _showBreadcrumbs = true;

    [ObservableProperty]
    private bool _showStickyScroll = true;

    [ObservableProperty]
    private bool _isStickyHeaderVisible;

    [ObservableProperty]
    private string _stickyHeaderTitle = string.Empty;

    [ObservableProperty]
    private string _stickyHeaderIcon = "•";

    [ObservableProperty]
    private string _stickyHeaderBadgeColor = "#60A5FA";

    [ObservableProperty]
    private int _stickyHeaderLineNumber = 1;

    [RelayCommand]
    public void NavigateToBreadcrumb(BreadcrumbItem? item)
    {
        if (item != null)
        {
            ScrollToLine(item.LineNumber);
        }
    }

    [RelayCommand]
    public void NavigateToStickyHeader()
    {
        if (StickyHeaderLineNumber >= 1)
        {
            ScrollToLine(StickyHeaderLineNumber);
        }
    }

    [RelayCommand]
    public void ToggleBreadcrumbs()
    {
        ShowBreadcrumbs = !ShowBreadcrumbs;
        RefreshBreadcrumbs();
    }

    [RelayCommand]
    public void ToggleStickyScroll()
    {
        ShowStickyScroll = !ShowStickyScroll;
        if (!ShowStickyScroll)
        {
            IsStickyHeaderVisible = false;
        }
    }

    public void RefreshBreadcrumbs()
    {
        if (!ShowBreadcrumbs)
        {
            Breadcrumbs.Clear();
            return;
        }

        var items = BreadcrumbResolver.ResolveBreadcrumbs(FilePath, TextDocument.Text, Line);
        Breadcrumbs.Clear();
        foreach (var item in items)
        {
            Breadcrumbs.Add(item);
        }
    }

    public void UpdateStickyContext(int topVisibleLine)
    {
        if (!ShowStickyScroll || topVisibleLine <= 1)
        {
            IsStickyHeaderVisible = false;
            return;
        }

        var scope = BreadcrumbResolver.ResolveStickyScope(FilePath, TextDocument.Text, topVisibleLine);
        if (scope != null)
        {
            StickyHeaderTitle = scope.Title;
            StickyHeaderIcon = scope.Icon;
            StickyHeaderBadgeColor = scope.IconColor;
            StickyHeaderLineNumber = scope.LineNumber;
            IsStickyHeaderVisible = true;
        }
        else
        {
            IsStickyHeaderVisible = false;
        }
    }

    [ObservableProperty]
    private bool _showCodeLens = true;

    private string? _cachedAuthorTag;
    private Func<string, int>? _cachedWorkspaceRefCounter;

    public ObservableCollection<CodeLensItem> CodeLenses { get; } = new();

    public void RefreshCodeLenses(string? authorTag = null, Func<string, int>? workspaceRefCounter = null)
    {
        if (authorTag != null) _cachedAuthorTag = authorTag;
        if (workspaceRefCounter != null) _cachedWorkspaceRefCounter = workspaceRefCounter;

        if (!ShowCodeLens || TextDocument == null)
        {
            CodeLenses.Clear();
            return;
        }

        try
        {
            var ext = !string.IsNullOrEmpty(FilePath) ? Path.GetExtension(FilePath) : ".cs";
            var items = CodeLensEngine.ResolveCodeLenses(
                TextDocument.Text,
                ext,
                _cachedAuthorTag,
                _cachedWorkspaceRefCounter);

            CodeLenses.Clear();
            foreach (var item in items)
            {
                CodeLenses.Add(item);
            }
        }
        catch
        {
            // Resilient during active edits
        }
    }

    [RelayCommand]
    public void ToggleCodeLens()
    {
        ShowCodeLens = !ShowCodeLens;
        RefreshCodeLenses();
    }

    // --- Search & Replace State ---
    [ObservableProperty]
    private bool _isFindVisible;

    [ObservableProperty]
    private bool _isReplaceVisible;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _replaceQuery = string.Empty;

    [ObservableProperty]
    private bool _matchCase;

    [ObservableProperty]
    private bool _matchWholeWord;

    [ObservableProperty]
    private bool _useRegex;

    [ObservableProperty]
    private string _searchMatchStatus = string.Empty;

    [ObservableProperty]
    private bool _hasSearchMatches;

    // --- Go To Line State ---
    [ObservableProperty]
    private bool _isGoToLineVisible;

    [ObservableProperty]
    private string _goToLineInput = string.Empty;

    [ObservableProperty]
    private string _goToLinePrompt = "Go to Line:Column (e.g. 10:5)";

    public event EventHandler? CaretMoved;
    public event EventHandler<string>? RunTestRequested;
    public event EventHandler<string>? FindReferencesRequested;

    public void RequestRunTest(string testName) => RunTestRequested?.Invoke(this, testName);
    public void RequestFindReferences(string symbolName) => FindReferencesRequested?.Invoke(this, symbolName);

    public event EventHandler<int>? ScrollToLineRequested;
    public void ScrollToLine(int line) => ScrollToLineRequested?.Invoke(this, line);
    public event EventHandler<(int Offset, int Length)>? SelectTextRequested;
    public event EventHandler? FocusSearchBoxRequested;
    public event EventHandler? FocusGoToLineRequested;
    public event EventHandler? FocusEditorRequested;
    public event EventHandler? CutRequested;
    public event EventHandler? CopyRequested;
    public event EventHandler? PasteRequested;
    public event EventHandler? SelectAllRequested;
    public event EventHandler? FoldCurrentBlockRequested;
    public event EventHandler? UnfoldCurrentBlockRequested;
    public event EventHandler? FoldAllRequested;
    public event EventHandler? UnfoldAllRequested;

    public void RequestCut() => CutRequested?.Invoke(this, EventArgs.Empty);
    public void RequestCopy() => CopyRequested?.Invoke(this, EventArgs.Empty);
    public void RequestPaste() => PasteRequested?.Invoke(this, EventArgs.Empty);
    public void RequestSelectAll() => SelectAllRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void FoldCurrentBlock() => FoldCurrentBlockRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void UnfoldCurrentBlock() => UnfoldCurrentBlockRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void FoldAll() => FoldAllRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void UnfoldAll() => UnfoldAllRequested?.Invoke(this, EventArgs.Empty);

    public void Undo()
    {
        if (TextDocument.UndoStack.CanUndo)
        {
            TextDocument.UndoStack.Undo();
            CheckModified();
        }
    }

    public void Redo()
    {
        if (TextDocument.UndoStack.CanRedo)
        {
            TextDocument.UndoStack.Redo();
            CheckModified();
        }
    }

    public Func<string?>? GetSelectedTextFunc { get; set; }

    public static Func<string, (string LinePrefix, string? BlockStart, string? BlockEnd)>? CommentSyntaxResolver { get; set; }

    public EditorDocumentViewModel()
    {
        Id = Guid.NewGuid().ToString();
        Title = FileName;
        _originalText = TextDocument.Text;
        TextDocument.UndoStack.MarkAsOriginalFile();
        RefreshBreadcrumbs();
        RefreshCodeLenses();
    }

    partial void OnFileNameChanged(string value)
    {
        Title = IsModified ? $"{value}*" : value;
        RefreshBreadcrumbs();
    }

    partial void OnFilePathChanged(string value)
    {
        RefreshBreadcrumbs();
        RefreshCodeLenses();
    }

    partial void OnTextDocumentChanged(TextDocument value)
    {
        if (value != null)
        {
            _originalText = value.Text;
            value.UndoStack.MarkAsOriginalFile();
        }
        else
        {
            _originalText = string.Empty;
        }
        IsModified = false;
        Title = FileName;
        UpdateSearchMatches();
        RefreshBreadcrumbs();
        RefreshCodeLenses();
        RefreshMergeConflictState();
    }

    partial void OnLineChanged(int value)
    {
        CaretMoved?.Invoke(this, EventArgs.Empty);
        RefreshBreadcrumbs();
    }

    partial void OnColumnChanged(int value)
    {
        CaretMoved?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSearchQueryChanged(string value)
    {
        UpdateSearchMatches();
    }

    partial void OnMatchCaseChanged(bool value)
    {
        UpdateSearchMatches();
    }

    partial void OnMatchWholeWordChanged(bool value)
    {
        UpdateSearchMatches();
    }

    partial void OnUseRegexChanged(bool value)
    {
        UpdateSearchMatches();
    }

    public void NavigateTo(int line, int column = 1)
    {
        Line = line;
        Column = column;
        ScrollToLineRequested?.Invoke(this, line);
    }

    public void CheckModified()
    {
        bool modified = !TextDocument.UndoStack.IsOriginalFile && TextDocument.Text != _originalText;
        if (IsModified != modified)
        {
            IsModified = modified;
            Title = modified ? $"{FileName}*" : FileName;
        }
    }

    public void InsertText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        int offset;
        try
        {
            if (Line > 0 && Line <= TextDocument.LineCount)
            {
                var docLine = TextDocument.GetLineByNumber(Line);
                int colOffset = Math.Clamp(Column - 1, 0, docLine.Length);
                offset = docLine.Offset + colOffset;
            }
            else
            {
                offset = TextDocument.TextLength;
            }
        }
        catch
        {
            offset = TextDocument.TextLength;
        }

        TextDocument.Insert(offset, text);
        CheckModified();
    }

    public string GetText() => TextDocument.Text;

    public void SetText(string text)
    {
        TextDocument.Text = text ?? string.Empty;
        CheckModified();
    }

    // --- Find & Replace Logic ---

    public SearchOptions GetSearchOptions() => new(SearchQuery, MatchCase, MatchWholeWord, UseRegex);

    public void UpdateSearchMatches()
    {
        if (!IsFindVisible || string.IsNullOrEmpty(SearchQuery))
        {
            SearchMatchStatus = string.Empty;
            HasSearchMatches = false;
            return;
        }

        var matches = SearchEngine.FindAll(TextDocument.Text, GetSearchOptions());
        HasSearchMatches = matches.Count > 0;
        if (matches.Count == 0)
        {
            SearchMatchStatus = "No results";
        }
        else
        {
            int currentIndex = -1;
            for (int i = 0; i < matches.Count; i++)
            {
                if (matches[i].Offset <= CaretOffset && CaretOffset <= matches[i].Offset + matches[i].Length)
                {
                    currentIndex = i;
                    break;
                }
            }

            SearchMatchStatus = currentIndex >= 0 ? $"{currentIndex + 1} of {matches.Count}" : $"{matches.Count} found";
        }
    }

    [RelayCommand]
    public void OpenFind(string? initialQuery = null)
    {
        IsFindVisible = true;
        if (!string.IsNullOrEmpty(initialQuery))
        {
            SearchQuery = initialQuery;
        }
        UpdateSearchMatches();
        FocusSearchBoxRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void OpenReplace(string? initialQuery = null)
    {
        IsFindVisible = true;
        IsReplaceVisible = true;
        if (!string.IsNullOrEmpty(initialQuery))
        {
            SearchQuery = initialQuery;
        }
        UpdateSearchMatches();
        FocusSearchBoxRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void CloseFind()
    {
        IsFindVisible = false;
        IsReplaceVisible = false;
        SearchMatchStatus = string.Empty;
        FocusEditorRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ToggleReplace()
    {
        IsReplaceVisible = !IsReplaceVisible;
    }

    [RelayCommand]
    public void FindNext()
    {
        if (string.IsNullOrEmpty(SearchQuery))
            return;

        int searchStart = CaretOffset;
        if (SelectedLength > 0)
            searchStart = CaretOffset + SelectedLength;

        var match = SearchEngine.FindNext(TextDocument.Text, GetSearchOptions(), searchStart);
        if (match != null)
        {
            var m = match.Value;
            SelectionStart = m.Result.Offset;
            SelectedLength = m.Result.Length;
            SelectTextRequested?.Invoke(this, (m.Result.Offset, m.Result.Length));
            CaretOffset = m.Result.Offset;
            SearchMatchStatus = $"{m.Index + 1} of {m.TotalCount}";
            HasSearchMatches = true;
        }
        else
        {
            SelectedLength = 0;
            SearchMatchStatus = "No results";
            HasSearchMatches = false;
        }
    }

    [RelayCommand]
    public void FindPrevious()
    {
        if (string.IsNullOrEmpty(SearchQuery))
            return;

        var match = SearchEngine.FindPrevious(TextDocument.Text, GetSearchOptions(), CaretOffset);
        if (match != null)
        {
            var m = match.Value;
            SelectionStart = m.Result.Offset;
            SelectedLength = m.Result.Length;
            SelectTextRequested?.Invoke(this, (m.Result.Offset, m.Result.Length));
            CaretOffset = m.Result.Offset;
            SearchMatchStatus = $"{m.Index + 1} of {m.TotalCount}";
            HasSearchMatches = true;
        }
        else
        {
            SelectedLength = 0;
            SearchMatchStatus = "No results";
            HasSearchMatches = false;
        }
    }

    [RelayCommand]
    public void ReplaceCurrent()
    {
        if (string.IsNullOrEmpty(SearchQuery))
            return;

        var options = GetSearchOptions();
        var selectedText = GetSelectedTextFunc?.Invoke();
        if (string.IsNullOrEmpty(selectedText) && SelectedLength > 0 &&
            SelectionStart >= 0 && SelectionStart + SelectedLength <= TextDocument.TextLength)
        {
            selectedText = TextDocument.GetText(SelectionStart, SelectedLength);
        }
        bool isMatch = false;

        if (!string.IsNullOrEmpty(selectedText))
        {
            var matches = SearchEngine.FindAll(selectedText, options);
            if (matches.Count == 1 && matches[0].Length == selectedText.Length)
            {
                isMatch = true;
            }
        }

        if (isMatch)
        {
            var replacement = ReplaceQuery ?? string.Empty;
            int replaceStart = SelectionStart;
            int replaceLength = SelectedLength;
            TextDocument.Replace(replaceStart, replaceLength, replacement);
            CheckModified();

            // Advance caret past replacement and clear selection so FindNext searches after it
            CaretOffset = replaceStart + replacement.Length;
            SelectionStart = CaretOffset;
            SelectedLength = 0;
            FindNext();
        }
        else
        {
            FindNext();
        }
    }

    [RelayCommand]
    public void ReplaceAll()
    {
        if (string.IsNullOrEmpty(SearchQuery))
            return;

        var (newText, count) = SearchEngine.ReplaceAll(TextDocument.Text, GetSearchOptions(), ReplaceQuery ?? string.Empty);
        if (count > 0)
        {
            TextDocument.Text = newText;
            CheckModified();
            SearchMatchStatus = $"{count} replaced";
            HasSearchMatches = false;
        }
        else
        {
            SearchMatchStatus = "No results";
            HasSearchMatches = false;
        }
    }

    // --- Go To Line Logic ---

    [RelayCommand]
    public void OpenGoToLine()
    {
        IsGoToLineVisible = true;
        GoToLineInput = $"{Line}:{Column}";
        GoToLinePrompt = $"Current: Line {Line}, Col {Column}. Range: 1 - {Math.Max(1, TextDocument.LineCount)}";
        FocusGoToLineRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ConfirmGoToLine()
    {
        if (string.IsNullOrWhiteSpace(GoToLineInput))
        {
            IsGoToLineVisible = false;
            FocusEditorRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        var clean = GoToLineInput.Trim().ToLowerInvariant().Replace("line", "").Trim();
        var parts = clean.Split(new[] { ':', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        int targetLine = Line;
        int targetCol = 1;

        if (parts.Length > 0 && int.TryParse(parts[0], out int parsedLine))
        {
            targetLine = Math.Clamp(parsedLine, 1, Math.Max(1, TextDocument.LineCount));
        }
        if (parts.Length > 1 && int.TryParse(parts[1], out int parsedCol))
        {
            targetCol = Math.Max(1, parsedCol);
        }

        NavigateTo(targetLine, targetCol);
        IsGoToLineVisible = false;
        FocusEditorRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void CancelGoToLine()
    {
        IsGoToLineVisible = false;
        FocusEditorRequested?.Invoke(this, EventArgs.Empty);
    }

    // --- Matching Bracket Logic ---

    [RelayCommand]
    public void GoToMatchingBracket()
    {
        var targetOffset = BracketMatcher.FindMatchingBracket(TextDocument.Text, CaretOffset);
        if (targetOffset.HasValue)
        {
            SelectTextRequested?.Invoke(this, (targetOffset.Value, 0));
            CaretOffset = targetOffset.Value;
        }
    }

    // --- Editing & Line Manipulations (Phase 2) ---

    private (string LinePrefix, string? BlockStart, string? BlockEnd) ResolveCommentSyntax()
    {
        if (CommentSyntaxResolver != null)
        {
            try
            {
                return CommentSyntaxResolver(FilePath);
            }
            catch
            {
                // Fall back to built-in rules
            }
        }
        return CommentSyntax.GetCommentSyntax(FilePath);
    }

    private void RequestSelectText(int offset, int length)
    {
        SelectTextRequested?.Invoke(this, (offset, length));
        SelectionStart = offset;
        SelectedLength = length;
        CaretOffset = offset + length;
    }

    [RelayCommand]
    public void ToggleLineComment()
    {
        if (TextDocument.LineCount == 0)
            return;

        int selStart = SelectedLength > 0 ? SelectionStart : CaretOffset;
        int selLen = SelectedLength;

        selStart = Math.Clamp(selStart, 0, TextDocument.TextLength);
        int selEnd = Math.Clamp(selStart + selLen, 0, TextDocument.TextLength);

        var startDocLine = TextDocument.GetLineByOffset(selStart);
        var endDocLine = TextDocument.GetLineByOffset(selEnd);

        int startLineNum = startDocLine.LineNumber;
        int endLineNum = endDocLine.LineNumber;

        if (selLen > 0 && endDocLine.Offset == selEnd && endLineNum > startLineNum)
        {
            endLineNum--;
        }

        var (linePrefix, _, _) = ResolveCommentSyntax();

        var lineTexts = new List<string>();
        for (int i = startLineNum; i <= endLineNum; i++)
        {
            var l = TextDocument.GetLineByNumber(i);
            lineTexts.Add(TextDocument.GetText(l.Offset, l.Length));
        }

        var (updatedLines, _) = TextManipulations.ToggleLineComments(lineTexts, linePrefix);

        TextDocument.BeginUpdate();
        try
        {
            for (int i = 0; i < updatedLines.Count; i++)
            {
                var lineNum = startLineNum + i;
                var l = TextDocument.GetLineByNumber(lineNum);
                TextDocument.Replace(l.Offset, l.Length, updatedLines[i]);
            }
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();

        var firstLine = TextDocument.GetLineByNumber(startLineNum);
        var lastLine = TextDocument.GetLineByNumber(endLineNum);
        if (selLen > 0)
        {
            int newSelStart = firstLine.Offset;
            int newSelLen = (lastLine.Offset + lastLine.Length) - firstLine.Offset;
            RequestSelectText(newSelStart, newSelLen);
        }
        else
        {
            int targetCol = Math.Clamp(Column, 1, firstLine.Length + 1);
            int newCaret = firstLine.Offset + (targetCol - 1);
            RequestSelectText(newCaret, 0);
        }
    }

    [RelayCommand]
    public void ToggleBlockComment()
    {
        if (TextDocument.LineCount == 0)
            return;

        var (_, blockStart, blockEnd) = ResolveCommentSyntax();
        blockStart ??= "/*";
        blockEnd ??= "*/";

        int selStart = SelectedLength > 0 ? SelectionStart : CaretOffset;
        int selLen = SelectedLength;

        selStart = Math.Clamp(selStart, 0, TextDocument.TextLength);
        selLen = Math.Clamp(selLen, 0, TextDocument.TextLength - selStart);

        if (selLen > 0)
        {
            string selectedText = TextDocument.GetText(selStart, selLen);
            var (newText, _) = TextManipulations.ToggleBlockComment(selectedText, blockStart, blockEnd);

            TextDocument.BeginUpdate();
            try
            {
                TextDocument.Replace(selStart, selLen, newText);
            }
            finally
            {
                TextDocument.EndUpdate();
            }

            CheckModified();
            RequestSelectText(selStart, newText.Length);
        }
        else
        {
            var line = TextDocument.GetLineByOffset(selStart);
            string lineText = TextDocument.GetText(line.Offset, line.Length);
            if (!string.IsNullOrWhiteSpace(lineText))
            {
                var (newText, _) = TextManipulations.ToggleBlockComment(lineText, blockStart, blockEnd);
                TextDocument.BeginUpdate();
                try
                {
                    TextDocument.Replace(line.Offset, line.Length, newText);
                }
                finally
                {
                    TextDocument.EndUpdate();
                }

                CheckModified();
                RequestSelectText(line.Offset, newText.Length);
            }
            else
            {
                string emptyComment = $"{blockStart}  {blockEnd}";
                TextDocument.BeginUpdate();
                try
                {
                    TextDocument.Insert(selStart, emptyComment);
                }
                finally
                {
                    TextDocument.EndUpdate();
                }

                CheckModified();
                RequestSelectText(selStart + blockStart.Length + 1, 0);
            }
        }
    }

    [RelayCommand]
    public void MoveLineUp()
    {
        if (TextDocument.LineCount <= 1) return;

        int selStart = SelectedLength > 0 ? SelectionStart : CaretOffset;
        int selEnd = selStart + SelectedLength;
        selStart = Math.Clamp(selStart, 0, TextDocument.TextLength);
        selEnd = Math.Clamp(selEnd, 0, TextDocument.TextLength);

        var startDocLine = TextDocument.GetLineByOffset(selStart);
        var endDocLine = TextDocument.GetLineByOffset(selEnd);
        int startLineNum = startDocLine.LineNumber;
        int endLineNum = endDocLine.LineNumber;
        if (SelectedLength > 0 && endDocLine.Offset == selEnd && endLineNum > startLineNum)
            endLineNum--;

        if (startLineNum <= 1) return;

        var prevLine = TextDocument.GetLineByNumber(startLineNum - 1);
        string prevLineText = TextDocument.GetText(prevLine.Offset, prevLine.Length);

        var blockStartOffset = startDocLine.Offset;
        var blockLastLine = TextDocument.GetLineByNumber(endLineNum);
        int blockLength = (blockLastLine.Offset + blockLastLine.Length) - blockStartOffset;
        string blockText = TextDocument.GetText(blockStartOffset, blockLength);

        string delimiter = prevLine.DelimiterLength > 0
            ? TextDocument.GetText(prevLine.Offset + prevLine.Length, prevLine.DelimiterLength)
            : "\n";

        TextDocument.BeginUpdate();
        try
        {
            int totalReplaceOffset = prevLine.Offset;
            int totalReplaceLength = (blockLastLine.Offset + blockLastLine.Length) - prevLine.Offset;
            string combined = blockText + delimiter + prevLineText;
            TextDocument.Replace(totalReplaceOffset, totalReplaceLength, combined);
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();

        var newStart = TextDocument.GetLineByNumber(startLineNum - 1);
        var newEnd = TextDocument.GetLineByNumber(endLineNum - 1);
        int newSelStart = newStart.Offset;
        int newSelLength = (newEnd.Offset + newEnd.Length) - newStart.Offset;
        RequestSelectText(newSelStart, SelectedLength > 0 ? newSelLength : 0);
    }

    [RelayCommand]
    public void MoveLineDown()
    {
        if (TextDocument.LineCount <= 1) return;

        int selStart = SelectedLength > 0 ? SelectionStart : CaretOffset;
        int selEnd = selStart + SelectedLength;
        selStart = Math.Clamp(selStart, 0, TextDocument.TextLength);
        selEnd = Math.Clamp(selEnd, 0, TextDocument.TextLength);

        var startDocLine = TextDocument.GetLineByOffset(selStart);
        var endDocLine = TextDocument.GetLineByOffset(selEnd);
        int startLineNum = startDocLine.LineNumber;
        int endLineNum = endDocLine.LineNumber;
        if (SelectedLength > 0 && endDocLine.Offset == selEnd && endLineNum > startLineNum)
            endLineNum--;

        if (endLineNum >= TextDocument.LineCount) return;

        var nextLine = TextDocument.GetLineByNumber(endLineNum + 1);
        string nextLineText = TextDocument.GetText(nextLine.Offset, nextLine.Length);

        var blockStartOffset = startDocLine.Offset;
        var blockLastLine = TextDocument.GetLineByNumber(endLineNum);
        int blockLength = (blockLastLine.Offset + blockLastLine.Length) - blockStartOffset;
        string blockText = TextDocument.GetText(blockStartOffset, blockLength);

        string delimiter = blockLastLine.DelimiterLength > 0
            ? TextDocument.GetText(blockLastLine.Offset + blockLastLine.Length, blockLastLine.DelimiterLength)
            : "\n";

        TextDocument.BeginUpdate();
        try
        {
            int totalReplaceOffset = blockStartOffset;
            int totalReplaceLength = (nextLine.Offset + nextLine.Length) - blockStartOffset;
            string combined = nextLineText + delimiter + blockText;
            TextDocument.Replace(totalReplaceOffset, totalReplaceLength, combined);
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();

        var newStart = TextDocument.GetLineByNumber(startLineNum + 1);
        var newEnd = TextDocument.GetLineByNumber(endLineNum + 1);
        int newSelStart = newStart.Offset;
        int newSelLength = (newEnd.Offset + newEnd.Length) - newStart.Offset;
        RequestSelectText(newSelStart, SelectedLength > 0 ? newSelLength : 0);
    }

    [RelayCommand]
    public void DuplicateLineDown()
    {
        if (TextDocument.LineCount == 0) return;

        int selStart = SelectedLength > 0 ? SelectionStart : CaretOffset;
        int selEnd = selStart + SelectedLength;
        selStart = Math.Clamp(selStart, 0, TextDocument.TextLength);
        selEnd = Math.Clamp(selEnd, 0, TextDocument.TextLength);

        var startDocLine = TextDocument.GetLineByOffset(selStart);
        var endDocLine = TextDocument.GetLineByOffset(selEnd);
        int startLineNum = startDocLine.LineNumber;
        int endLineNum = endDocLine.LineNumber;
        if (SelectedLength > 0 && endDocLine.Offset == selEnd && endLineNum > startLineNum)
            endLineNum--;

        var blockLastLine = TextDocument.GetLineByNumber(endLineNum);
        int blockLength = (blockLastLine.Offset + blockLastLine.Length) - startDocLine.Offset;
        string blockText = TextDocument.GetText(startDocLine.Offset, blockLength);

        string delimiter = blockLastLine.DelimiterLength > 0
            ? TextDocument.GetText(blockLastLine.Offset + blockLastLine.Length, blockLastLine.DelimiterLength)
            : "\n";

        TextDocument.BeginUpdate();
        try
        {
            if (endLineNum < TextDocument.LineCount)
            {
                int insertOffset = blockLastLine.Offset + blockLastLine.TotalLength;
                TextDocument.Insert(insertOffset, blockText + delimiter);
            }
            else
            {
                TextDocument.Insert(TextDocument.TextLength, delimiter + blockText);
            }
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();

        int lineSpan = endLineNum - startLineNum + 1;
        var newStart = TextDocument.GetLineByNumber(startLineNum + lineSpan);
        var newEnd = TextDocument.GetLineByNumber(endLineNum + lineSpan);
        RequestSelectText(newStart.Offset, SelectedLength > 0 ? (newEnd.Offset + newEnd.Length) - newStart.Offset : 0);
    }

    [RelayCommand]
    public void DuplicateLineUp()
    {
        if (TextDocument.LineCount == 0) return;

        int selStart = SelectedLength > 0 ? SelectionStart : CaretOffset;
        int selEnd = selStart + SelectedLength;
        selStart = Math.Clamp(selStart, 0, TextDocument.TextLength);
        selEnd = Math.Clamp(selEnd, 0, TextDocument.TextLength);

        var startDocLine = TextDocument.GetLineByOffset(selStart);
        var endDocLine = TextDocument.GetLineByOffset(selEnd);
        int startLineNum = startDocLine.LineNumber;
        int endLineNum = endDocLine.LineNumber;
        if (SelectedLength > 0 && endDocLine.Offset == selEnd && endLineNum > startLineNum)
            endLineNum--;

        var blockLastLine = TextDocument.GetLineByNumber(endLineNum);
        int blockLength = (blockLastLine.Offset + blockLastLine.Length) - startDocLine.Offset;
        string blockText = TextDocument.GetText(startDocLine.Offset, blockLength);

        string delimiter = startDocLine.DelimiterLength > 0
            ? TextDocument.GetText(startDocLine.Offset + startDocLine.Length, startDocLine.DelimiterLength)
            : "\n";

        TextDocument.BeginUpdate();
        try
        {
            TextDocument.Insert(startDocLine.Offset, blockText + delimiter);
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();

        var newStart = TextDocument.GetLineByNumber(startLineNum);
        var newEnd = TextDocument.GetLineByNumber(endLineNum);
        RequestSelectText(newStart.Offset, SelectedLength > 0 ? (newEnd.Offset + newEnd.Length) - newStart.Offset : 0);
    }

    [RelayCommand]
    public void DeleteLine()
    {
        if (TextDocument.LineCount == 0) return;
        if (TextDocument.LineCount == 1)
        {
            TextDocument.Text = string.Empty;
            CheckModified();
            RequestSelectText(0, 0);
            return;
        }

        int selStart = SelectedLength > 0 ? SelectionStart : CaretOffset;
        int selEnd = selStart + SelectedLength;
        selStart = Math.Clamp(selStart, 0, TextDocument.TextLength);
        selEnd = Math.Clamp(selEnd, 0, TextDocument.TextLength);

        var startDocLine = TextDocument.GetLineByOffset(selStart);
        var endDocLine = TextDocument.GetLineByOffset(selEnd);
        int startLineNum = startDocLine.LineNumber;
        int endLineNum = endDocLine.LineNumber;
        if (SelectedLength > 0 && endDocLine.Offset == selEnd && endLineNum > startLineNum)
            endLineNum--;

        var blockLastLine = TextDocument.GetLineByNumber(endLineNum);

        TextDocument.BeginUpdate();
        try
        {
            if (endLineNum < TextDocument.LineCount)
            {
                int removeOffset = startDocLine.Offset;
                int removeLength = (blockLastLine.Offset + blockLastLine.TotalLength) - removeOffset;
                TextDocument.Remove(removeOffset, removeLength);
            }
            else
            {
                if (startLineNum > 1)
                {
                    var prevLine = TextDocument.GetLineByNumber(startLineNum - 1);
                    int removeOffset = prevLine.Offset + prevLine.Length;
                    int removeLength = TextDocument.TextLength - removeOffset;
                    TextDocument.Remove(removeOffset, removeLength);
                }
                else
                {
                    TextDocument.Text = string.Empty;
                }
            }
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();

        int targetLine = Math.Clamp(startLineNum, 1, TextDocument.LineCount);
        var line = TextDocument.GetLineByNumber(targetLine);
        RequestSelectText(line.Offset, 0);
    }

    [RelayCommand]
    public void JoinLines()
    {
        if (TextDocument.LineCount <= 1) return;

        int selStart = SelectedLength > 0 ? SelectionStart : CaretOffset;
        int selEnd = selStart + SelectedLength;
        selStart = Math.Clamp(selStart, 0, TextDocument.TextLength);
        selEnd = Math.Clamp(selEnd, 0, TextDocument.TextLength);

        var startDocLine = TextDocument.GetLineByOffset(selStart);
        var endDocLine = TextDocument.GetLineByOffset(selEnd);
        int startLineNum = startDocLine.LineNumber;
        int endLineNum = endDocLine.LineNumber;

        if (SelectedLength == 0 || startLineNum == endLineNum)
        {
            if (startLineNum >= TextDocument.LineCount) return;
            endLineNum = startLineNum + 1;
        }

        var lines = new List<string>();
        for (int i = startLineNum; i <= endLineNum; i++)
        {
            var l = TextDocument.GetLineByNumber(i);
            lines.Add(TextDocument.GetText(l.Offset, l.Length));
        }

        string joined = TextManipulations.JoinLines(lines);

        var first = TextDocument.GetLineByNumber(startLineNum);
        var last = TextDocument.GetLineByNumber(endLineNum);

        TextDocument.BeginUpdate();
        try
        {
            int replaceOffset = first.Offset;
            int replaceLength = (last.Offset + last.Length) - first.Offset;
            TextDocument.Replace(replaceOffset, replaceLength, joined);
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();
        RequestSelectText(first.Offset + joined.Length, 0);
    }

    [RelayCommand]
    public void TransformUppercase() => TransformCase(true);

    [RelayCommand]
    public void TransformLowercase() => TransformCase(false);

    private void TransformCase(bool toUpper)
    {
        if (TextDocument.TextLength == 0) return;

        if (SelectedLength > 0)
        {
            int selStart = Math.Clamp(SelectionStart, 0, TextDocument.TextLength);
            int selLen = Math.Clamp(SelectedLength, 0, TextDocument.TextLength - selStart);
            string text = TextDocument.GetText(selStart, selLen);
            string transformed = toUpper ? text.ToUpperInvariant() : text.ToLowerInvariant();
            TextDocument.BeginUpdate();
            try
            {
                TextDocument.Replace(selStart, selLen, transformed);
            }
            finally
            {
                TextDocument.EndUpdate();
            }

            CheckModified();
            RequestSelectText(selStart, selLen);
        }
        else
        {
            var (wordStart, wordLen) = TextManipulations.FindWordBoundaries(TextDocument.Text, CaretOffset);
            if (wordLen > 0)
            {
                string word = TextDocument.GetText(wordStart, wordLen);
                string transformed = toUpper ? word.ToUpperInvariant() : word.ToLowerInvariant();
                TextDocument.BeginUpdate();
                try
                {
                    TextDocument.Replace(wordStart, wordLen, transformed);
                }
                finally
                {
                    TextDocument.EndUpdate();
                }

                CheckModified();
                RequestSelectText(wordStart + wordLen, 0);
            }
        }
    }

    [RelayCommand]
    public void ToggleWordWrap()
    {
        WordWrap = !WordWrap;
    }

    // --- Phase 3 Formatting & Status Methods ---

    public void ConvertToCrlf()
    {
        var text = TextDocument.Text;
        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        var crlf = normalized.Replace("\n", "\r\n");
        if (crlf != text)
        {
            TextDocument.Text = crlf;
            CheckModified();
        }
        LineEnding = "CRLF";
    }

    public void ConvertToLf()
    {
        var text = TextDocument.Text;
        var lf = text.Replace("\r\n", "\n").Replace("\r", "\n");
        if (lf != text)
        {
            TextDocument.Text = lf;
            CheckModified();
        }
        LineEnding = "LF";
    }

    public void SetTabSize(int size)
    {
        TabSize = Math.Clamp(size, 1, 16);
    }

    public void ConvertTabsToSpaces()
    {
        var text = TextDocument.Text;
        string spaces = new string(' ', TabSize);
        var converted = text.Replace("\t", spaces);
        if (converted != text)
        {
            TextDocument.Text = converted;
            CheckModified();
        }
        UseSpacesForTabs = true;
    }

    public void ConvertSpacesToTabs()
    {
        var text = TextDocument.Text;
        string spaces = new string(' ', TabSize);
        var converted = text.Replace(spaces, "\t");
        if (converted != text)
        {
            TextDocument.Text = converted;
            CheckModified();
        }
        UseSpacesForTabs = false;
    }

    public void SetEncoding(string encoding)
    {
        EncodingName = encoding;
    }

    public System.Text.Encoding GetEncoding()
    {
        return EncodingName switch
        {
            "UTF-8 with BOM" or "UTF-8-BOM" => new System.Text.UTF8Encoding(true),
            "UTF-16 LE" or "UTF-16LE" => System.Text.Encoding.Unicode,
            "ASCII" => System.Text.Encoding.ASCII,
            _ => new System.Text.UTF8Encoding(false)
        };
    }

    public void DetectLineEndings()
    {
        var text = TextDocument.Text;
        if (text.Contains("\r\n"))
        {
            LineEnding = "CRLF";
        }
        else if (text.Contains("\n"))
        {
            LineEnding = "LF";
        }
        else
        {
            LineEnding = Environment.NewLine == "\r\n" ? "CRLF" : "LF";
        }
    }

    public static EditorDocumentViewModel FromFile(string path)
    {
        string content;
        string encodingName = "UTF-8";
        if (File.Exists(path))
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                encodingName = "UTF-8 with BOM";
                content = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }
            else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                encodingName = "UTF-16 LE";
                content = System.Text.Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }
            else
            {
                content = System.Text.Encoding.UTF8.GetString(bytes);
            }
        }
        else
        {
            content = string.Empty;
        }

        var textDoc = new TextDocument(content);
        textDoc.UndoStack.MarkAsOriginalFile();
        var vm = new EditorDocumentViewModel
        {
            FilePath = path,
            FileName = Path.GetFileName(path),
            Id = path,
            TextDocument = textDoc,
            EncodingName = encodingName,
            IsModified = false
        };
        vm._originalText = textDoc.Text;
        vm.Title = vm.FileName;
        vm.DetectLineEndings();
        return vm;
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(FilePath))
            return;

        File.WriteAllText(FilePath, TextDocument.Text, GetEncoding());
        _originalText = TextDocument.Text;
        TextDocument.UndoStack.MarkAsOriginalFile();
        IsModified = false;
        Title = FileName;
    }

    public void SaveAs(string newPath)
    {
        FilePath = newPath;
        FileName = Path.GetFileName(newPath);
        Id = newPath;
        Save();
    }

    public void RestoreUnsavedContent(string unsavedContent)
    {
        unsavedContent ??= string.Empty;
        if (TextDocument.Text != unsavedContent)
        {
            TextDocument.Text = unsavedContent;
            IsDefaultWelcomeBuffer = false;
            IsModified = true;
            Title = $"{FileName}*";
        }
    }

    public string GetSelectionOrCurrentLine(out bool hadSelection, out int nextLineNumber)
    {
        hadSelection = SelectedLength > 0;
        nextLineNumber = Line;

        if (TextDocument == null)
            return string.Empty;

        if (hadSelection)
        {
            int start = Math.Clamp(SelectionStart, 0, TextDocument.TextLength);
            int len = Math.Clamp(SelectedLength, 0, TextDocument.TextLength - start);
            return TextDocument.GetText(start, len);
        }

        int lineNum = Math.Clamp(Line, 1, TextDocument.LineCount);
        var docLine = TextDocument.GetLineByNumber(lineNum);
        nextLineNumber = Math.Min(lineNum + 1, TextDocument.LineCount);
        return TextDocument.GetText(docLine.Offset, docLine.Length);
    }

    public event EventHandler<IReadOnlyList<MacroStep>>? MacroPlaybackRequested;
    public void RequestMacroPlayback(IReadOnlyList<MacroStep> steps) => MacroPlaybackRequested?.Invoke(this, steps);

    // --- Text Power Tools ---

    [RelayCommand] public void SortLinesAscending() => ApplyLineTransform(l => TextManipulations.SortLines(l, TextManipulations.LineSortMode.Ascending));
    [RelayCommand] public void SortLinesDescending() => ApplyLineTransform(l => TextManipulations.SortLines(l, TextManipulations.LineSortMode.Descending));
    [RelayCommand] public void SortLinesNumeric() => ApplyLineTransform(l => TextManipulations.SortLines(l, TextManipulations.LineSortMode.NumericAscending));
    [RelayCommand] public void SortLinesCaseInsensitive() => ApplyLineTransform(l => TextManipulations.SortLines(l, TextManipulations.LineSortMode.CaseInsensitiveAscending));
    [RelayCommand] public void DeduplicateLines() => ApplyLineTransform(l => TextManipulations.DeduplicateLines(l));
    [RelayCommand] public void RemoveEmptyLines() => ApplyLineTransform(l => TextManipulations.RemoveEmptyLines(l));
    [RelayCommand] public void TrimTrailingWhitespace() => ApplyLineTransform(TextManipulations.TrimTrailingWhitespace, applyToWholeDocIfNoSelection: true);

    [RelayCommand] public void TransformToCamelCase() => ApplySelectionOrWordTransform(s => TextManipulations.ConvertIdentifierCase(s, TextManipulations.IdentifierCase.Camel));
    [RelayCommand] public void TransformToPascalCase() => ApplySelectionOrWordTransform(s => TextManipulations.ConvertIdentifierCase(s, TextManipulations.IdentifierCase.Pascal));
    [RelayCommand] public void TransformToSnakeCase() => ApplySelectionOrWordTransform(s => TextManipulations.ConvertIdentifierCase(s, TextManipulations.IdentifierCase.Snake));
    [RelayCommand] public void TransformToKebabCase() => ApplySelectionOrWordTransform(s => TextManipulations.ConvertIdentifierCase(s, TextManipulations.IdentifierCase.Kebab));
    [RelayCommand] public void TransformToConstantCase() => ApplySelectionOrWordTransform(s => TextManipulations.ConvertIdentifierCase(s, TextManipulations.IdentifierCase.Constant));
    [RelayCommand] public void TransformToTitleCase() => ApplySelectionOrWordTransform(s => TextManipulations.ConvertIdentifierCase(s, TextManipulations.IdentifierCase.Title));

    [RelayCommand] public void EncodeBase64() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.Base64Encode);
    [RelayCommand] public void DecodeBase64() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.Base64Decode);
    [RelayCommand] public void EncodeUrl() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.UrlEncode);
    [RelayCommand] public void DecodeUrl() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.UrlDecode);
    [RelayCommand] public void EncodeHtml() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.HtmlEncode);
    [RelayCommand] public void DecodeHtml() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.HtmlDecode);
    [RelayCommand] public void EncodeHex() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.HexEncode);
    [RelayCommand] public void DecodeHex() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.HexDecode);
    [RelayCommand] public void FormatJsonText() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.FormatJson);
    [RelayCommand] public void MinifyJsonText() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.MinifyJson);
    [RelayCommand] public void FormatXmlText() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.FormatXml);
    [RelayCommand] public void MinifyXmlText() => ApplySelectionOrDocumentTransform(AgduBugdu.Core.Utilities.TextUtilitiesEngine.MinifyXml);

    private void ApplyLineTransform(Func<IReadOnlyList<string>, List<string>> transform, bool applyToWholeDocIfNoSelection = false)
    {
        if (TextDocument == null || TextDocument.LineCount == 0) return;

        int startLineNum;
        int endLineNum;

        if (SelectedLength > 0)
        {
            int selStart = Math.Clamp(SelectionStart, 0, TextDocument.TextLength);
            int selEnd = Math.Clamp(selStart + SelectedLength, 0, TextDocument.TextLength);
            var startLine = TextDocument.GetLineByOffset(selStart);
            var endLine = TextDocument.GetLineByOffset(selEnd);
            startLineNum = startLine.LineNumber;
            endLineNum = endLine.LineNumber;
            if (endLine.Offset == selEnd && endLineNum > startLineNum)
                endLineNum--;
        }
        else if (applyToWholeDocIfNoSelection || TextDocument.LineCount > 1)
        {
            startLineNum = 1;
            endLineNum = TextDocument.LineCount;
        }
        else
        {
            return;
        }

        var inputLines = new List<string>(endLineNum - startLineNum + 1);
        for (int i = startLineNum; i <= endLineNum; i++)
        {
            var docLine = TextDocument.GetLineByNumber(i);
            inputLines.Add(TextDocument.GetText(docLine.Offset, docLine.Length));
        }

        var outputLines = transform(inputLines);
        string newline = LineEnding == "LF" ? "\n" : "\r\n";
        string replacement = string.Join(newline, outputLines);

        var firstDocLine = TextDocument.GetLineByNumber(startLineNum);
        var lastDocLine = TextDocument.GetLineByNumber(endLineNum);
        int replaceOffset = firstDocLine.Offset;
        int replaceLen = (lastDocLine.Offset + lastDocLine.Length) - replaceOffset;

        TextDocument.BeginUpdate();
        try
        {
            TextDocument.Replace(replaceOffset, replaceLen, replacement);
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();
        RequestSelectText(replaceOffset, replacement.Length);
    }

    private void ApplySelectionOrWordTransform(Func<string, string> transform)
    {
        if (TextDocument == null || TextDocument.TextLength == 0) return;

        int start;
        int length;
        bool wasSelected = SelectedLength > 0;
        if (wasSelected)
        {
            start = Math.Clamp(SelectionStart, 0, TextDocument.TextLength);
            length = Math.Clamp(SelectedLength, 0, TextDocument.TextLength - start);
        }
        else
        {
            var (wordStart, wordLen) = TextManipulations.FindWordBoundaries(TextDocument.Text, CaretOffset);
            if (wordLen <= 0) return;
            start = wordStart;
            length = wordLen;
        }

        string source = TextDocument.GetText(start, length);
        string transformed = transform(source);
        if (transformed == source) return;

        TextDocument.BeginUpdate();
        try
        {
            TextDocument.Replace(start, length, transformed);
        }
        finally
        {
            TextDocument.EndUpdate();
        }

        CheckModified();
        RequestSelectText(wasSelected ? start : start + transformed.Length, wasSelected ? transformed.Length : 0);
    }

    private bool ApplySelectionOrDocumentTransform(Func<string, string> transform)
    {
        if (TextDocument == null || TextDocument.TextLength == 0) return false;

        bool hasSelection = SelectedLength > 0;
        int start = hasSelection ? Math.Clamp(SelectionStart, 0, TextDocument.TextLength) : 0;
        int length = hasSelection ? Math.Clamp(SelectedLength, 0, TextDocument.TextLength - start) : TextDocument.TextLength;

        string source = TextDocument.GetText(start, length);
        try
        {
            string transformed = transform(source);
            if (transformed == source) return true;

            TextDocument.BeginUpdate();
            try
            {
                TextDocument.Replace(start, length, transformed);
            }
            finally
            {
                TextDocument.EndUpdate();
            }

            CheckModified();
            if (hasSelection)
            {
                RequestSelectText(start, transformed.Length);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
