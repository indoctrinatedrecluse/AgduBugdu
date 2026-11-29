using System;
using System.Collections.Generic;

namespace AgduBugdu.Core.Text;

public enum MacroActionType
{
    InsertText,
    Backspace,
    Delete,
    Enter,
    Tab,
    MoveLeft,
    MoveRight,
    MoveUp,
    MoveDown,
    MoveLineStart,
    MoveLineEnd,
    DeleteLine,
    DuplicateLineDown,
    JoinLines,
    ToggleLineComment,
    TransformUppercase,
    TransformLowercase
}

public sealed record MacroStep(MacroActionType Type, string? Text = null);

/// <summary>
/// Records and replays a sequence of editor text entries and structural key actions.
/// </summary>
public sealed class MacroRecorder
{
    private readonly List<MacroStep> _recordingBuffer = new();
    private List<MacroStep> _lastMacro = new();

    public bool IsRecording { get; private set; }
    public bool HasMacro => _lastMacro.Count > 0;
    public IReadOnlyList<MacroStep> LastMacro => _lastMacro;
    public int CurrentStepCount => IsRecording ? _recordingBuffer.Count : _lastMacro.Count;

    public event EventHandler<bool>? RecordingStateChanged;

    public void StartRecording()
    {
        _recordingBuffer.Clear();
        IsRecording = true;
        RecordingStateChanged?.Invoke(this, true);
    }

    public int StopRecording()
    {
        if (!IsRecording)
            return _lastMacro.Count;

        IsRecording = false;
        if (_recordingBuffer.Count > 0)
        {
            _lastMacro = new List<MacroStep>(_recordingBuffer);
        }
        _recordingBuffer.Clear();
        RecordingStateChanged?.Invoke(this, false);
        return _lastMacro.Count;
    }

    public bool ToggleRecording()
    {
        if (IsRecording)
        {
            StopRecording();
            return false;
        }
        else
        {
            StartRecording();
            return true;
        }
    }

    public void RecordText(string text)
    {
        if (!IsRecording || string.IsNullOrEmpty(text))
            return;

        // Merge consecutive pure text entries to keep replay clean and atomic
        if (_recordingBuffer.Count > 0 && _recordingBuffer[^1].Type == MacroActionType.InsertText)
        {
            var prev = _recordingBuffer[^1];
            _recordingBuffer[^1] = new MacroStep(MacroActionType.InsertText, (prev.Text ?? string.Empty) + text);
        }
        else
        {
            _recordingBuffer.Add(new MacroStep(MacroActionType.InsertText, text));
        }
    }

    public void RecordAction(MacroActionType action)
    {
        if (!IsRecording || action == MacroActionType.InsertText)
            return;

        _recordingBuffer.Add(new MacroStep(action));
    }

    public void Clear()
    {
        _recordingBuffer.Clear();
        _lastMacro.Clear();
        if (IsRecording)
        {
            IsRecording = false;
            RecordingStateChanged?.Invoke(this, false);
        }
    }
}
