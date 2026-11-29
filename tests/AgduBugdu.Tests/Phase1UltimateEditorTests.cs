using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AgduBugdu.App.ViewModels.Documents;
using AgduBugdu.App.ViewModels.Tools;
using AgduBugdu.Core.Session;
using AgduBugdu.Core.Text;
using AgduBugdu.Core.Utilities;
using AgduBugdu.Infrastructure.Session;
using AgduBugdu.Infrastructure.Terminal;
using AvaloniaEdit.Document;
using Xunit;

namespace AgduBugdu.Tests;

public class Phase1UltimateEditorTests
{
    [Fact]
    public void HotExit_SwapBufferSaveLoadAndPrune_WorksEndToEnd()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"agdu_hotexit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string sessionFile = Path.Combine(tempDir, "session.json");
            var svc = new SessionService(sessionFile);

            string swap1 = svc.SaveSwapBuffer("doc-alpha", "Unsaved scratchpad line 1\nline 2");
            string swap2 = svc.SaveSwapBuffer("doc-orphan", "Orphaned content");

            Assert.True(File.Exists(swap1));
            Assert.True(File.Exists(swap2));
            Assert.Equal("Unsaved scratchpad line 1\nline 2", svc.LoadSwapBuffer(swap1));

            var session = new WorkspaceSessionData
            {
                ActiveDocumentId = "doc-alpha",
                PrimaryDocuments =
                {
                    new DocumentSessionData
                    {
                        DocumentId = "doc-alpha",
                        FileName = "Untitled-1.txt",
                        IsUntitled = true,
                        IsDirty = true,
                        SwapFilePath = swap1,
                        CaretLine = 2,
                        CaretColumn = 3
                    }
                }
            };
            svc.SaveSession(session);
            svc.PruneOrphanedSwapBuffers(new[] { swap1 });

            Assert.True(File.Exists(swap1));
            Assert.False(File.Exists(swap2));

            var loaded = svc.LoadSession();
            Assert.NotNull(loaded);
            Assert.Single(loaded!.PrimaryDocuments);
            Assert.Equal("doc-alpha", loaded.PrimaryDocuments[0].DocumentId);
            Assert.True(loaded.PrimaryDocuments[0].IsUntitled);
            Assert.Equal("Unsaved scratchpad line 1\nline 2", svc.LoadSwapBuffer(loaded.PrimaryDocuments[0].SwapFilePath!));

            svc.DeleteSwapBuffer(swap1);
            Assert.False(File.Exists(swap1));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EditorDocumentViewModel_RestoreUnsavedContent_MarksDocumentModified()
    {
        var doc = new EditorDocumentViewModel
        {
            FileName = "notes.txt",
            TextDocument = new TextDocument("original line")
        };
        Assert.False(doc.IsModified);

        doc.RestoreUnsavedContent("original line\nunsaved scratch line");
        Assert.True(doc.IsModified);
        Assert.EndsWith("*", doc.Title);
        Assert.Equal("original line\nunsaved scratch line", doc.GetText());
    }

    [Fact]
    public void TextManipulations_LineSortingDedupeRemoveEmptyAndTrim_WorkCorrectly()
    {
        var lines = new List<string> { "10. tenth  ", "2. second", "", "apple", "Apple", "2. second", "   " };

        var numeric = TextManipulations.SortLines(lines, TextManipulations.LineSortMode.NumericAscending);
        Assert.Equal("2. second", numeric[0]);
        Assert.Equal("10. tenth  ", numeric[2]);

        var desc = TextManipulations.SortLines(new[] { "b", "c", "a" }, TextManipulations.LineSortMode.Descending);
        Assert.Equal(new[] { "c", "b", "a" }, desc);

        var deduped = TextManipulations.DeduplicateLines(lines);
        Assert.Equal(6, deduped.Count);

        var nonEmpty = TextManipulations.RemoveEmptyLines(lines);
        Assert.Equal(5, nonEmpty.Count);

        var trimmed = TextManipulations.TrimTrailingWhitespace(new[] { "hello   ", "world\t " });
        Assert.Equal(new[] { "hello", "world" }, trimmed);
    }

    [Theory]
    [InlineData("hello_world_test", TextManipulations.IdentifierCase.Camel, "helloWorldTest")]
    [InlineData("hello_world_test", TextManipulations.IdentifierCase.Pascal, "HelloWorldTest")]
    [InlineData("HelloWorldTest", TextManipulations.IdentifierCase.Snake, "hello_world_test")]
    [InlineData("helloWorldTest", TextManipulations.IdentifierCase.Kebab, "hello-world-test")]
    [InlineData("helloWorldTest", TextManipulations.IdentifierCase.Constant, "HELLO_WORLD_TEST")]
    [InlineData("hello_world_test", TextManipulations.IdentifierCase.Title, "Hello World Test")]
    public void TextManipulations_ConvertIdentifierCase_ConvertsAllFormats(
        string input,
        TextManipulations.IdentifierCase targetCase,
        string expected)
    {
        Assert.Equal(expected, TextManipulations.ConvertIdentifierCase(input, targetCase));
    }

    [Fact]
    public void TextUtilitiesEngine_HtmlHexAndXmlFormatting_RoundTrips()
    {
        string html = "<div class=\"a\">&hello</div>";
        string encodedHtml = TextUtilitiesEngine.HtmlEncode(html);
        Assert.Contains("&lt;div", encodedHtml);
        Assert.Equal(html, TextUtilitiesEngine.HtmlDecode(encodedHtml));

        string raw = "AgduBugdu!";
        string hex = TextUtilitiesEngine.HexEncode(raw);
        Assert.Equal(raw, TextUtilitiesEngine.HexDecode(hex));

        string minifiedXml = "<root><item id=\"1\">val</item></root>";
        string formattedXml = TextUtilitiesEngine.FormatXml(minifiedXml);
        Assert.Contains("\n", formattedXml);
        Assert.Equal(minifiedXml, TextUtilitiesEngine.MinifyXml(formattedXml));
    }

    [Fact]
    public void MacroRecorder_CoalescesTextAndPreservesActionSequence()
    {
        var recorder = new MacroRecorder();
        Assert.False(recorder.IsRecording);

        recorder.StartRecording();
        Assert.True(recorder.IsRecording);

        recorder.RecordText("a");
        recorder.RecordText("b");
        recorder.RecordText("c");
        recorder.RecordAction(MacroActionType.Enter);
        recorder.RecordAction(MacroActionType.Tab);
        recorder.RecordText("x");

        int count = recorder.StopRecording();
        Assert.False(recorder.IsRecording);
        Assert.True(recorder.HasMacro);
        Assert.Equal(4, count);
        Assert.Equal(MacroActionType.InsertText, recorder.LastMacro[0].Type);
        Assert.Equal("abc", recorder.LastMacro[0].Text);
        Assert.Equal(MacroActionType.Enter, recorder.LastMacro[1].Type);
        Assert.Equal(MacroActionType.Tab, recorder.LastMacro[2].Type);
        Assert.Equal("x", recorder.LastMacro[3].Text);
    }

    [Fact]
    public async Task Repl_SendSelectionOrLineToTerminal_DispatchesToSession()
    {
        var doc = new EditorDocumentViewModel
        {
            TextDocument = new TextDocument("echo line1\necho line2\necho line3")
        };
        doc.Line = 2;
        doc.Column = 1;

        string lineText = doc.GetSelectionOrCurrentLine(out bool hadSelection, out int nextLine);
        Assert.False(hadSelection);
        Assert.Equal("echo line2", lineText);
        Assert.Equal(3, nextLine);

        doc.SelectionStart = 0;
        doc.SelectedLength = 10;
        string selText = doc.GetSelectionOrCurrentLine(out hadSelection, out _);
        Assert.True(hadSelection);
        Assert.Equal("echo line1", selText);

        var stubSession = new StubReplTerminalSession();
        var item = new TerminalSessionItem("Test", ShellType.PowerShell, "pwsh", null, Environment.CurrentDirectory, stubSession);
        await item.ExecuteTextAsync("echo one\necho two");

        Assert.Equal(new[] { "echo one", "echo two" }, stubSession.SentLines);
    }

    private sealed class StubReplTerminalSession : ITerminalSession
    {
        public List<string> SentLines { get; } = new();
        public bool IsRunning { get; private set; }
        public bool EchoesInput => false;

        public event EventHandler<string>? OutputReceived;
        public event EventHandler<int>? Exited;

        public void Start(string? workingDirectory = null, string? shellProgram = null, string? arguments = null)
        {
            IsRunning = true;
            OutputReceived?.Invoke(this, string.Empty);
        }

        public Task WriteInputAsync(string input)
        {
            SentLines.Add(input);
            return Task.CompletedTask;
        }

        public Task WriteRawAsync(string raw) => Task.CompletedTask;

        public void Resize(short cols, short rows) { }

        public void Stop()
        {
            IsRunning = false;
            Exited?.Invoke(this, 0);
        }

        public void Dispose() => Stop();
    }
}
