using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Lsp;

namespace AgduBugdu.Infrastructure.Lsp;

/// <summary>
/// Manages real Language Server instances per language and aggregates workspace diagnostics.
/// Automatically discovers configured language servers on PATH without fabricating responses if unavailable.
/// </summary>
public sealed class LspManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, LspClient> _activeClients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<LspDiagnostic>> _diagnosticsByFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _docVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly List<LspServerProfile> _profiles;

    public string WorkspaceRoot { get; set; } = Environment.CurrentDirectory;
    public event EventHandler<string>? DiagnosticsUpdated;
    public event EventHandler<string>? ServerStatusChanged;

    public LspManager(IEnumerable<LspServerProfile>? customProfiles = null)
    {
        _profiles = customProfiles?.ToList() ?? GetDefaultProfiles();
    }

    public static List<LspServerProfile> GetDefaultProfiles() => new()
    {
        new LspServerProfile { LanguageId = "csharp", Extensions = new[] { ".cs" }, Command = "csharp-ls", Arguments = "" },
        new LspServerProfile { LanguageId = "python", Extensions = new[] { ".py" }, Command = "pyright-langserver", Arguments = "--stdio" },
        new LspServerProfile { LanguageId = "rust", Extensions = new[] { ".rs" }, Command = "rust-analyzer", Arguments = "" },
        new LspServerProfile { LanguageId = "go", Extensions = new[] { ".go" }, Command = "gopls", Arguments = "" },
        new LspServerProfile { LanguageId = "typescript", Extensions = new[] { ".ts", ".tsx", ".js", ".jsx" }, Command = "typescript-language-server", Arguments = "--stdio" },
        new LspServerProfile { LanguageId = "cpp", Extensions = new[] { ".c", ".cpp", ".cc", ".h", ".hpp" }, Command = "clangd", Arguments = "" }
    };

    public LspServerProfile? ResolveProfileForFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        string ext = Path.GetExtension(filePath);
        return _profiles.FirstOrDefault(p => p.Enabled && p.Extensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<ILspClient?> EnsureClientForFileAsync(string filePath, CancellationToken ct = default)
    {
        var profile = ResolveProfileForFile(filePath);
        if (profile == null) return null;

        if (_activeClients.TryGetValue(profile.LanguageId, out var existing) && existing.IsInitialized)
            return existing;

        await _startLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeClients.TryGetValue(profile.LanguageId, out existing) && existing.IsInitialized)
                return existing;

            string? resolvedExe = FindExecutableOnPath(profile.Command);
            if (resolvedExe == null)
            {
                ServerStatusChanged?.Invoke(this, $"LSP ({profile.LanguageId}): '{profile.Command}' not found on PATH");
                return null;
            }

            try
            {
                var client = LspClient.StartProcess(profile.LanguageId, resolvedExe, profile.Arguments, WorkspaceRoot);
                client.DiagnosticsPublished += (s, args) =>
                {
                    string path = LspUriHelper.UriToPath(args.Uri);
                    _diagnosticsByFile[path] = args.Diagnostics;
                    DiagnosticsUpdated?.Invoke(this, path);
                };

                await client.InitializeAsync(WorkspaceRoot, ct).ConfigureAwait(false);
                _activeClients[profile.LanguageId] = client;
                ServerStatusChanged?.Invoke(this, $"LSP Ready ({profile.LanguageId}: {profile.Command})");
                return client;
            }
            catch (Exception ex)
            {
                ServerStatusChanged?.Invoke(this, $"LSP ({profile.LanguageId}) failed: {ex.Message}");
                return null;
            }
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async Task NotifyFileOpenedAsync(string filePath, string text)
    {
        var profile = ResolveProfileForFile(filePath);
        if (profile == null) return;
        var client = await EnsureClientForFileAsync(filePath).ConfigureAwait(false);
        if (client != null)
        {
            _docVersions[filePath] = 1;
            await client.DidOpenAsync(filePath, profile.LanguageId, text).ConfigureAwait(false);
        }
    }

    public async Task NotifyFileChangedAsync(string filePath, string fullText)
    {
        if (string.IsNullOrEmpty(filePath)) return;
        var profile = ResolveProfileForFile(filePath);
        if (profile == null) return;

        if (_activeClients.TryGetValue(profile.LanguageId, out var client) && client.IsInitialized)
        {
            int ver = _docVersions.AddOrUpdate(filePath, 2, (_, v) => v + 1);
            await client.DidChangeAsync(filePath, ver, fullText).ConfigureAwait(false);
        }
    }

    public async Task NotifyFileSavedAsync(string filePath, string fullText)
    {
        if (string.IsNullOrEmpty(filePath)) return;
        var profile = ResolveProfileForFile(filePath);
        if (profile == null) return;

        if (_activeClients.TryGetValue(profile.LanguageId, out var client) && client.IsInitialized)
        {
            await client.DidSaveAsync(filePath, fullText).ConfigureAwait(false);
        }
    }

    public IReadOnlyList<LspDiagnostic> GetDiagnosticsForFile(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return Array.Empty<LspDiagnostic>();
        return _diagnosticsByFile.TryGetValue(filePath, out var list) ? list : Array.Empty<LspDiagnostic>();
    }

    public List<LspDiagnostic> GetAllDiagnostics()
    {
        return _diagnosticsByFile.Values.SelectMany(v => v).OrderBy(d => d.Severity).ThenBy(d => d.FilePath).ThenBy(d => d.OneBasedLine).ToList();
    }

    public void SetDiagnosticsForFile(string filePath, List<LspDiagnostic> diagnostics)
    {
        _diagnosticsByFile[filePath] = diagnostics ?? new List<LspDiagnostic>();
        DiagnosticsUpdated?.Invoke(this, filePath);
    }

    public static string? FindExecutableOnPath(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (Path.IsPathRooted(command) && File.Exists(command))
            return command;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;

        string[] extensions = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", "" }
            : new[] { "" };

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir.Trim(), command.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? command : command + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _activeClients.Values)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        _activeClients.Clear();
        _startLock.Dispose();
    }
}
