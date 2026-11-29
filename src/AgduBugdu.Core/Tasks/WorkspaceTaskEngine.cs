using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgduBugdu.Core.Lsp;

namespace AgduBugdu.Core.Tasks;

public sealed class WorkspaceTaskDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string Category { get; set; } = "Build";
    public string DisplayCommand => string.IsNullOrEmpty(Arguments) ? Command : $"{Command} {Arguments}";
}

/// <summary>
/// Auto-discovers real project build/test tasks from workspace files (.sln, .csproj, package.json,
/// Cargo.toml, go.mod, Makefile, pyproject.toml) and parses compiler diagnostics from stdout/stderr.
/// </summary>
public static class WorkspaceTaskEngine
{
    private static readonly Regex MsBuildDiagnosticRegex = new(
        @"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\):\s+(?<sev>error|warning)\s+(?<code>[A-Za-z0-9]+)?:\s*(?<msg>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex UnixCompilerRegex = new(
        @"^(?<file>[^:\n\r]+):(?<line>\d+):(?<col>\d+):\s+(?<sev>error|warning|note):\s*(?<msg>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex MakefileTargetRegex = new(
        @"^([a-zA-Z0-9][a-zA-Z0-9_\-\.]*):\s*(?:[^=]|$)",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static List<WorkspaceTaskDefinition> DiscoverTasks(string? workspacePath)
    {
        var tasks = new List<WorkspaceTaskDefinition>();
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            return tasks;

        // 1. .NET (.sln / .csproj)
        if (Directory.GetFiles(workspacePath, "*.sln").Length > 0 || Directory.GetFiles(workspacePath, "*.csproj").Length > 0)
        {
            tasks.Add(new WorkspaceTaskDefinition { Name = ".NET: Build", Command = "dotnet", Arguments = "build", WorkingDirectory = workspacePath, Category = "Build" });
            tasks.Add(new WorkspaceTaskDefinition { Name = ".NET: Test", Command = "dotnet", Arguments = "test", WorkingDirectory = workspacePath, Category = "Test" });
            tasks.Add(new WorkspaceTaskDefinition { Name = ".NET: Clean", Command = "dotnet", Arguments = "clean", WorkingDirectory = workspacePath, Category = "Clean" });
        }

        // 2. Node.js (package.json)
        string pkgPath = Path.Combine(workspacePath, "package.json");
        if (File.Exists(pkgPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(pkgPath));
                if (doc.RootElement.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in scripts.EnumerateObject())
                    {
                        tasks.Add(new WorkspaceTaskDefinition
                        {
                            Name = $"npm: {prop.Name}",
                            Command = "npm",
                            Arguments = $"run {prop.Name}",
                            WorkingDirectory = workspacePath,
                            Category = prop.Name.Contains("test", StringComparison.OrdinalIgnoreCase) ? "Test" : "Script"
                        });
                    }
                }
            }
            catch { }
        }

        // 3. Rust (Cargo.toml)
        if (File.Exists(Path.Combine(workspacePath, "Cargo.toml")))
        {
            tasks.Add(new WorkspaceTaskDefinition { Name = "Cargo: Build", Command = "cargo", Arguments = "build", WorkingDirectory = workspacePath, Category = "Build" });
            tasks.Add(new WorkspaceTaskDefinition { Name = "Cargo: Test", Command = "cargo", Arguments = "test", WorkingDirectory = workspacePath, Category = "Test" });
            tasks.Add(new WorkspaceTaskDefinition { Name = "Cargo: Clippy", Command = "cargo", Arguments = "clippy", WorkingDirectory = workspacePath, Category = "Lint" });
        }

        // 4. Go (go.mod)
        if (File.Exists(Path.Combine(workspacePath, "go.mod")))
        {
            tasks.Add(new WorkspaceTaskDefinition { Name = "Go: Build", Command = "go", Arguments = "build ./...", WorkingDirectory = workspacePath, Category = "Build" });
            tasks.Add(new WorkspaceTaskDefinition { Name = "Go: Test", Command = "go", Arguments = "test ./...", WorkingDirectory = workspacePath, Category = "Test" });
        }

        // 5. Python (pyproject.toml / pytest)
        if (File.Exists(Path.Combine(workspacePath, "pyproject.toml")) || File.Exists(Path.Combine(workspacePath, "requirements.txt")))
        {
            tasks.Add(new WorkspaceTaskDefinition { Name = "Python: pytest", Command = "pytest", Arguments = "", WorkingDirectory = workspacePath, Category = "Test" });
        }

        // 6. Makefile
        string makefilePath = Path.Combine(workspacePath, "Makefile");
        if (File.Exists(makefilePath))
        {
            try
            {
                foreach (var line in File.ReadLines(makefilePath))
                {
                    var match = MakefileTargetRegex.Match(line);
                    if (match.Success)
                    {
                        string target = match.Groups[1].Value;
                        if (!target.StartsWith('.'))
                        {
                            tasks.Add(new WorkspaceTaskDefinition
                            {
                                Name = $"make: {target}",
                                Command = "make",
                                Arguments = target,
                                WorkingDirectory = workspacePath,
                                Category = "Build"
                            });
                        }
                    }
                }
            }
            catch { }
        }

        return tasks;
    }

    public static List<LspDiagnostic> ParseCompilerDiagnostics(string output, string? workspaceRoot = null)
    {
        var results = new List<LspDiagnostic>();
        if (string.IsNullOrWhiteSpace(output)) return results;

        var lines = output.Replace("\r\n", "\n").Split('\n');
        foreach (var raw in lines)
        {
            string line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            var msMatch = MsBuildDiagnosticRegex.Match(line);
            if (msMatch.Success)
            {
                results.Add(BuildDiagnostic(
                    msMatch.Groups["file"].Value.Trim(),
                    msMatch.Groups["line"].Value,
                    msMatch.Groups["col"].Value,
                    msMatch.Groups["sev"].Value,
                    msMatch.Groups["code"].Value,
                    msMatch.Groups["msg"].Value.Trim(),
                    "Build",
                    workspaceRoot));
                continue;
            }

            var unixMatch = UnixCompilerRegex.Match(line);
            if (unixMatch.Success)
            {
                results.Add(BuildDiagnostic(
                    unixMatch.Groups["file"].Value.Trim(),
                    unixMatch.Groups["line"].Value,
                    unixMatch.Groups["col"].Value,
                    unixMatch.Groups["sev"].Value,
                    string.Empty,
                    unixMatch.Groups["msg"].Value.Trim(),
                    "Compiler",
                    workspaceRoot));
            }
        }

        return results;
    }

    private static LspDiagnostic BuildDiagnostic(
        string file, string lineStr, string colStr, string sevStr, string code, string message, string source, string? workspaceRoot)
    {
        int line = int.TryParse(lineStr, out int l) && l > 0 ? l - 1 : 0;
        int col = int.TryParse(colStr, out int c) && c > 0 ? c - 1 : 0;
        var sev = sevStr.Equals("warning", StringComparison.OrdinalIgnoreCase)
            ? LspDiagnosticSeverity.Warning
            : sevStr.Equals("note", StringComparison.OrdinalIgnoreCase)
                ? LspDiagnosticSeverity.Information
                : LspDiagnosticSeverity.Error;

        string fullPath = file;
        if (!Path.IsPathRooted(file) && !string.IsNullOrEmpty(workspaceRoot))
        {
            fullPath = Path.GetFullPath(Path.Combine(workspaceRoot, file));
        }

        return new LspDiagnostic
        {
            FilePath = fullPath,
            Range = new LspRange { Start = new LspPosition { Line = line, Character = col }, End = new LspPosition { Line = line, Character = col + 1 } },
            Severity = sev,
            Code = code,
            Source = source,
            Message = message
        };
    }
}
