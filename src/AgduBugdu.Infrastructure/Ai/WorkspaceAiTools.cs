using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Lsp;
using AgduBugdu.Core.Text;
using Microsoft.Extensions.AI;

namespace AgduBugdu.Infrastructure.Ai;

/// <summary>
/// Provides workspace-scoped read-only &amp; diagnostic tools exposed to IChatClient via
/// Microsoft.Extensions.AI.AIFunctionFactory, automatically generating JSON Schemas for tool calling.
/// </summary>
public sealed class WorkspaceAiTools
{
    private readonly Func<string?> _getWorkspaceRoot;
    private readonly Func<IReadOnlyList<LspDiagnostic>>? _getDiagnostics;

    public WorkspaceAiTools(
        Func<string?> getWorkspaceRoot,
        Func<IReadOnlyList<LspDiagnostic>>? getDiagnostics = null)
    {
        _getWorkspaceRoot = getWorkspaceRoot ?? throw new ArgumentNullException(nameof(getWorkspaceRoot));
        _getDiagnostics = getDiagnostics;
    }

    public IList<AITool> CreateTools()
    {
        return new List<AITool>
        {
            AIFunctionFactory.Create(ReadWorkspaceFileAsync, "read_workspace_file"),
            AIFunctionFactory.Create(ListWorkspaceFiles, "list_workspace_files"),
            AIFunctionFactory.Create(SearchWorkspaceAsync, "search_workspace"),
            AIFunctionFactory.Create(GetDiagnostics, "get_active_diagnostics")
        };
    }

    [Description("Reads a UTF-8 text file inside the current workspace folder with optional line window.")]
    public async Task<string> ReadWorkspaceFileAsync(
        [Description("Path relative to the workspace root (e.g. 'src/Program.cs').")] string relativePath,
        [Description("1-based starting line number (default 1).")] int startLine = 1,
        [Description("Maximum number of lines to return (default 120, max 300).")] int lineCount = 120,
        CancellationToken ct = default)
    {
        string? fullPath = ResolveSafePath(relativePath);
        if (fullPath == null)
            return "Error: No workspace is open or path escapes workspace root.";
        if (!File.Exists(fullPath))
            return $"Error: File '{relativePath}' does not exist.";

        var lines = await File.ReadAllLinesAsync(fullPath, ct).ConfigureAwait(false);
        int startIdx = Math.Clamp(startLine - 1, 0, Math.Max(0, lines.Length - 1));
        int take = Math.Clamp(lineCount, 1, 300);

        var sb = new StringBuilder();
        sb.AppendLine($"File: {relativePath} (Total lines: {lines.Length})");
        for (int i = startIdx; i < Math.Min(lines.Length, startIdx + take); i++)
        {
            sb.AppendLine($"{i + 1}: {lines[i]}");
        }
        return sb.ToString();
    }

    [Description("Lists files and subdirectories inside a workspace directory.")]
    public string ListWorkspaceFiles(
        [Description("Relative directory path from workspace root, or empty for root.")] string relativeDirectory = "")
    {
        string? targetDir = string.IsNullOrWhiteSpace(relativeDirectory)
            ? _getWorkspaceRoot()
            : ResolveSafePath(relativeDirectory);

        if (string.IsNullOrEmpty(targetDir) || !Directory.Exists(targetDir))
            return "Error: Directory not found or escapes workspace root.";

        var entries = new List<string>();
        foreach (var dir in Directory.GetDirectories(targetDir).Take(50))
        {
            string name = Path.GetFileName(dir);
            if (name is ".git" or "bin" or "obj" or "node_modules") continue;
            entries.Add($"[DIR] {name}/");
        }
        foreach (var file in Directory.GetFiles(targetDir).Take(80))
        {
            entries.Add($"[FILE] {Path.GetFileName(file)}");
        }
        return entries.Count == 0 ? "(empty directory)" : string.Join(Environment.NewLine, entries);
    }

    [Description("Searches workspace text files for matching symbols, identifiers, or text snippets.")]
    public async Task<string> SearchWorkspaceAsync(
        [Description("Search query text.")] string query,
        [Description("Case-sensitive search.")] bool matchCase = false,
        [Description("Match whole words only.")] bool wholeWord = false,
        CancellationToken ct = default)
    {
        string? root = _getWorkspaceRoot();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return "Error: No workspace folder is currently open.";

        var summary = await WorkspaceSearchEngine.SearchWorkspaceAsync(
            root,
            new WorkspaceSearchOptions(query, MatchCase: matchCase, WholeWord: wholeWord, UseRegex: false, MaxResults: 20),
            progress: null,
            cancellationToken: ct).ConfigureAwait(false);

        var matches = summary.FileResults.SelectMany(f => f.Matches).Take(20).ToList();
        if (matches.Count == 0)
            return $"No matches found for '{query}'.";

        var sb = new StringBuilder();
        foreach (var m in matches)
        {
            sb.AppendLine($"{m.RelativePath}:{m.LineNumber}: {m.LineText}");
        }
        return sb.ToString();
    }

    [Description("Returns active compiler and language-server errors/warnings in the Problems panel.")]
    public string GetDiagnostics()
    {
        var diags = _getDiagnostics?.Invoke();
        if (diags == null || diags.Count == 0)
            return "No active diagnostics or compiler errors.";

        var sb = new StringBuilder();
        foreach (var d in diags.Take(40))
        {
            sb.AppendLine($"[{d.Severity}] {d.FilePath}:{d.OneBasedLine}:{d.OneBasedColumn} - {d.Message}");
        }
        return sb.ToString();
    }

    private string? ResolveSafePath(string relativePath)
    {
        string? root = _getWorkspaceRoot();
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(relativePath))
            return null;

        try
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
            if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(combined.TrimEnd(Path.DirectorySeparatorChar), fullRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return combined;
        }
        catch
        {
            return null;
        }
    }
}
