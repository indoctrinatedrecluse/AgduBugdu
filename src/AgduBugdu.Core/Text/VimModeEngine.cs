using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace AgduBugdu.Core.Text;

public enum VimMode
{
    Normal,
    Insert,
    Visual,
    VisualLine,
    Command,
    SearchForward
}

public sealed class VimKeyResult
{
    public bool Handled { get; init; }
    public string? NewText { get; set; }
    public int NewCaretOffset { get; set; }
    public int NewSelectionStart { get; set; }
    public int NewSelectionLength { get; set; }
    public bool RequestUndo { get; set; }
    public bool RequestRedo { get; set; }
    public string? ExecuteExCommand { get; set; }
    public string? StatusMessage { get; set; }
}

/// <summary>
/// Stateful Vim modal editing engine supporting Normal, Insert, Visual, VisualLine,
/// Command (:), Search (/), counts, operators (d/c/y/>/<), text objects (iw/i"/i(/i{...), and dot-repeat.
/// </summary>
public sealed class VimModeEngine
{
    public VimMode Mode { get; private set; } = VimMode.Normal;
    public char PendingOperator { get; private set; }
    public char PendingFindCharKind { get; private set; }
    public char PendingTextObjectScope { get; private set; } // 'i' or 'a'
    public bool PendingG { get; private set; }
    public bool PendingReplace { get; private set; }
    public string CountBuffer { get; private set; } = string.Empty;
    public string CommandBuffer { get; private set; } = string.Empty;
    public int VisualAnchorOffset { get; private set; }
    public string YankRegister { get; private set; } = string.Empty;
    public bool YankIsLinewise { get; private set; }
    public string LastSearchPattern { get; private set; } = string.Empty;

    // Dot-repeat buffer: stores the last normal-mode edit key sequence + any inserted text while in Insert mode
    private readonly List<string> _currentEditRecording = new();
    private List<string> _lastEditSequence = new();
    private bool _isRecordingEdit;
    private bool _isReplayingDot;

    public string ModeBadge => Mode switch
    {
        VimMode.Normal => "NORMAL",
        VimMode.Insert => "INSERT",
        VimMode.Visual => "VISUAL",
        VimMode.VisualLine => "V-LINE",
        VimMode.Command => "COMMAND",
        VimMode.SearchForward => "SEARCH",
        _ => "NORMAL"
    };

    public string StatusPrompt
    {
        get
        {
            if (Mode == VimMode.Command) return $":{CommandBuffer}";
            if (Mode == VimMode.SearchForward) return $"/{CommandBuffer}";
            var pending = $"{CountBuffer}{(PendingG ? "g" : "")}{(PendingOperator != '\0' ? PendingOperator.ToString() : "")}{(PendingTextObjectScope != '\0' ? PendingTextObjectScope.ToString() : "")}{(PendingFindCharKind != '\0' ? PendingFindCharKind.ToString() : "")}{(PendingReplace ? "r" : "")}";
            return string.IsNullOrEmpty(pending) ? $"-- {ModeBadge} --" : $"-- {ModeBadge} --   {pending}";
        }
    }

    public void ResetToNormal()
    {
        Mode = VimMode.Normal;
        ClearPending();
        CommandBuffer = string.Empty;
        _isRecordingEdit = false;
        _currentEditRecording.Clear();
    }

    public void EnterInsertMode()
    {
        Mode = VimMode.Insert;
        ClearPending();
    }

    public void RecordInsertChar(string insertedText)
    {
        if (Mode == VimMode.Insert && _isRecordingEdit && !_isReplayingDot && !string.IsNullOrEmpty(insertedText))
        {
            _currentEditRecording.Add($"TXT:{insertedText}");
        }
    }

    public void RecordInsertBackspace()
    {
        if (Mode == VimMode.Insert && _isRecordingEdit && !_isReplayingDot)
        {
            _currentEditRecording.Add("KEY:Back");
        }
    }

    private void ClearPending()
    {
        PendingOperator = '\0';
        PendingFindCharKind = '\0';
        PendingTextObjectScope = '\0';
        PendingG = false;
        PendingReplace = false;
        CountBuffer = string.Empty;
    }

    private int ConsumeCount()
    {
        if (int.TryParse(CountBuffer, out int c) && c > 0)
        {
            CountBuffer = string.Empty;
            return Math.Min(c, 10000);
        }
        CountBuffer = string.Empty;
        return 1;
    }

    private void BeginEditRecord(string initialToken)
    {
        if (_isReplayingDot) return;
        _currentEditRecording.Clear();
        _currentEditRecording.Add(initialToken);
        _isRecordingEdit = true;
    }

    private void CommitEditRecord()
    {
        if (_isReplayingDot || !_isRecordingEdit) return;
        _isRecordingEdit = false;
        if (_currentEditRecording.Count > 0)
        {
            _lastEditSequence = new List<string>(_currentEditRecording);
        }
        _currentEditRecording.Clear();
    }

    public VimKeyResult ProcessSpecialKey(string keyName, bool ctrl, bool shift, string text, int caretOffset)
    {
        caretOffset = Math.Clamp(caretOffset, 0, text.Length);

        // Escape or Ctrl+[ returns to Normal mode from any mode
        if (keyName == "Escape" || (ctrl && keyName == "OemOpenBrackets"))
        {
            if (Mode == VimMode.Insert && _isRecordingEdit)
            {
                CommitEditRecord();
                caretOffset = Math.Max(0, caretOffset - 1);
            }
            Mode = VimMode.Normal;
            ClearPending();
            CommandBuffer = string.Empty;
            return new VimKeyResult
            {
                Handled = true,
                NewCaretOffset = Math.Clamp(caretOffset, 0, text.Length),
                NewSelectionStart = caretOffset,
                NewSelectionLength = 0
            };
        }

        if (Mode == VimMode.Command || Mode == VimMode.SearchForward)
        {
            return HandleCommandLineSpecialKey(keyName, text, caretOffset);
        }

        if (Mode == VimMode.Insert)
        {
            if (keyName == "Back")
            {
                RecordInsertBackspace();
            }
            return new VimKeyResult { Handled = false, NewCaretOffset = caretOffset };
        }

        // Ctrl+R in Normal mode -> Redo
        if (ctrl && keyName == "R")
        {
            ClearPending();
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset, RequestRedo = true };
        }

        // Handle arrow / Backspace / Return keys in Normal/Visual mode
        switch (keyName)
        {
            case "Left":
                return ProcessChar('h', text, caretOffset);
            case "Right":
                return ProcessChar('l', text, caretOffset);
            case "Up":
                return ProcessChar('k', text, caretOffset);
            case "Down":
                return ProcessChar('j', text, caretOffset);
            case "Home":
                return ProcessChar('0', text, caretOffset);
            case "End":
                return ProcessChar('$', text, caretOffset);
            case "Enter":
            case "Return":
                return ProcessChar('j', text, MoveToFirstNonWhitespace(text, caretOffset));
        }

        return new VimKeyResult { Handled = false, NewCaretOffset = caretOffset };
    }

    private VimKeyResult HandleCommandLineSpecialKey(string keyName, string text, int caretOffset)
    {
        if (keyName == "Back")
        {
            if (CommandBuffer.Length > 0)
            {
                CommandBuffer = CommandBuffer.Substring(0, CommandBuffer.Length - 1);
            }
            else
            {
                Mode = VimMode.Normal;
            }
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        if (keyName == "Enter" || keyName == "Return")
        {
            string cmd = CommandBuffer;
            CommandBuffer = string.Empty;
            var prevMode = Mode;
            Mode = VimMode.Normal;

            if (prevMode == VimMode.SearchForward)
            {
                if (!string.IsNullOrEmpty(cmd))
                    LastSearchPattern = cmd;

                int found = FindNextOccurrence(text, caretOffset + 1, LastSearchPattern, forward: true);
                return new VimKeyResult
                {
                    Handled = true,
                    NewCaretOffset = found >= 0 ? found : caretOffset,
                    StatusMessage = found >= 0 ? $"/{LastSearchPattern}" : $"Pattern not found: {LastSearchPattern}"
                };
            }

            return ExecuteColonCommand(cmd, text, caretOffset);
        }

        return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
    }

    public VimKeyResult ProcessChar(char ch, string text, int caretOffset)
    {
        caretOffset = Math.Clamp(caretOffset, 0, text.Length);

        if (Mode == VimMode.Insert)
        {
            return new VimKeyResult { Handled = false, NewCaretOffset = caretOffset };
        }

        if (Mode == VimMode.Command || Mode == VimMode.SearchForward)
        {
            if (!char.IsControl(ch))
            {
                CommandBuffer += ch;
            }
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        if (_isRecordingEdit && !_isReplayingDot)
        {
            _currentEditRecording.Add($"CHR:{ch}");
        }

        // 1. Pending single-char replace (r{char})
        if (PendingReplace)
        {
            PendingReplace = false;
            int count = ConsumeCount();
            if (caretOffset < text.Length && !char.IsControl(ch))
            {
                int replaceLen = Math.Min(count, text.Length - caretOffset);
                string newText = text.Remove(caretOffset, replaceLen).Insert(caretOffset, new string(ch, replaceLen));
                CommitEditRecord();
                return new VimKeyResult
                {
                    Handled = true,
                    NewText = newText,
                    NewCaretOffset = Math.Min(caretOffset + replaceLen - 1, newText.Length)
                };
            }
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        // 2. Pending character find (f{c}, F{c}, t{c}, T{c})
        if (PendingFindCharKind != '\0')
        {
            char kind = PendingFindCharKind;
            PendingFindCharKind = '\0';
            int count = ConsumeCount();
            int targetOffset = FindCharOnLine(text, caretOffset, ch, kind, count);
            return ApplyMotionOrOperator(text, caretOffset, targetOffset, inclusive: (kind == 'f' || kind == 't'));
        }

        // 3. Pending text object (e.g. iw, a", i()
        if (PendingTextObjectScope != '\0')
        {
            char scope = PendingTextObjectScope;
            PendingTextObjectScope = '\0';
            ConsumeCount();
            return ApplyTextObject(text, caretOffset, scope, ch);
        }

        // 4. Text object prefix after operator or in visual mode
        if ((PendingOperator != '\0' || Mode == VimMode.Visual) && (ch == 'i' || ch == 'a'))
        {
            PendingTextObjectScope = ch;
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        // 5. Numeric count digits ('1'-'9', or '0' if count already started)
        if ((ch >= '1' && ch <= '9') || (ch == '0' && CountBuffer.Length > 0))
        {
            CountBuffer += ch;
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        // 6. Pending 'g' sequence
        if (PendingG)
        {
            PendingG = false;
            if (ch == 'g')
            {
                int targetLine = CountBuffer.Length > 0 ? ConsumeCount() : 1;
                int targetOffset = GetLineStartOffset(text, targetLine);
                return ApplyMotionOrOperator(text, caretOffset, targetOffset, inclusive: false, linewiseOperator: true);
            }
            ClearPending();
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        // 7. Mode switches into Command / Search
        if (ch == ':' && Mode != VimMode.Insert)
        {
            ClearPending();
            Mode = VimMode.Command;
            CommandBuffer = string.Empty;
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        if (ch == '/' && Mode != VimMode.Insert)
        {
            ClearPending();
            Mode = VimMode.SearchForward;
            CommandBuffer = string.Empty;
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        // 8. Double operators: dd, yy, cc, >>, <<
        if (PendingOperator != '\0' && PendingOperator == ch)
        {
            char op = PendingOperator;
            PendingOperator = '\0';
            int count = ConsumeCount();
            return ApplyLinewiseOperator(text, caretOffset, op, count);
        }

        // 9. Single operators awaiting motion
        if (PendingOperator == '\0' && (ch == 'd' || ch == 'c' || ch == 'y' || ch == '>' || ch == '<'))
        {
            if (Mode == VimMode.Visual || Mode == VimMode.VisualLine)
            {
                return ApplyVisualOperator(text, caretOffset, ch);
            }

            if (ch == 'd' || ch == 'c' || ch == '>' || ch == '<')
            {
                BeginEditRecord($"CHR:{ch}");
            }
            PendingOperator = ch;
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        // 10. Visual mode toggles
        if (ch == 'v' && PendingOperator == '\0')
        {
            if (Mode == VimMode.Visual)
            {
                Mode = VimMode.Normal;
                return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset, NewSelectionLength = 0 };
            }
            Mode = VimMode.Visual;
            VisualAnchorOffset = caretOffset;
            return BuildVisualResult(text, caretOffset);
        }

        if (ch == 'V' && PendingOperator == '\0')
        {
            if (Mode == VimMode.VisualLine)
            {
                Mode = VimMode.Normal;
                return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset, NewSelectionLength = 0 };
            }
            Mode = VimMode.VisualLine;
            VisualAnchorOffset = caretOffset;
            return BuildVisualResult(text, caretOffset);
        }

        // 11. Dot repeat (.)
        if (ch == '.' && Mode == VimMode.Normal && PendingOperator == '\0')
        {
            return ReplayDotRepeat(text, caretOffset);
        }

        // 12. Dispatch core motions & actions
        return DispatchCharCommand(ch, text, caretOffset);
    }

    private VimKeyResult DispatchCharCommand(char ch, string text, int caretOffset)
    {
        int count = ConsumeCount();

        switch (ch)
        {
            // Basic Motions
            case 'h':
                return ApplyMotionOrOperator(text, caretOffset, Math.Max(0, MoveLeftOnLine(text, caretOffset, count)), inclusive: false);
            case 'l':
                return ApplyMotionOrOperator(text, caretOffset, MoveRightOnLine(text, caretOffset, count), inclusive: true);
            case 'j':
                return ApplyMotionOrOperator(text, caretOffset, MoveVertical(text, caretOffset, count), inclusive: true, linewiseOperator: true);
            case 'k':
                return ApplyMotionOrOperator(text, caretOffset, MoveVertical(text, caretOffset, -count), inclusive: true, linewiseOperator: true);
            case 'w':
                return ApplyMotionOrOperator(text, caretOffset, MoveWordForward(text, caretOffset, count, bigWord: false), inclusive: false);
            case 'W':
                return ApplyMotionOrOperator(text, caretOffset, MoveWordForward(text, caretOffset, count, bigWord: true), inclusive: false);
            case 'b':
                return ApplyMotionOrOperator(text, caretOffset, MoveWordBackward(text, caretOffset, count, bigWord: false), inclusive: false);
            case 'B':
                return ApplyMotionOrOperator(text, caretOffset, MoveWordBackward(text, caretOffset, count, bigWord: true), inclusive: false);
            case 'e':
                return ApplyMotionOrOperator(text, caretOffset, MoveWordEnd(text, caretOffset, count), inclusive: true);
            case '0':
                return ApplyMotionOrOperator(text, caretOffset, GetCurrentLineStart(text, caretOffset), inclusive: false);
            case '^':
                return ApplyMotionOrOperator(text, caretOffset, MoveToFirstNonWhitespace(text, caretOffset), inclusive: false);
            case '$':
                return ApplyMotionOrOperator(text, caretOffset, GetCurrentLineEnd(text, caretOffset), inclusive: true);
            case 'G':
                {
                    int targetOffset = CountBuffer.Length == 0 && count == 1
                        ? GetLineStartOffset(text, int.MaxValue)
                        : GetLineStartOffset(text, count);
                    return ApplyMotionOrOperator(text, caretOffset, targetOffset, inclusive: true, linewiseOperator: true);
                }
            case 'g':
                PendingG = true;
                return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
            case '%':
                {
                    int? match = BracketMatcher.FindMatchingBracket(text, caretOffset);
                    return ApplyMotionOrOperator(text, caretOffset, match ?? caretOffset, inclusive: true);
                }
            case '{':
                return ApplyMotionOrOperator(text, caretOffset, MoveParagraph(text, caretOffset, -count), inclusive: false);
            case '}':
                return ApplyMotionOrOperator(text, caretOffset, MoveParagraph(text, caretOffset, count), inclusive: false);
            case 'f':
            case 'F':
            case 't':
            case 'T':
                PendingFindCharKind = ch;
                return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };

            // Search navigation
            case 'n':
            case 'N':
                {
                    if (string.IsNullOrEmpty(LastSearchPattern))
                        return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
                    int found = FindNextOccurrence(text, ch == 'n' ? caretOffset + 1 : caretOffset - 1, LastSearchPattern, forward: ch == 'n');
                    return ApplyMotionOrOperator(text, caretOffset, found >= 0 ? found : caretOffset, inclusive: false);
                }

            // Insert entries
            case 'i':
                BeginEditRecord("CHR:i");
                Mode = VimMode.Insert;
                return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
            case 'I':
                BeginEditRecord("CHR:I");
                Mode = VimMode.Insert;
                return new VimKeyResult { Handled = true, NewCaretOffset = MoveToFirstNonWhitespace(text, caretOffset) };
            case 'a':
                {
                    BeginEditRecord("CHR:a");
                    Mode = VimMode.Insert;
                    int lineEnd = GetCurrentLineEnd(text, caretOffset);
                    int next = caretOffset < lineEnd ? caretOffset + 1 : caretOffset;
                    return new VimKeyResult { Handled = true, NewCaretOffset = next };
                }
            case 'A':
                BeginEditRecord("CHR:A");
                Mode = VimMode.Insert;
                return new VimKeyResult { Handled = true, NewCaretOffset = GetCurrentLineEnd(text, caretOffset) };
            case 'o':
                {
                    BeginEditRecord("CHR:o");
                    Mode = VimMode.Insert;
                    int lineEnd = GetCurrentLineEnd(text, caretOffset);
                    string indent = GetLineIndentation(text, caretOffset);
                    string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                    string inserted = nl + indent;
                    string newText = text.Insert(lineEnd, inserted);
                    return new VimKeyResult { Handled = true, NewText = newText, NewCaretOffset = lineEnd + inserted.Length };
                }
            case 'O':
                {
                    BeginEditRecord("CHR:O");
                    Mode = VimMode.Insert;
                    int lineStart = GetCurrentLineStart(text, caretOffset);
                    string indent = GetLineIndentation(text, caretOffset);
                    string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                    string inserted = indent + nl;
                    string newText = text.Insert(lineStart, inserted);
                    return new VimKeyResult { Handled = true, NewText = newText, NewCaretOffset = lineStart + indent.Length };
                }

            // Immediate normal-mode edits
            case 'x':
                {
                    if (Mode == VimMode.Visual || Mode == VimMode.VisualLine)
                        return ApplyVisualOperator(text, caretOffset, 'd');

                    BeginEditRecord("CHR:x");
                    int lineEnd = GetCurrentLineEnd(text, caretOffset);
                    int delLen = Math.Min(count, Math.Max(0, lineEnd - caretOffset));
                    if (delLen <= 0)
                    {
                        CommitEditRecord();
                        return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
                    }
                    YankRegister = text.Substring(caretOffset, delLen);
                    YankIsLinewise = false;
                    string newText = text.Remove(caretOffset, delLen);
                    CommitEditRecord();
                    return new VimKeyResult
                    {
                        Handled = true,
                        NewText = newText,
                        NewCaretOffset = Math.Clamp(caretOffset, 0, Math.Max(0, newText.Length - 1))
                    };
                }
            case 'X':
                {
                    BeginEditRecord("CHR:X");
                    int lineStart = GetCurrentLineStart(text, caretOffset);
                    int delLen = Math.Min(count, caretOffset - lineStart);
                    if (delLen <= 0)
                    {
                        CommitEditRecord();
                        return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
                    }
                    int start = caretOffset - delLen;
                    YankRegister = text.Substring(start, delLen);
                    YankIsLinewise = false;
                    string newText = text.Remove(start, delLen);
                    CommitEditRecord();
                    return new VimKeyResult { Handled = true, NewText = newText, NewCaretOffset = start };
                }
            case 'r':
                BeginEditRecord("CHR:r");
                PendingReplace = true;
                return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
            case 's':
                {
                    BeginEditRecord("CHR:s");
                    int lineEnd = GetCurrentLineEnd(text, caretOffset);
                    int delLen = Math.Min(count, Math.Max(0, lineEnd - caretOffset));
                    string newText = delLen > 0 ? text.Remove(caretOffset, delLen) : text;
                    Mode = VimMode.Insert;
                    return new VimKeyResult { Handled = true, NewText = delLen > 0 ? newText : null, NewCaretOffset = caretOffset };
                }
            case 'S':
                return ApplyLinewiseOperator(text, caretOffset, 'c', count);
            case 'D':
                {
                    BeginEditRecord("CHR:D");
                    int lineEnd = GetCurrentLineEnd(text, caretOffset);
                    int len = Math.Max(0, lineEnd - caretOffset);
                    if (len == 0) { CommitEditRecord(); return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset }; }
                    YankRegister = text.Substring(caretOffset, len);
                    YankIsLinewise = false;
                    string newText = text.Remove(caretOffset, len);
                    CommitEditRecord();
                    return new VimKeyResult { Handled = true, NewText = newText, NewCaretOffset = Math.Max(0, caretOffset - 1) };
                }
            case 'C':
                {
                    BeginEditRecord("CHR:C");
                    int lineEnd = GetCurrentLineEnd(text, caretOffset);
                    int len = Math.Max(0, lineEnd - caretOffset);
                    YankRegister = len > 0 ? text.Substring(caretOffset, len) : string.Empty;
                    YankIsLinewise = false;
                    string newText = len > 0 ? text.Remove(caretOffset, len) : text;
                    Mode = VimMode.Insert;
                    return new VimKeyResult { Handled = true, NewText = len > 0 ? newText : null, NewCaretOffset = caretOffset };
                }
            case 'Y':
                return ApplyLinewiseOperator(text, caretOffset, 'y', count);
            case 'p':
            case 'P':
                {
                    if (string.IsNullOrEmpty(YankRegister))
                        return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };

                    BeginEditRecord($"CHR:{ch}");
                    string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                    string newText;
                    int newCaret;

                    if (YankIsLinewise)
                    {
                        string payload = YankRegister.TrimEnd('\r', '\n');
                        if (ch == 'p')
                        {
                            int lineEnd = GetCurrentLineEnd(text, caretOffset);
                            string ins = nl + payload;
                            newText = text.Insert(lineEnd, ins);
                            newCaret = lineEnd + nl.Length;
                        }
                        else
                        {
                            int lineStart = GetCurrentLineStart(text, caretOffset);
                            string ins = payload + nl;
                            newText = text.Insert(lineStart, ins);
                            newCaret = lineStart;
                        }
                    }
                    else
                    {
                        int insertAt = ch == 'p' ? Math.Min(text.Length, GetCurrentLineEnd(text, caretOffset) > caretOffset ? caretOffset + 1 : caretOffset) : caretOffset;
                        newText = text.Insert(insertAt, YankRegister);
                        newCaret = Math.Max(0, insertAt + YankRegister.Length - 1);
                    }

                    CommitEditRecord();
                    return new VimKeyResult { Handled = true, NewText = newText, NewCaretOffset = newCaret };
                }
            case '~':
                {
                    BeginEditRecord("CHR:~");
                    if (caretOffset < text.Length)
                    {
                        char current = text[caretOffset];
                        if (char.IsLetter(current))
                        {
                            char flipped = char.IsUpper(current) ? char.ToLowerInvariant(current) : char.ToUpperInvariant(current);
                            string newText = text.Remove(caretOffset, 1).Insert(caretOffset, flipped.ToString());
                            CommitEditRecord();
                            return new VimKeyResult
                            {
                                Handled = true,
                                NewText = newText,
                                NewCaretOffset = Math.Min(text.Length - 1, caretOffset + 1)
                            };
                        }
                    }
                    CommitEditRecord();
                    return new VimKeyResult { Handled = true, NewCaretOffset = Math.Min(Math.Max(0, text.Length - 1), caretOffset + 1) };
                }
            case 'J':
                {
                    BeginEditRecord("CHR:J");
                    int lineStart = GetCurrentLineStart(text, caretOffset);
                    int lineEnd = GetCurrentLineEnd(text, caretOffset);
                    if (lineEnd >= text.Length)
                    {
                        CommitEditRecord();
                        return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
                    }
                    int nextStart = lineEnd + (lineEnd + 1 < text.Length && text[lineEnd] == '\r' && text[lineEnd + 1] == '\n' ? 2 : 1);
                    int nextEnd = GetCurrentLineEnd(text, nextStart);
                    string l1 = text.Substring(lineStart, lineEnd - lineStart);
                    string l2 = text.Substring(nextStart, nextEnd - nextStart);
                    string joined = TextManipulations.JoinTwoLines(l1, l2);
                    string newText = text.Remove(lineStart, nextEnd - lineStart).Insert(lineStart, joined);
                    CommitEditRecord();
                    return new VimKeyResult { Handled = true, NewText = newText, NewCaretOffset = lineStart + l1.TrimEnd().Length };
                }
            case 'u':
                ClearPending();
                return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset, RequestUndo = true };
        }

        ClearPending();
        return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
    }

    private VimKeyResult ApplyMotionOrOperator(string text, int fromOffset, int targetOffset, bool inclusive, bool linewiseOperator = false)
    {
        targetOffset = Math.Clamp(targetOffset, 0, text.Length);

        if (Mode == VimMode.Visual || Mode == VimMode.VisualLine)
        {
            return BuildVisualResult(text, targetOffset);
        }

        if (PendingOperator == '\0')
        {
            return new VimKeyResult { Handled = true, NewCaretOffset = targetOffset };
        }

        char op = PendingOperator;
        PendingOperator = '\0';

        int start = Math.Min(fromOffset, targetOffset);
        int end = Math.Max(fromOffset, targetOffset);

        if (linewiseOperator)
        {
            start = GetCurrentLineStart(text, start);
            int lineEnd = GetCurrentLineEnd(text, end);
            end = lineEnd + (lineEnd < text.Length ? (lineEnd + 1 < text.Length && text[lineEnd] == '\r' ? 2 : 1) : 0);
            YankIsLinewise = true;
        }
        else
        {
            if (inclusive && end < text.Length && text[end] != '\n' && text[end] != '\r')
                end++;
            YankIsLinewise = false;
        }

        int len = Math.Max(0, end - start);
        if (len == 0)
        {
            CommitEditRecord();
            return new VimKeyResult { Handled = true, NewCaretOffset = fromOffset };
        }

        return ExecuteRangeOperator(text, start, len, op, YankIsLinewise);
    }

    private VimKeyResult ApplyLinewiseOperator(string text, int caretOffset, char op, int count)
    {
        int start = GetCurrentLineStart(text, caretOffset);
        int curEnd = caretOffset;
        for (int i = 1; i < count; i++)
        {
            int nextLineStart = GetCurrentLineEnd(text, curEnd);
            if (nextLineStart < text.Length)
            {
                curEnd = nextLineStart + (nextLineStart + 1 < text.Length && text[nextLineStart] == '\r' ? 2 : 1);
            }
        }

        int lineEnd = GetCurrentLineEnd(text, curEnd);
        int endWithNewline = lineEnd;
        if (lineEnd < text.Length)
        {
            endWithNewline += (lineEnd + 1 < text.Length && text[lineEnd] == '\r' && text[lineEnd + 1] == '\n') ? 2 : 1;
        }

        if (op == '>' || op == '<')
        {
            return ApplyIndentOperator(text, start, lineEnd, indent: op == '>');
        }

        if (op == 'c')
        {
            // cc clears line content while keeping newline
            int contentLen = lineEnd - start;
            YankRegister = text.Substring(start, contentLen);
            YankIsLinewise = true;
            string indent = GetLineIndentation(text, start);
            string newText = text.Remove(start, contentLen).Insert(start, indent);
            Mode = VimMode.Insert;
            return new VimKeyResult { Handled = true, NewText = newText, NewCaretOffset = start + indent.Length };
        }

        int len = endWithNewline - start;
        return ExecuteRangeOperator(text, start, len, op, linewise: true);
    }

    private VimKeyResult ApplyVisualOperator(string text, int caretOffset, char op)
    {
        int start = Math.Min(VisualAnchorOffset, caretOffset);
        int end = Math.Max(VisualAnchorOffset, caretOffset);

        if (Mode == VimMode.VisualLine)
        {
            start = GetCurrentLineStart(text, start);
            int lEnd = GetCurrentLineEnd(text, end);
            end = lEnd < text.Length ? lEnd + (lEnd + 1 < text.Length && text[lEnd] == '\r' ? 2 : 1) : lEnd;
        }
        else
        {
            if (end < text.Length) end++;
        }

        bool linewise = Mode == VimMode.VisualLine;
        Mode = VimMode.Normal;

        if (op == '>' || op == '<')
            return ApplyIndentOperator(text, start, Math.Min(text.Length, end), op == '>');

        return ExecuteRangeOperator(text, start, Math.Max(0, end - start), op, linewise);
    }

    private VimKeyResult ApplyTextObject(string text, int caretOffset, char scope, char obj)
    {
        int start = -1;
        int length = 0;

        if (obj == 'w')
        {
            var (wStart, wLen) = TextManipulations.FindWordBoundaries(text, caretOffset);
            start = wStart;
            length = wLen;
            if (scope == 'a' && start + length < text.Length && text[start + length] == ' ')
                length++;
        }
        else if (obj == '"' || obj == '\'')
        {
            (start, length) = FindDelimitedRange(text, caretOffset, obj, obj, includeDelimiters: scope == 'a');
        }
        else if (obj == '(' || obj == ')' || obj == 'b')
        {
            (start, length) = FindBalancedRange(text, caretOffset, '(', ')', includeDelimiters: scope == 'a');
        }
        else if (obj == '{' || obj == '}' || obj == 'B')
        {
            (start, length) = FindBalancedRange(text, caretOffset, '{', '}', includeDelimiters: scope == 'a');
        }
        else if (obj == '[' || obj == ']')
        {
            (start, length) = FindBalancedRange(text, caretOffset, '[', ']', includeDelimiters: scope == 'a');
        }
        else if (obj == 'p')
        {
            start = MoveParagraph(text, caretOffset, -1);
            int end = MoveParagraph(text, caretOffset, 1);
            length = Math.Max(0, end - start);
        }

        char op = PendingOperator;
        PendingOperator = '\0';

        if (start < 0 || length <= 0)
        {
            CommitEditRecord();
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };
        }

        if (Mode == VimMode.Visual || Mode == VimMode.VisualLine)
        {
            VisualAnchorOffset = start;
            return BuildVisualResult(text, Math.Max(start, start + length - 1));
        }

        if (op == '\0')
        {
            return new VimKeyResult { Handled = true, NewCaretOffset = start };
        }

        return ExecuteRangeOperator(text, start, length, op, linewise: false);
    }

    private VimKeyResult ExecuteRangeOperator(string text, int start, int len, char op, bool linewise)
    {
        start = Math.Clamp(start, 0, text.Length);
        len = Math.Clamp(len, 0, text.Length - start);
        YankRegister = text.Substring(start, len);
        YankIsLinewise = linewise;

        if (op == 'y')
        {
            return new VimKeyResult
            {
                Handled = true,
                NewCaretOffset = start,
                NewSelectionStart = start,
                NewSelectionLength = 0,
                StatusMessage = $"Yanked {len} char(s)"
            };
        }

        string newText = text.Remove(start, len);

        if (op == 'c')
        {
            Mode = VimMode.Insert;
            return new VimKeyResult
            {
                Handled = true,
                NewText = newText,
                NewCaretOffset = start,
                NewSelectionStart = start,
                NewSelectionLength = 0
            };
        }

        // 'd'
        CommitEditRecord();
        return new VimKeyResult
        {
            Handled = true,
            NewText = newText,
            NewCaretOffset = Math.Clamp(start, 0, Math.Max(0, newText.Length - 1)),
            NewSelectionStart = start,
            NewSelectionLength = 0
        };
    }

    private VimKeyResult ApplyIndentOperator(string text, int start, int end, bool indent)
    {
        int firstLineStart = GetCurrentLineStart(text, start);
        int lastLineEnd = GetCurrentLineEnd(text, end);
        string block = text.Substring(firstLineStart, lastLineEnd - firstLineStart);
        bool usesCrlf = block.Contains("\r\n", StringComparison.Ordinal);
        string nl = usesCrlf ? "\r\n" : "\n";
        var lines = block.Replace("\r\n", "\n").Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            if (indent)
            {
                lines[i] = "    " + lines[i];
            }
            else
            {
                int remove = 0;
                while (remove < 4 && remove < lines[i].Length && lines[i][remove] == ' ')
                    remove++;
                if (remove == 0 && lines[i].StartsWith('\t'))
                    remove = 1;
                lines[i] = lines[i].Substring(remove);
            }
        }

        string replaced = string.Join(nl, lines);
        string newText = text.Remove(firstLineStart, lastLineEnd - firstLineStart).Insert(firstLineStart, replaced);
        CommitEditRecord();
        return new VimKeyResult { Handled = true, NewText = newText, NewCaretOffset = firstLineStart };
    }

    private VimKeyResult BuildVisualResult(string text, int caretOffset)
    {
        int start = Math.Min(VisualAnchorOffset, caretOffset);
        int end = Math.Max(VisualAnchorOffset, caretOffset);

        if (Mode == VimMode.VisualLine)
        {
            start = GetCurrentLineStart(text, start);
            end = GetCurrentLineEnd(text, end);
        }
        else if (end < text.Length)
        {
            end++;
        }

        return new VimKeyResult
        {
            Handled = true,
            NewCaretOffset = caretOffset,
            NewSelectionStart = start,
            NewSelectionLength = Math.Max(0, end - start)
        };
    }

    private VimKeyResult ReplayDotRepeat(string text, int caretOffset)
    {
        if (_lastEditSequence.Count == 0)
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };

        _isReplayingDot = true;
        string workingText = text;
        int workingCaret = caretOffset;
        bool modified = false;

        try
        {
            foreach (var token in _lastEditSequence)
            {
                if (token.StartsWith("CHR:", StringComparison.Ordinal))
                {
                    char ch = token[4];
                    var res = ProcessChar(ch, workingText, workingCaret);
                    if (res.NewText != null)
                    {
                        workingText = res.NewText;
                        modified = true;
                    }
                    workingCaret = res.NewCaretOffset;
                }
                else if (token.StartsWith("TXT:", StringComparison.Ordinal))
                {
                    string ins = token.Substring(4);
                    workingText = workingText.Insert(workingCaret, ins);
                    workingCaret += ins.Length;
                    modified = true;
                }
                else if (token == "KEY:Back" && workingCaret > 0)
                {
                    workingText = workingText.Remove(workingCaret - 1, 1);
                    workingCaret--;
                    modified = true;
                }
            }
        }
        finally
        {
            Mode = VimMode.Normal;
            ClearPending();
            _isReplayingDot = false;
        }

        return new VimKeyResult
        {
            Handled = true,
            NewText = modified ? workingText : null,
            NewCaretOffset = Math.Clamp(workingCaret, 0, Math.Max(0, workingText.Length - 1))
        };
    }

    private VimKeyResult ExecuteColonCommand(string cmd, string text, int caretOffset)
    {
        string trimmed = cmd.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset };

        // :{number} jumps to line
        if (int.TryParse(trimmed, out int lineNumber) && lineNumber > 0)
        {
            int target = GetLineStartOffset(text, lineNumber);
            return new VimKeyResult { Handled = true, NewCaretOffset = target, StatusMessage = $"Line {lineNumber}" };
        }

        // :%s/pattern/replacement/g
        if (trimmed.StartsWith("%s/", StringComparison.Ordinal))
        {
            var parts = trimmed.Split('/');
            if (parts.Length >= 3)
            {
                string pattern = parts[1];
                string replacement = parts[2];
                bool global = parts.Length >= 4 && parts[3].Contains('g');
                try
                {
                    var rx = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
                    string newText = global
                        ? rx.Replace(text, replacement)
                        : rx.Replace(text, replacement, 1);
                    return new VimKeyResult
                    {
                        Handled = true,
                        NewText = newText != text ? newText : null,
                        NewCaretOffset = Math.Clamp(caretOffset, 0, newText.Length),
                        StatusMessage = newText != text ? "Substitution applied" : "Pattern not found"
                    };
                }
                catch (Exception ex)
                {
                    return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset, StatusMessage = $"Regex error: {ex.Message}" };
                }
            }
        }

        if (trimmed == "noh" || trimmed == "nohlsearch")
        {
            LastSearchPattern = string.Empty;
            return new VimKeyResult { Handled = true, NewCaretOffset = caretOffset, StatusMessage = "Search cleared" };
        }

        // Delegate file/tab actions (:w, :q, :wq, :x, :q!)
        return new VimKeyResult
        {
            Handled = true,
            NewCaretOffset = caretOffset,
            ExecuteExCommand = trimmed
        };
    }

    // --- Pure Offset Helpers ---

    private static int GetCurrentLineStart(string text, int offset)
    {
        if (offset <= 0 || text.Length == 0) return 0;
        int idx = Math.Min(offset - 1, text.Length - 1);
        int nl = text.LastIndexOf('\n', idx);
        return nl < 0 ? 0 : nl + 1;
    }

    private static int GetCurrentLineEnd(string text, int offset)
    {
        if (offset >= text.Length) return text.Length;
        int nl = text.IndexOf('\n', offset);
        if (nl < 0) return text.Length;
        return (nl > 0 && text[nl - 1] == '\r') ? nl - 1 : nl;
    }

    private static int MoveLeftOnLine(string text, int offset, int count)
    {
        int start = GetCurrentLineStart(text, offset);
        return Math.Max(start, offset - count);
    }

    private static int MoveRightOnLine(string text, int offset, int count)
    {
        int end = GetCurrentLineEnd(text, offset);
        return Math.Min(end, offset + count);
    }

    private static int MoveToFirstNonWhitespace(string text, int offset)
    {
        int start = GetCurrentLineStart(text, offset);
        int end = GetCurrentLineEnd(text, offset);
        int pos = start;
        while (pos < end && char.IsWhiteSpace(text[pos]))
            pos++;
        return pos;
    }

    private static string GetLineIndentation(string text, int offset)
    {
        int start = GetCurrentLineStart(text, offset);
        int end = GetCurrentLineEnd(text, offset);
        int pos = start;
        while (pos < end && (text[pos] == ' ' || text[pos] == '\t'))
            pos++;
        return text.Substring(start, pos - start);
    }

    private static int MoveVertical(string text, int offset, int deltaLines)
    {
        int curStart = GetCurrentLineStart(text, offset);
        int col = offset - curStart;
        int pos = curStart;

        if (deltaLines > 0)
        {
            for (int i = 0; i < deltaLines; i++)
            {
                int end = GetCurrentLineEnd(text, pos);
                if (end >= text.Length) break;
                pos = end + (end + 1 < text.Length && text[end] == '\r' ? 2 : 1);
            }
        }
        else
        {
            for (int i = 0; i < -deltaLines; i++)
            {
                if (pos <= 0) break;
                int prevNewline = pos - 1;
                if (prevNewline > 0 && text[prevNewline] == '\n' && text[prevNewline - 1] == '\r')
                    prevNewline--;
                pos = GetCurrentLineStart(text, prevNewline);
            }
        }

        int targetEnd = GetCurrentLineEnd(text, pos);
        return Math.Min(pos + col, targetEnd);
    }

    private static int GetLineStartOffset(string text, int oneBasedLine)
    {
        if (oneBasedLine <= 1) return 0;
        int line = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                if (line == oneBasedLine)
                    return i + 1;
            }
        }
        return GetCurrentLineStart(text, text.Length);
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int MoveWordForward(string text, int offset, int count, bool bigWord)
    {
        int pos = offset;
        for (int step = 0; step < count && pos < text.Length; step++)
        {
            if (bigWord)
            {
                while (pos < text.Length && !char.IsWhiteSpace(text[pos])) pos++;
                while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
            }
            else
            {
                if (IsWordChar(text[pos]))
                {
                    while (pos < text.Length && IsWordChar(text[pos])) pos++;
                }
                else if (!char.IsWhiteSpace(text[pos]))
                {
                    while (pos < text.Length && !IsWordChar(text[pos]) && !char.IsWhiteSpace(text[pos])) pos++;
                }
                while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
            }
        }
        return Math.Clamp(pos, 0, Math.Max(0, text.Length));
    }

    private static int MoveWordBackward(string text, int offset, int count, bool bigWord)
    {
        int pos = offset;
        for (int step = 0; step < count && pos > 0; step++)
        {
            pos--;
            while (pos > 0 && char.IsWhiteSpace(text[pos])) pos--;
            if (bigWord)
            {
                while (pos > 0 && !char.IsWhiteSpace(text[pos - 1])) pos--;
            }
            else
            {
                if (IsWordChar(text[pos]))
                {
                    while (pos > 0 && IsWordChar(text[pos - 1])) pos--;
                }
                else if (!char.IsWhiteSpace(text[pos]))
                {
                    while (pos > 0 && !IsWordChar(text[pos - 1]) && !char.IsWhiteSpace(text[pos - 1])) pos--;
                }
            }
        }
        return Math.Max(0, pos);
    }

    private static int MoveWordEnd(string text, int offset, int count)
    {
        int pos = offset;
        for (int step = 0; step < count && pos + 1 < text.Length; step++)
        {
            pos++;
            while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
            if (pos >= text.Length) break;
            if (IsWordChar(text[pos]))
            {
                while (pos + 1 < text.Length && IsWordChar(text[pos + 1])) pos++;
            }
            else
            {
                while (pos + 1 < text.Length && !IsWordChar(text[pos + 1]) && !char.IsWhiteSpace(text[pos + 1])) pos++;
            }
        }
        return Math.Clamp(pos, 0, Math.Max(0, text.Length - 1));
    }

    private static int FindCharOnLine(string text, int offset, char target, char kind, int count)
    {
        int lineStart = GetCurrentLineStart(text, offset);
        int lineEnd = GetCurrentLineEnd(text, offset);
        bool forward = kind == 'f' || kind == 't';
        bool till = kind == 't' || kind == 'T';

        int found = -1;
        int hits = 0;
        if (forward)
        {
            for (int i = offset + 1; i < lineEnd; i++)
            {
                if (text[i] == target && ++hits == count)
                {
                    found = till ? i - 1 : i;
                    break;
                }
            }
        }
        else
        {
            for (int i = offset - 1; i >= lineStart; i--)
            {
                if (text[i] == target && ++hits == count)
                {
                    found = till ? i + 1 : i;
                    break;
                }
            }
        }
        return found >= 0 ? found : offset;
    }

    private static int MoveParagraph(string text, int offset, int direction)
    {
        if (direction > 0)
        {
            int idx = text.IndexOf("\n\n", offset, StringComparison.Ordinal);
            if (idx < 0) idx = text.IndexOf("\r\n\r\n", offset, StringComparison.Ordinal);
            return idx >= 0 ? idx + 1 : text.Length;
        }
        else
        {
            if (offset <= 0) return 0;
            int idx = text.LastIndexOf("\n\n", Math.Max(0, offset - 1), StringComparison.Ordinal);
            return idx >= 0 ? idx + 2 : 0;
        }
    }

    private static int FindNextOccurrence(string text, int startOffset, string pattern, bool forward)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(text)) return -1;
        if (forward)
        {
            int clamped = Math.Clamp(startOffset, 0, text.Length);
            int idx = text.IndexOf(pattern, clamped, StringComparison.OrdinalIgnoreCase);
            return idx >= 0 ? idx : text.IndexOf(pattern, 0, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            int clamped = Math.Clamp(startOffset, 0, Math.Max(0, text.Length - 1));
            int idx = text.LastIndexOf(pattern, clamped, StringComparison.OrdinalIgnoreCase);
            return idx >= 0 ? idx : text.LastIndexOf(pattern, text.Length - 1, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static (int Start, int Length) FindDelimitedRange(string text, int offset, char open, char close, bool includeDelimiters)
    {
        int lineStart = GetCurrentLineStart(text, offset);
        int lineEnd = GetCurrentLineEnd(text, offset);
        int left = -1;
        for (int i = offset; i >= lineStart; i--)
        {
            if (text[i] == open) { left = i; break; }
        }
        if (left < 0) return (-1, 0);

        int right = -1;
        for (int i = Math.Max(left + 1, offset); i < lineEnd; i++)
        {
            if (text[i] == close) { right = i; break; }
        }
        if (right < 0) return (-1, 0);

        return includeDelimiters ? (left, right - left + 1) : (left + 1, right - left - 1);
    }

    private static (int Start, int Length) FindBalancedRange(string text, int offset, char open, char close, bool includeDelimiters)
    {
        int depth = 0;
        int left = -1;
        for (int i = offset; i >= 0; i--)
        {
            if (text[i] == close && i != offset) depth++;
            else if (text[i] == open)
            {
                if (depth == 0) { left = i; break; }
                depth--;
            }
        }
        if (left < 0) return (-1, 0);

        depth = 0;
        int right = -1;
        for (int i = left + 1; i < text.Length; i++)
        {
            if (text[i] == open) depth++;
            else if (text[i] == close)
            {
                if (depth == 0) { right = i; break; }
                depth--;
            }
        }
        if (right < 0) return (-1, 0);

        return includeDelimiters ? (left, right - left + 1) : (left + 1, right - left - 1);
    }
}
