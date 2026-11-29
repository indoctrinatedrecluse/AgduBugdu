using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Lsp;

namespace AgduBugdu.Infrastructure.Lsp;

public sealed class LspClient : ILspClient
{
    private readonly Process? _process;
    private readonly JsonRpcStreamTransport _transport;
    private readonly HashSet<string> _openedUris = new(StringComparer.OrdinalIgnoreCase);

    public string LanguageId { get; }
    public bool IsInitialized { get; private set; }

    public event EventHandler<(string Uri, List<LspDiagnostic> Diagnostics)>? DiagnosticsPublished;
    public event EventHandler<string>? LogMessageReceived;

    /// <summary>
    /// Creates an LSP client over arbitrary streams (ideal for unit tests and piped transports).
    /// </summary>
    public LspClient(string languageId, Stream inputFromServer, Stream outputToServer)
    {
        LanguageId = languageId;
        _transport = new JsonRpcStreamTransport(inputFromServer, outputToServer);
        HookTransportEvents();
    }

    private LspClient(string languageId, Process process)
    {
        LanguageId = languageId;
        _process = process;
        _transport = new JsonRpcStreamTransport(process.StandardOutput.BaseStream, process.StandardInput.BaseStream);
        HookTransportEvents();
    }

    public static LspClient StartProcess(string languageId, string executablePath, string arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = string.IsNullOrEmpty(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(arguments))
        {
            foreach (var arg in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                psi.ArgumentList.Add(arg);
            }
        }

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.Start();
        return new LspClient(languageId, proc);
    }

    private void HookTransportEvents()
    {
        _transport.NotificationReceived += (s, notif) =>
        {
            if (notif.Method == "textDocument/publishDiagnostics")
            {
                HandlePublishDiagnostics(notif.Params);
            }
            else if (notif.Method == "window/logMessage" || notif.Method == "window/showMessage")
            {
                if (notif.Params.TryGetProperty("message", out var msg))
                {
                    LogMessageReceived?.Invoke(this, msg.GetString() ?? string.Empty);
                }
            }
        };
    }

    public async Task<bool> InitializeAsync(string rootPath, CancellationToken ct = default)
    {
        _transport.Start();

        string rootUri = LspUriHelper.PathToUri(rootPath);
        var initParams = new
        {
            processId = Environment.ProcessId,
            rootUri,
            rootPath,
            capabilities = new
            {
                textDocument = new
                {
                    synchronization = new { dynamicRegistration = false, didSave = true },
                    completion = new
                    {
                        completionItem = new { snippetSupport = false, documentationFormat = new[] { "markdown", "plaintext" } }
                    },
                    hover = new { contentFormat = new[] { "markdown", "plaintext" } },
                    definition = new { linkSupport = true },
                    references = new { },
                    rename = new { prepareSupport = false },
                    publishDiagnostics = new { relatedInformation = true }
                },
                workspace = new
                {
                    workspaceFolders = true
                }
            },
            workspaceFolders = string.IsNullOrEmpty(rootPath)
                ? null
                : new[] { new { uri = rootUri, name = Path.GetFileName(rootPath) } }
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

        await _transport.SendRequestAsync("initialize", initParams, timeoutCts.Token).ConfigureAwait(false);
        await _transport.SendNotificationAsync("initialized", new { }, timeoutCts.Token).ConfigureAwait(false);
        IsInitialized = true;
        return true;
    }

    public async Task DidOpenAsync(string filePath, string languageId, string text, CancellationToken ct = default)
    {
        if (!IsInitialized || string.IsNullOrEmpty(filePath)) return;
        string uri = LspUriHelper.PathToUri(filePath);
        lock (_openedUris)
        {
            if (!_openedUris.Add(uri)) return;
        }

        await _transport.SendNotificationAsync("textDocument/didOpen", new
        {
            textDocument = new
            {
                uri,
                languageId,
                version = 1,
                text
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DidChangeAsync(string filePath, int version, string fullText, CancellationToken ct = default)
    {
        if (!IsInitialized || string.IsNullOrEmpty(filePath)) return;
        string uri = LspUriHelper.PathToUri(filePath);
        await _transport.SendNotificationAsync("textDocument/didChange", new
        {
            textDocument = new { uri, version },
            contentChanges = new[] { new { text = fullText } }
        }, ct).ConfigureAwait(false);
    }

    public async Task DidSaveAsync(string filePath, string fullText, CancellationToken ct = default)
    {
        if (!IsInitialized || string.IsNullOrEmpty(filePath)) return;
        string uri = LspUriHelper.PathToUri(filePath);
        await _transport.SendNotificationAsync("textDocument/didSave", new
        {
            textDocument = new { uri },
            text = fullText
        }, ct).ConfigureAwait(false);
    }

    public async Task DidCloseAsync(string filePath, CancellationToken ct = default)
    {
        if (!IsInitialized || string.IsNullOrEmpty(filePath)) return;
        string uri = LspUriHelper.PathToUri(filePath);
        lock (_openedUris) { _openedUris.Remove(uri); }

        await _transport.SendNotificationAsync("textDocument/didClose", new
        {
            textDocument = new { uri }
        }, ct).ConfigureAwait(false);
    }

    public async Task<List<LspLocation>> GetDefinitionAsync(string filePath, int oneBasedLine, int oneBasedCol, CancellationToken ct = default)
    {
        var result = new List<LspLocation>();
        if (!IsInitialized) return result;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var response = await _transport.SendRequestAsync("textDocument/definition", BuildTextDocPositionParams(filePath, oneBasedLine, oneBasedCol), cts.Token).ConfigureAwait(false);
        ParseLocations(response, result);
        return result;
    }

    public async Task<List<LspLocation>> GetReferencesAsync(string filePath, int oneBasedLine, int oneBasedCol, CancellationToken ct = default)
    {
        var result = new List<LspLocation>();
        if (!IsInitialized) return result;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var @params = new
        {
            textDocument = new { uri = LspUriHelper.PathToUri(filePath) },
            position = new { line = Math.Max(0, oneBasedLine - 1), character = Math.Max(0, oneBasedCol - 1) },
            context = new { includeDeclaration = true }
        };

        var response = await _transport.SendRequestAsync("textDocument/references", @params, cts.Token).ConfigureAwait(false);
        ParseLocations(response, result);
        return result;
    }

    public async Task<string?> GetHoverAsync(string filePath, int oneBasedLine, int oneBasedCol, CancellationToken ct = default)
    {
        if (!IsInitialized) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var response = await _transport.SendRequestAsync("textDocument/hover", BuildTextDocPositionParams(filePath, oneBasedLine, oneBasedCol), cts.Token).ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Object) return null;
        if (!response.TryGetProperty("contents", out var contents)) return null;

        return ExtractHoverText(contents);
    }

    public async Task<List<LspCompletionItem>> GetCompletionsAsync(string filePath, int oneBasedLine, int oneBasedCol, CancellationToken ct = default)
    {
        var items = new List<LspCompletionItem>();
        if (!IsInitialized) return items;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var response = await _transport.SendRequestAsync("textDocument/completion", BuildTextDocPositionParams(filePath, oneBasedLine, oneBasedCol), cts.Token).ConfigureAwait(false);
        JsonElement arrayElem = default;
        if (response.ValueKind == JsonValueKind.Array)
        {
            arrayElem = response;
        }
        else if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("items", out var listItems) && listItems.ValueKind == JsonValueKind.Array)
        {
            arrayElem = listItems;
        }

        if (arrayElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in arrayElem.EnumerateArray())
            {
                string label = elem.TryGetProperty("label", out var l) ? l.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrEmpty(label)) continue;

                items.Add(new LspCompletionItem
                {
                    Label = label,
                    Kind = elem.TryGetProperty("kind", out var k) && k.TryGetInt32(out int kindVal) ? kindVal : 1,
                    Detail = elem.TryGetProperty("detail", out var d) ? d.GetString() : null,
                    InsertText = elem.TryGetProperty("insertText", out var ins) ? ins.GetString() : null,
                    Documentation = elem.TryGetProperty("documentation", out var docElem) ? ExtractHoverText(docElem) : null
                });
            }
        }

        return items;
    }

    public async Task<LspWorkspaceEdit?> RenameSymbolAsync(string filePath, int oneBasedLine, int oneBasedCol, string newName, CancellationToken ct = default)
    {
        if (!IsInitialized || string.IsNullOrWhiteSpace(newName)) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        var @params = new
        {
            textDocument = new { uri = LspUriHelper.PathToUri(filePath) },
            position = new { line = Math.Max(0, oneBasedLine - 1), character = Math.Max(0, oneBasedCol - 1) },
            newName
        };

        var response = await _transport.SendRequestAsync("textDocument/rename", @params, cts.Token).ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Object) return null;

        var edit = new LspWorkspaceEdit();
        if (response.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in changes.EnumerateObject())
            {
                var fileEdits = ParseTextEdits(prop.Value);
                if (fileEdits.Count > 0)
                {
                    edit.Changes[LspUriHelper.UriToPath(prop.Name)] = fileEdits;
                }
            }
        }
        else if (response.TryGetProperty("documentChanges", out var docChanges) && docChanges.ValueKind == JsonValueKind.Array)
        {
            foreach (var dc in docChanges.EnumerateArray())
            {
                if (dc.TryGetProperty("textDocument", out var td) &&
                    td.TryGetProperty("uri", out var uriProp) &&
                    dc.TryGetProperty("edits", out var editsProp))
                {
                    var fileEdits = ParseTextEdits(editsProp);
                    if (fileEdits.Count > 0)
                    {
                        edit.Changes[LspUriHelper.UriToPath(uriProp.GetString() ?? string.Empty)] = fileEdits;
                    }
                }
            }
        }

        return edit;
    }

    public async Task ShutdownAsync()
    {
        if (!IsInitialized) return;
        IsInitialized = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _transport.SendRequestAsync("shutdown", null, cts.Token).ConfigureAwait(false);
            await _transport.SendNotificationAsync("exit", null, cts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync().ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
        if (_process != null)
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                _process.Dispose();
            }
            catch { }
        }
    }

    private static object BuildTextDocPositionParams(string filePath, int oneBasedLine, int oneBasedCol) => new
    {
        textDocument = new { uri = LspUriHelper.PathToUri(filePath) },
        position = new { line = Math.Max(0, oneBasedLine - 1), character = Math.Max(0, oneBasedCol - 1) }
    };

    private void HandlePublishDiagnostics(JsonElement @params)
    {
        if (@params.ValueKind != JsonValueKind.Object) return;
        if (!@params.TryGetProperty("uri", out var uriProp)) return;
        string uri = uriProp.GetString() ?? string.Empty;
        string filePath = LspUriHelper.UriToPath(uri);

        var list = new List<LspDiagnostic>();
        if (@params.TryGetProperty("diagnostics", out var diags) && diags.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in diags.EnumerateArray())
            {
                var diag = new LspDiagnostic
                {
                    FilePath = filePath,
                    Range = ParseRange(d.TryGetProperty("range", out var r) ? r : default),
                    Severity = d.TryGetProperty("severity", out var sev) && sev.TryGetInt32(out int sVal)
                        ? (LspDiagnosticSeverity)Math.Clamp(sVal, 1, 4)
                        : LspDiagnosticSeverity.Error,
                    Source = d.TryGetProperty("source", out var src) ? src.GetString() ?? "LSP" : "LSP",
                    Message = d.TryGetProperty("message", out var msg) ? msg.GetString() ?? string.Empty : string.Empty,
                    Code = d.TryGetProperty("code", out var codeProp) ? codeProp.ToString() : string.Empty
                };
                list.Add(diag);
            }
        }

        DiagnosticsPublished?.Invoke(this, (uri, list));
    }

    private static void ParseLocations(JsonElement element, List<LspLocation> output)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryParseSingleLocation(element, out var loc)) output.Add(loc);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (TryParseSingleLocation(item, out var loc)) output.Add(loc);
            }
        }
    }

    private static bool TryParseSingleLocation(JsonElement item, out LspLocation location)
    {
        location = new LspLocation();
        if (item.ValueKind != JsonValueKind.Object) return false;

        if (item.TryGetProperty("uri", out var uri) && item.TryGetProperty("range", out var range))
        {
            location = new LspLocation { Uri = uri.GetString() ?? string.Empty, Range = ParseRange(range) };
            return !string.IsNullOrEmpty(location.Uri);
        }

        // LocationLink support
        if (item.TryGetProperty("targetUri", out var targetUri) &&
            (item.TryGetProperty("targetSelectionRange", out var tRange) || item.TryGetProperty("targetRange", out tRange)))
        {
            location = new LspLocation { Uri = targetUri.GetString() ?? string.Empty, Range = ParseRange(tRange) };
            return !string.IsNullOrEmpty(location.Uri);
        }

        return false;
    }

    private static LspRange ParseRange(JsonElement range)
    {
        if (range.ValueKind != JsonValueKind.Object) return new LspRange();
        return new LspRange
        {
            Start = ParsePosition(range.TryGetProperty("start", out var s) ? s : default),
            End = ParsePosition(range.TryGetProperty("end", out var e) ? e : default)
        };
    }

    private static LspPosition ParsePosition(JsonElement pos)
    {
        if (pos.ValueKind != JsonValueKind.Object) return new LspPosition();
        return new LspPosition
        {
            Line = pos.TryGetProperty("line", out var l) && l.TryGetInt32(out int lv) ? lv : 0,
            Character = pos.TryGetProperty("character", out var c) && c.TryGetInt32(out int cv) ? cv : 0
        };
    }

    private static List<LspTextEdit> ParseTextEdits(JsonElement editsElem)
    {
        var list = new List<LspTextEdit>();
        if (editsElem.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in editsElem.EnumerateArray())
        {
            list.Add(new LspTextEdit
            {
                Range = ParseRange(e.TryGetProperty("range", out var r) ? r : default),
                NewText = e.TryGetProperty("newText", out var nt) ? nt.GetString() ?? string.Empty : string.Empty
            });
        }
        return list;
    }

    private static string? ExtractHoverText(JsonElement contents)
    {
        if (contents.ValueKind == JsonValueKind.String)
            return contents.GetString();

        if (contents.ValueKind == JsonValueKind.Object && contents.TryGetProperty("value", out var val))
            return val.GetString();

        if (contents.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var entry in contents.EnumerateArray())
            {
                string? piece = ExtractHoverText(entry);
                if (!string.IsNullOrWhiteSpace(piece))
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(piece);
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        return null;
    }
}
