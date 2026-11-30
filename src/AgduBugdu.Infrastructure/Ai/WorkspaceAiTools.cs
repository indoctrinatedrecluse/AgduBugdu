using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Ai;
using AgduBugdu.Core.Lsp;
using AgduBugdu.Core.Text;
using AgduBugdu.Infrastructure.Lsp;
using Microsoft.Extensions.AI;

namespace AgduBugdu.Infrastructure.Ai;

/// <summary>
/// Workspace-scoped Read, Write, and Command tools exposed to IChatClient via MEAI AIFunctionFactory.
/// Enforces workspace root path jailing, AiOperationMode policies (Reads always allowed;
/// Default allows writes and asks for commands; Turbo auto-approves all; ReadOnly asks for writes &amp; commands),
/// and records actions into AiActionTracker for post-run reporting.
/// </summary>
public sealed class WorkspaceAiTools
{
    private readonly Func<string?> _getWorkspaceRoot;
    private readonly Func<IReadOnlyList<LspDiagnostic>>? _getDiagnostics;
    private readonly Func<AiOperationMode>? _getOperationMode;
    private readonly Func<AiToolApprovalRequest, Task<bool>>? _requestApprovalAsync;
    private readonly Func<AiActionTracker?>? _getActiveTracker;

    public WorkspaceAiTools(
        Func<string?> getWorkspaceRoot,
        Func<IReadOnlyList<LspDiagnostic>>? getDiagnostics = null,
        Func<AiOperationMode>? getOperationMode = null,
        Func<AiToolApprovalRequest, Task<bool>>? requestApprovalAsync = null,
        Func<AiActionTracker?>? getActiveTracker = null)
    {
        _getWorkspaceRoot = getWorkspaceRoot ?? throw new ArgumentNullException(nameof(getWorkspaceRoot));
        _getDiagnostics = getDiagnostics;
        _getOperationMode = getOperationMode;
        _requestApprovalAsync = requestApprovalAsync;
        _getActiveTracker = getActiveTracker;
    }

    public IList<AITool> CreateTools()
    {
        return new List<AITool>
        {
            AIFunctionFactory.Create(ReadWorkspaceFileAsync, "read_workspace_file"),
            AIFunctionFactory.Create(ListWorkspaceFiles, "list_workspace_files"),
            AIFunctionFactory.Create(SearchWorkspaceAsync, "search_workspace"),
            AIFunctionFactory.Create(GetDiagnostics, "get_active_diagnostics"),
            AIFunctionFactory.Create(WriteWorkspaceFileAsync, "write_workspace_file"),
            AIFunctionFactory.Create(EditWorkspaceFileAsync, "edit_workspace_file"),
            AIFunctionFactory.Create(RunWorkspaceCommandAsync, "run_workspace_command")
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

        _getActiveTracker?.Invoke()?.RecordRead(relativePath, $"lines {startLine}+");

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

        _getActiveTracker?.Invoke()?.RecordRead(string.IsNullOrWhiteSpace(relativeDirectory) ? "." : relativeDirectory, "list directory");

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

        _getActiveTracker?.Invoke()?.RecordRead($"search:{query}", "workspace search");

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
        _getActiveTracker?.Invoke()?.RecordRead("diagnostics", "problems panel");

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

    [Description("Creates or overwrites a UTF-8 text file inside the current workspace folder.")]
    public async Task<string> WriteWorkspaceFileAsync(
        [Description("Path relative to the workspace root (e.g. 'src/NewHelper.cs').")] string relativePath,
        [Description("Full text content to write.")] string content,
        CancellationToken ct = default)
    {
        string? fullPath = ResolveSafePath(relativePath);
        if (fullPath == null)
            return "Error: No workspace is open or path escapes workspace root.";

        bool approved = await AuthorizeActionAsync(new AiToolApprovalRequest
        {
            Kind = AiToolKind.Write,
            ToolName = "write_workspace_file",
            Title = $"Write file '{relativePath}'",
            Detail = $"Write {(content?.Length ?? 0):N0} chars to {relativePath}",
            Source = "Workspace Tool"
        }).ConfigureAwait(false);

        if (!approved)
        {
            _getActiveTracker?.Invoke()?.RecordWrite(relativePath, "denied by user", approved: false, succeeded: false);
            return $"Permission denied: user declined write to '{relativePath}'.";
        }

        try
        {
            string? parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            await File.WriteAllTextAsync(fullPath, content ?? string.Empty, new UTF8Encoding(false), ct).ConfigureAwait(false);
            _getActiveTracker?.Invoke()?.RecordWrite(relativePath, $"wrote {(content?.Length ?? 0)} chars", approved: true, succeeded: true);
            return $"Successfully wrote '{relativePath}' ({content?.Length ?? 0} chars).";
        }
        catch (Exception ex)
        {
            _getActiveTracker?.Invoke()?.RecordWrite(relativePath, ex.Message, approved: true, succeeded: false);
            return $"Error writing '{relativePath}': {ex.Message}";
        }
    }

    [Description("Replaces an exact text snippet in an existing workspace file.")]
    public async Task<string> EditWorkspaceFileAsync(
        [Description("Path relative to the workspace root.")] string relativePath,
        [Description("Exact existing text to replace.")] string oldText,
        [Description("Replacement text.")] string newText,
        CancellationToken ct = default)
    {
        string? fullPath = ResolveSafePath(relativePath);
        if (fullPath == null)
            return "Error: No workspace is open or path escapes workspace root.";
        if (!File.Exists(fullPath))
            return $"Error: File '{relativePath}' does not exist.";
        if (string.IsNullOrEmpty(oldText))
            return "Error: oldText cannot be empty.";

        bool approved = await AuthorizeActionAsync(new AiToolApprovalRequest
        {
            Kind = AiToolKind.Write,
            ToolName = "edit_workspace_file",
            Title = $"Edit file '{relativePath}'",
            Detail = $"Replace {oldText.Length} chars with {newText?.Length ?? 0} chars in {relativePath}",
            Source = "Workspace Tool"
        }).ConfigureAwait(false);

        if (!approved)
        {
            _getActiveTracker?.Invoke()?.RecordWrite(relativePath, "edit denied by user", approved: false, succeeded: false);
            return $"Permission denied: user declined edit on '{relativePath}'.";
        }

        try
        {
            string existing = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
            int idx = existing.IndexOf(oldText, StringComparison.Ordinal);
            if (idx < 0)
            {
                _getActiveTracker?.Invoke()?.RecordWrite(relativePath, "oldText not found", approved: true, succeeded: false);
                return $"Error: Target snippet was not found in '{relativePath}'.";
            }

            string updated = string.Concat(
                existing.AsSpan(0, idx),
                newText ?? string.Empty,
                existing.AsSpan(idx + oldText.Length));

            await File.WriteAllTextAsync(fullPath, updated, new UTF8Encoding(false), ct).ConfigureAwait(false);
            _getActiveTracker?.Invoke()?.RecordWrite(relativePath, "applied targeted edit", approved: true, succeeded: true);
            return $"Successfully edited '{relativePath}'.";
        }
        catch (Exception ex)
        {
            _getActiveTracker?.Invoke()?.RecordWrite(relativePath, ex.Message, approved: true, succeeded: false);
            return $"Error editing '{relativePath}': {ex.Message}";
        }
    }

    [Description("Executes a non-interactive CLI executable inside the workspace folder (requires user approval unless Turbo mode is active).")]
    public async Task<string> RunWorkspaceCommandAsync(
        [Description("Executable name (e.g. 'dotnet', 'git', 'npm', 'python').")] string command,
        [Description("Space-separated or quoted arguments string.")] string arguments = "",
        CancellationToken ct = default)
    {
        string? root = _getWorkspaceRoot();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return "Error: No workspace folder is currently open.";

        if (string.IsNullOrWhiteSpace(command))
            return "Error: command is required.";

        string cleanCmd = command.Trim();
        string cleanArgs = arguments?.Trim() ?? string.Empty;
        string displayCmd = string.IsNullOrEmpty(cleanArgs) ? cleanCmd : $"{cleanCmd} {cleanArgs}";

        bool approved = await AuthorizeActionAsync(new AiToolApprovalRequest
        {
            Kind = AiToolKind.Command,
            ToolName = "run_workspace_command",
            Title = $"Run command: {cleanCmd}",
            Detail = displayCmd,
            Source = "Workspace Command"
        }).ConfigureAwait(false);

        if (!approved)
        {
            _getActiveTracker?.Invoke()?.RecordCommand(displayCmd, "denied by user", approved: false, succeeded: false);
            return $"Permission denied: user declined running `{displayCmd}`.";
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cleanCmd,
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (string arg in CommandLineTokenizer.Tokenize(cleanArgs))
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = new Process { StartInfo = psi };
            var outSb = new StringBuilder();
            var errSb = new StringBuilder();
            const int maxCaptureChars = 12_000;

            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data) && outSb.Length < maxCaptureChars)
                    outSb.AppendLine(e.Data);
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data) && errSb.Length < maxCaptureChars)
                    errSb.AppendLine(e.Data);
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            bool ok = proc.ExitCode == 0;
            _getActiveTracker?.Invoke()?.RecordCommand(displayCmd, $"exit {proc.ExitCode}", approved: true, succeeded: ok);

            var resultSb = new StringBuilder();
            resultSb.AppendLine($"Exit Code: {proc.ExitCode}");
            if (outSb.Length > 0)
            {
                resultSb.AppendLine("Stdout:");
                resultSb.AppendLine(outSb.ToString().TrimEnd());
            }
            if (errSb.Length > 0)
            {
                resultSb.AppendLine("Stderr:");
                resultSb.AppendLine(errSb.ToString().TrimEnd());
            }
            return resultSb.ToString().TrimEnd();
        }
        catch (OperationCanceledException)
        {
            _getActiveTracker?.Invoke()?.RecordCommand(displayCmd, "timed out / cancelled", approved: true, succeeded: false);
            return $"Error: Command `{displayCmd}` timed out or was cancelled.";
        }
        catch (Exception ex)
        {
            _getActiveTracker?.Invoke()?.RecordCommand(displayCmd, ex.Message, approved: true, succeeded: false);
            return $"Error executing `{displayCmd}`: {ex.Message}";
        }
    }

    public async Task<bool> AuthorizeActionAsync(AiToolApprovalRequest request)
    {
        var mode = _getOperationMode?.Invoke() ?? AiOperationMode.Default;

        switch (request.Kind)
        {
            case AiToolKind.Read:
                return true;

            case AiToolKind.Write:
                if (mode is AiOperationMode.Default or AiOperationMode.Turbo)
                    return true;
                break;

            case AiToolKind.Command:
                if (mode == AiOperationMode.Turbo)
                    return true;
                break;
        }

        if (_requestApprovalAsync == null)
            return false;

        return await _requestApprovalAsync(request).ConfigureAwait(false);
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
