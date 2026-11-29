using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AgduBugdu.Core.Lsp;

public sealed class LspPosition
{
    public int Line { get; set; } // 0-based
    public int Character { get; set; } // 0-based
}

public sealed class LspRange
{
    public LspPosition Start { get; set; } = new();
    public LspPosition End { get; set; } = new();
}

public sealed class LspLocation
{
    public string Uri { get; set; } = string.Empty;
    public LspRange Range { get; set; } = new();
    public string FilePath => LspUriHelper.UriToPath(Uri);
}

public enum LspDiagnosticSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4
}

public sealed class LspDiagnostic
{
    public string FilePath { get; set; } = string.Empty;
    public LspRange Range { get; set; } = new();
    public LspDiagnosticSeverity Severity { get; set; } = LspDiagnosticSeverity.Error;
    public string Code { get; set; } = string.Empty;
    public string Source { get; set; } = "LSP";
    public string Message { get; set; } = string.Empty;

    public int OneBasedLine => Range.Start.Line + 1;
    public int OneBasedColumn => Range.Start.Character + 1;
    public string SeverityIcon => Severity switch
    {
        LspDiagnosticSeverity.Error => "🔴",
        LspDiagnosticSeverity.Warning => "🟡",
        LspDiagnosticSeverity.Information => "🔵",
        _ => "💡"
    };
}

public sealed class LspCompletionItem
{
    public string Label { get; set; } = string.Empty;
    public int Kind { get; set; }
    public string? Detail { get; set; }
    public string? Documentation { get; set; }
    public string? InsertText { get; set; }
}

public sealed class LspTextEdit
{
    public LspRange Range { get; set; } = new();
    public string NewText { get; set; } = string.Empty;
}

public sealed class LspWorkspaceEdit
{
    public Dictionary<string, List<LspTextEdit>> Changes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LspServerProfile
{
    public string LanguageId { get; set; } = string.Empty;
    public string[] Extensions { get; set; } = Array.Empty<string>();
    public string Command { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    public LspServerProfile Clone() => new()
    {
        LanguageId = LanguageId,
        Extensions = (string[])Extensions.Clone(),
        Command = Command,
        Arguments = Arguments,
        Enabled = Enabled
    };
}

public static class LspUriHelper
{
    public static string PathToUri(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return string.Empty;
        if (filePath.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return filePath;
        try
        {
            return new Uri(Path.GetFullPath(filePath)).AbsoluteUri;
        }
        catch
        {
            return "file:///" + filePath.Replace('\\', '/').TrimStart('/');
        }
    }

    public static string UriToPath(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return string.Empty;
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
        {
            return parsed.LocalPath;
        }
        return uri;
    }
}

public interface ILspClient : IAsyncDisposable
{
    string LanguageId { get; }
    bool IsInitialized { get; }
    event EventHandler<(string Uri, List<LspDiagnostic> Diagnostics)>? DiagnosticsPublished;

    Task<bool> InitializeAsync(string rootPath, CancellationToken ct = default);
    Task DidOpenAsync(string filePath, string languageId, string text, CancellationToken ct = default);
    Task DidChangeAsync(string filePath, int version, string fullText, CancellationToken ct = default);
    Task DidSaveAsync(string filePath, string fullText, CancellationToken ct = default);
    Task DidCloseAsync(string filePath, CancellationToken ct = default);
    Task<List<LspLocation>> GetDefinitionAsync(string filePath, int oneBasedLine, int oneBasedCol, CancellationToken ct = default);
    Task<List<LspLocation>> GetReferencesAsync(string filePath, int oneBasedLine, int oneBasedCol, CancellationToken ct = default);
    Task<string?> GetHoverAsync(string filePath, int oneBasedLine, int oneBasedCol, CancellationToken ct = default);
    Task<List<LspCompletionItem>> GetCompletionsAsync(string filePath, int oneBasedLine, int oneBasedCol, CancellationToken ct = default);
    Task<LspWorkspaceEdit?> RenameSymbolAsync(string filePath, int oneBasedLine, int oneBasedCol, string newName, CancellationToken ct = default);
    Task ShutdownAsync();
}
