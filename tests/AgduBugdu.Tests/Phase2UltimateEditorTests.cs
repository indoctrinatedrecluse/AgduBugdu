using AgduBugdu.App.ViewModels.Documents;
using AgduBugdu.Core.Text;
using Xunit;

namespace AgduBugdu.Tests;

public class Phase2UltimateEditorTests
{
    [Fact]
    public void TextDiffEngine_ComputesSideBySideAndUnifiedDiffAccurately()
    {
        string left = "line1\nline2\nline3\nline4";
        string right = "line1\nline2-edited\nline3\nline4\nline5";

        var diff = TextDiffEngine.ComputeDiff("left.txt", "right.txt", left, right);

        Assert.False(diff.AreIdentical);
        Assert.Equal(1, diff.ModificationsCount);
        Assert.Equal(1, diff.AdditionsCount);
        Assert.Equal(0, diff.DeletionsCount);
        Assert.Contains("--- left.txt", diff.UnifiedDiffText);
        Assert.Contains("+++ right.txt", diff.UnifiedDiffText);
        Assert.Contains("- line2", diff.UnifiedDiffText);
        Assert.Contains("+ line2-edited", diff.UnifiedDiffText);
        Assert.Contains("+ line5", diff.UnifiedDiffText);
    }

    [Fact]
    public void MergeConflictParser_ParsesAndResolvesDiff3Conflicts()
    {
        string conflicted =
            "header\n" +
            "<<<<<<< HEAD\n" +
            "int x = 10;\n" +
            "||||||| base\n" +
            "int x = 0;\n" +
            "=======\n" +
            "int x = 20;\n" +
            ">>>>>>> feature\n" +
            "footer";

        Assert.True(TextDiffEngine.HasMergeConflicts(conflicted));
        var blocks = TextDiffEngine.ParseConflicts(conflicted);
        Assert.Single(blocks);
        Assert.Equal("HEAD", blocks[0].CurrentLabel);
        Assert.Equal("feature", blocks[0].IncomingLabel);
        Assert.True(blocks[0].HasBase);
        Assert.Equal("int x = 0;", blocks[0].BaseContent);

        string resolvedOurs = TextDiffEngine.ResolveConflict(conflicted, 0, ConflictResolutionChoice.CurrentOurs);
        Assert.Equal("header\nint x = 10;\nfooter", resolvedOurs);

        string resolvedTheirs = TextDiffEngine.ResolveConflict(conflicted, 0, ConflictResolutionChoice.IncomingTheirs);
        Assert.Equal("header\nint x = 20;\nfooter", resolvedTheirs);

        string resolvedBoth = TextDiffEngine.ResolveConflict(conflicted, 0, ConflictResolutionChoice.BothOursThenTheirs);
        Assert.Equal("header\nint x = 10;\nint x = 20;\nfooter", resolvedBoth);
        Assert.False(TextDiffEngine.HasMergeConflicts(resolvedBoth));
    }

    [Fact]
    public void DiffDocumentViewModel_ComparisonAndMergeResolution_WorkCorrectly()
    {
        var vm = new DiffDocumentViewModel();
        vm.LoadComparison("A", "hello\nworld", "B", "hello\nagdu");
        Assert.False(vm.IsMergeConflictMode);
        Assert.Contains("~1 modified", vm.DiffSummary);

        vm.SwapSides();
        Assert.Equal("B", vm.LeftTitle);
        Assert.Equal("A", vm.RightTitle);

        vm.LoadMergeConflicts("test.cs", "a\n<<<<<<< HEAD\n1\n=======\n2\n>>>>>>> dev\nb");
        Assert.True(vm.IsMergeConflictMode);
        Assert.Equal(1, vm.RemainingConflictsCount);

        vm.Conflicts[0].AcceptIncoming();
        Assert.Equal(0, vm.RemainingConflictsCount);
        Assert.Equal("a\n2\nb", vm.MergeSourceText);
    }

    [Fact]
    public void VimModeEngine_MotionsOperatorsAndTextObjects_WorkEndToEnd()
    {
        var vim = new VimModeEngine();
        string text = "alpha \"hello world\" gamma\nsecond line";
        int caret = 8; // inside "hello world"

        // ci" -> deletes inside quotes and enters Insert mode
        vim.ProcessChar('c', text, caret);
        vim.ProcessChar('i', text, caret);
        var ciQuote = vim.ProcessChar('"', text, caret);

        Assert.Equal(VimMode.Insert, vim.Mode);
        Assert.Equal("alpha \"\" gamma\nsecond line", ciQuote.NewText);
        Assert.Equal(7, ciQuote.NewCaretOffset);

        // Escape returns to Normal
        vim.ProcessSpecialKey("Escape", false, false, ciQuote.NewText!, ciQuote.NewCaretOffset);
        Assert.Equal(VimMode.Normal, vim.Mode);

        // dd deletes entire line and yanks linewise
        string lineText = "first\nsecond\nthird";
        vim.ProcessChar('d', lineText, 0);
        var dd = vim.ProcessChar('d', lineText, 0);
        Assert.Equal("second\nthird", dd.NewText);
        Assert.True(vim.YankIsLinewise);

        // p pastes linewise below current line
        var p = vim.ProcessChar('p', dd.NewText!, 0);
        Assert.Equal("second\nfirst\nthird", p.NewText);
    }

    [Fact]
    public void VimModeEngine_DotRepeatAndExCommands_WorkCorrectly()
    {
        var vim = new VimModeEngine();
        string text = "one two three";

        // Delete word 'dw' then dot-repeat '.'
        vim.ProcessChar('d', text, 0);
        var res1 = vim.ProcessChar('w', text, 0);
        Assert.Equal("two three", res1.NewText);

        var res2 = vim.ProcessChar('.', res1.NewText!, res1.NewCaretOffset);
        Assert.Equal("three", res2.NewText);

        // Ex substitution :%s/three/FOUR/g
        vim.ProcessChar(':', res2.NewText!, 0);
        Assert.Equal(VimMode.Command, vim.Mode);
        foreach (char c in "%s/three/FOUR/g")
        {
            vim.ProcessChar(c, res2.NewText!, 0);
        }
        var sub = vim.ProcessSpecialKey("Enter", false, false, res2.NewText!, 0);
        Assert.Equal(VimMode.Normal, vim.Mode);
        Assert.Equal("FOUR", sub.NewText);

        // Ex :wq delegates ExCommand
        vim.ProcessChar(':', "FOUR", 0);
        vim.ProcessChar('w', "FOUR", 0);
        vim.ProcessChar('q', "FOUR", 0);
        var wq = vim.ProcessSpecialKey("Enter", false, false, "FOUR", 0);
        Assert.Equal("wq", wq.ExecuteExCommand);
    }
}
