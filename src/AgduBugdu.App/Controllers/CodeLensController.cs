using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.App.ViewModels.Documents;
using AgduBugdu.App.ViewModels.Tools;
using AgduBugdu.Core.Git;

namespace AgduBugdu.App.Controllers;

/// <summary>
/// Manages CodeLens metadata refresh, workspace symbol reference counting,
/// and secure dotnet test execution via ProcessStartInfo.ArgumentList.
/// </summary>
public sealed class CodeLensController : IDisposable
{
    private static readonly TimeSpan SymbolSearchRegexTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly Regex ValidTestNameRegex = new(
        @"^[A-Za-z0-9._+<>(), \[\]]{1,256}$",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private readonly IGitService _gitService;
    private readonly Func<string?> _getWorkspaceDirectory;
    private readonly Action<string> _setStatus;
    private readonly OutputToolViewModel? _outputTool;
    private readonly Action _focusOutput;

    private CancellationTokenSource? _refreshCts;

    public CodeLensController(
        IGitService gitService,
        Func<string?> getWorkspaceDirectory,
        Action<string> setStatus,
        OutputToolViewModel? outputTool,
        Action focusOutput)
    {
        _gitService = gitService;
        _getWorkspaceDirectory = getWorkspaceDirectory;
        _setStatus = setStatus;
        _outputTool = outputTool;
        _focusOutput = focusOutput;
    }

    public static bool IsValidTestName(string? testName)
    {
        if (string.IsNullOrWhiteSpace(testName))
            return false;

        try
        {
            return ValidTestNameRegex.IsMatch(testName.Trim());
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public async Task RefreshDocumentAuthorAndCodeLensAsync(EditorDocumentViewModel doc)
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        var ct = _refreshCts.Token;

        string? author = null;
        var wsDir = _getWorkspaceDirectory();
        if (!string.IsNullOrEmpty(doc.FilePath) && !string.IsNullOrEmpty(wsDir) && Directory.Exists(wsDir))
        {
            try
            {
                author = await _gitService.GetFileLastAuthorAsync(wsDir, doc.FilePath, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[CodeLensController] Author lookup failed: {ex.Message}");
                author = null;
            }
        }

        if (ct.IsCancellationRequested)
            return;

        Func<string, int>? workspaceCounter = null;
        if (!string.IsNullOrEmpty(wsDir) && Directory.Exists(wsDir))
        {
            workspaceCounter = symbol => CountWorkspaceSymbolReferences(wsDir, symbol, ct);
        }

        doc.RefreshCodeLenses(author, workspaceCounter);
    }

    public static int CountWorkspaceSymbolReferences(string workspaceDir, string symbol, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceDir) || string.IsNullOrWhiteSpace(symbol) || !Directory.Exists(workspaceDir))
            return 0;

        try
        {
            int count = 0;
            string pattern = $@"\b{Regex.Escape(symbol)}\b";
            var files = Directory.EnumerateFiles(workspaceDir, "*.*", SearchOption.AllDirectories)
                .Where(f => !f.Contains(".git") && !f.Contains("bin") && !f.Contains("obj") && !f.Contains("node_modules"))
                .Take(50);

            foreach (var f in files)
            {
                if (ct.IsCancellationRequested)
                    break;

                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is ".cs" or ".cpp" or ".c" or ".h" or ".java" or ".go" or ".rs" or ".py" or ".js" or ".ts")
                {
                    var info = new FileInfo(f);
                    if (info.Length > 1024 * 1024)
                        continue;

                    var content = File.ReadAllText(f);
                    try
                    {
                        count += Regex.Matches(content, pattern, RegexOptions.None, SymbolSearchRegexTimeout).Count;
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        // Skip slow regex scan on adversarial file cleanly
                    }
                }
            }

            return Math.Max(0, count - 1);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[CodeLensController] Workspace symbol count failed: {ex.Message}");
            return 0;
        }
    }

    public async Task ExecuteTestRunnerAsync(string testName)
    {
        if (!IsValidTestName(testName))
        {
            _setStatus("Blocked invalid test filter name.");
            _outputTool?.AppendLog($"[TestRunner] Refused potentially unsafe test name: '{testName}'", "Warning");
            return;
        }

        string safeName = testName.Trim();
        var workspaceDir = _getWorkspaceDirectory();
        if (string.IsNullOrEmpty(workspaceDir) || !Directory.Exists(workspaceDir))
        {
            _setStatus($"Cannot run test '{safeName}': no workspace directory opened.");
            return;
        }

        _setStatus($"Running test '{safeName}'...");
        _outputTool?.AppendLog($"[TestRunner] Starting: dotnet test --filter FullyQualifiedName~{safeName}", "Info");
        _focusOutput();

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = workspaceDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("test");
            psi.ArgumentList.Add("--filter");
            psi.ArgumentList.Add($"FullyQualifiedName~{safeName}");

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    _outputTool?.AppendLog(e.Data, "Info");
                }
            };
            process.ErrorDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    _outputTool?.AppendLog(e.Data, "Error");
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync();

            if (process.ExitCode == 0)
            {
                _setStatus($"Test '{safeName}' PASSED");
                _outputTool?.AppendLog($"[TestRunner] Test '{safeName}' PASSED (Exit Code: 0)", "Info");
            }
            else
            {
                _setStatus($"Test '{safeName}' FAILED (Exit Code: {process.ExitCode})");
                _outputTool?.AppendLog($"[TestRunner] Test '{safeName}' FAILED (Exit Code: {process.ExitCode})", "Error");
            }
        }
        catch (Exception ex)
        {
            _setStatus($"Error running test '{safeName}': {ex.Message}");
            _outputTool?.AppendLog($"[TestRunner] Execution failed: {ex.Message}", "Error");
        }
    }

    public void Dispose()
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
    }
}
