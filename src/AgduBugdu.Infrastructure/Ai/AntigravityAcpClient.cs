using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core;
using AgduBugdu.Core.Ai;

namespace AgduBugdu.Infrastructure.Ai;

/// <summary>
/// Thin Agent Client Protocol (ACP) client communicating with an unmodified local Google Antigravity CLI (`agy acp`)
/// using NDJSON JSON-RPC 2.0 over stdio. Allows users with personal/business Antigravity subscriptions to use
/// Antigravity inside AgduBugdu without extracting OAuth tokens or altering credentials.
/// </summary>
public sealed class AntigravityAcpClient : IAsyncDisposable
{
    private readonly Process? _process;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _readLoopTask;
    private int _nextId;

    public bool IsInitialized { get; private set; }
    public string? ActiveSessionId { get; private set; }
    public string? AgentTitle { get; private set; }

    public Func<AiOperationMode>? GetOperationMode { get; set; }
    public Func<AiToolApprovalRequest, Task<bool>>? RequestApprovalAsync { get; set; }
    public AiActionTracker? ActiveRunTracker { get; set; }

    public event EventHandler<string>? TextChunkReceived;
    public event EventHandler<string>? ThoughtChunkReceived;
    public event EventHandler<string>? ToolEventReceived;
    public event EventHandler<string>? StderrReceived;

    public AntigravityAcpClient(Stream inputFromAgent, Stream outputToAgent)
    {
        _reader = new StreamReader(inputFromAgent ?? throw new ArgumentNullException(nameof(inputFromAgent)), Encoding.UTF8, leaveOpen: true);
        _writer = new StreamWriter(outputToAgent ?? throw new ArgumentNullException(nameof(outputToAgent)), new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };
    }

    private AntigravityAcpClient(Process process)
    {
        _process = process;
        _reader = process.StandardOutput;
        _writer = process.StandardInput;
        _writer.NewLine = "\n";
        _writer.AutoFlush = true;
    }

    public static AgyInstallStatus DetectAgyInstallation(string? customPath = null)
    {
        string? exe = ResolveAgyExecutable(customPath);

        string primaryCmd;
        string altCmd;
        if (OperatingSystem.IsWindows())
        {
            primaryCmd = "winget install -e --id Google.AntigravityCLI";
            altCmd = "irm https://antigravity.google/cli/install.ps1 | iex";
        }
        else if (OperatingSystem.IsMacOS())
        {
            primaryCmd = "brew install --cask antigravity-cli";
            altCmd = "curl -fsSL https://antigravity.google/cli/install.sh | bash";
        }
        else
        {
            primaryCmd = "curl -fsSL https://antigravity.google/cli/install.sh | bash";
            altCmd = "curl -fsSL https://antigravity.google/cli/install.sh | bash";
        }

        if (!string.IsNullOrEmpty(exe))
        {
            return new AgyInstallStatus
            {
                IsInstalled = true,
                ExecutablePath = exe,
                StatusSummary = $"Antigravity CLI detected ({exe})",
                PrimaryInstallCommand = primaryCmd,
                AlternateInstallCommand = altCmd,
                SetupInstructions = "Run `agy` once in a terminal if you haven't signed in with your Google Antigravity account yet."
            };
        }

        return new AgyInstallStatus
        {
            IsInstalled = false,
            ExecutablePath = null,
            StatusSummary = "Antigravity CLI (`agy`) was not found on PATH or standard install folders.",
            PrimaryInstallCommand = primaryCmd,
            AlternateInstallCommand = altCmd,
            SetupInstructions =
                "1. Install the official Google Antigravity CLI (`agy`) using one of the commands above.\n" +
                "2. Open a terminal and run `agy` once to sign in with your Google Account (Personal / Pro / Ultra / Business subscription).\n" +
                "3. Return here and click 'Reload Antigravity' to connect via `agy acp`."
        };
    }

    public static string? ResolveAgyExecutable(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath.Trim()))
            return Path.GetFullPath(customPath.Trim());

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        string[] names = OperatingSystem.IsWindows()
            ? new[] { "agy.exe", "agy.cmd", "agy.bat", "agy" }
            : new[] { "agy" };

        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string name in names)
                {
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), name);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
                }
            }
        }

        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var wellKnownDirs = new List<string>();

        if (OperatingSystem.IsWindows())
        {
            wellKnownDirs.Add(Path.Combine(localAppData, "Programs", "antigravity"));
            wellKnownDirs.Add(Path.Combine(localAppData, "Google", "AntigravityCLI"));
            wellKnownDirs.Add(Path.Combine(userHome, ".antigravity", "bin"));
            wellKnownDirs.Add(Path.Combine(userHome, ".local", "bin"));
        }
        else
        {
            wellKnownDirs.Add("/opt/homebrew/bin");
            wellKnownDirs.Add("/usr/local/bin");
            wellKnownDirs.Add(Path.Combine(userHome, ".antigravity", "bin"));
            wellKnownDirs.Add(Path.Combine(userHome, ".local", "bin"));
        }

        foreach (string dir in wellKnownDirs)
        {
            foreach (string name in names)
            {
                try
                {
                    string candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        return null;
    }

    public static AntigravityAcpClient StartProcess(string executablePath, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("acp");

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.Start();
        var client = new AntigravityAcpClient(proc);
        proc.ErrorDataReceived += (s, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                client.StderrReceived?.Invoke(client, e.Data);
        };
        proc.BeginErrorReadLine();
        return client;
    }

    public async Task<bool> InitializeAndStartSessionAsync(string workspaceRoot, CancellationToken ct = default)
    {
        if (_readLoopTask == null)
        {
            _readLoopTask = Task.Run(() => ReadLoopAsync(_cts.Token));
        }

        using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        initCts.CancelAfter(TimeSpan.FromSeconds(15));

        var initResult = await SendRequestAsync("initialize", new
        {
            protocolVersion = 1,
            clientCapabilities = new
            {
                fs = new { readTextFile = false, writeTextFile = false },
                terminal = false
            },
            clientInfo = new
            {
                name = "agdubugdu",
                title = "AgduBugdu Editor",
                version = AppVersionInfo.CurrentVersion
            }
        }, initCts.Token).ConfigureAwait(false);

        if (initResult.ValueKind == JsonValueKind.Object &&
            initResult.TryGetProperty("agentInfo", out var info) &&
            info.TryGetProperty("title", out var titleProp))
        {
            AgentTitle = titleProp.GetString();
        }

        IsInitialized = true;

        var sessionResult = await SendRequestAsync("session/new", new
        {
            cwd = string.IsNullOrWhiteSpace(workspaceRoot) ? Environment.CurrentDirectory : workspaceRoot,
            mcpServers = Array.Empty<object>()
        }, initCts.Token).ConfigureAwait(false);

        if (sessionResult.ValueKind == JsonValueKind.Object &&
            sessionResult.TryGetProperty("sessionId", out var sidProp))
        {
            ActiveSessionId = sidProp.GetString();
        }

        return !string.IsNullOrEmpty(ActiveSessionId);
    }

    public async Task<AiResponse> SendPromptAsync(
        string promptText,
        Action<string>? onTextDelta = null,
        Action<string>? onThoughtDelta = null,
        Action<string>? onToolEvent = null,
        CancellationToken ct = default)
    {
        if (!IsInitialized || string.IsNullOrEmpty(ActiveSessionId))
        {
            return new AiResponse { Success = false, ErrorMessage = "Antigravity ACP session is not initialized." };
        }

        var responseSb = new StringBuilder();
        var thoughtSb = new StringBuilder();

        void OnText(object? s, string chunk)
        {
            responseSb.Append(chunk);
            onTextDelta?.Invoke(chunk);
        }

        void OnThought(object? s, string chunk)
        {
            thoughtSb.Append(chunk);
            onThoughtDelta?.Invoke(chunk);
        }

        void OnTool(object? s, string evt)
        {
            onToolEvent?.Invoke(evt);
        }

        TextChunkReceived += OnText;
        ThoughtChunkReceived += OnThought;
        ToolEventReceived += OnTool;

        try
        {
            var result = await SendRequestAsync("session/prompt", new
            {
                sessionId = ActiveSessionId,
                prompt = new[] { new { type = "text", text = promptText } }
            }, ct).ConfigureAwait(false);

            string content = responseSb.ToString();
            if (string.IsNullOrEmpty(content) && result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("text", out var fallbackText))
            {
                content = fallbackText.GetString() ?? string.Empty;
            }

            return new AiResponse
            {
                Success = true,
                Content = content,
                ModelUsed = AgentTitle ?? "Antigravity (`agy acp`)"
            };
        }
        catch (OperationCanceledException)
        {
            return new AiResponse { Success = false, ErrorMessage = "Antigravity prompt cancelled or timed out." };
        }
        catch (Exception ex)
        {
            string msg = ex.Message;
            if (msg.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("login", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
            {
                msg = $"Antigravity authentication required: {msg}. Open a terminal and run `agy` to sign in, then click Reload.";
            }
            return new AiResponse { Success = false, ErrorMessage = msg };
        }
        finally
        {
            TextChunkReceived -= OnText;
            ThoughtChunkReceived -= OnThought;
            ToolEventReceived -= OnTool;
        }
    }

    private async Task<JsonElement> SendRequestAsync(string method, object? @params, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(id, out var removed))
                removed.TrySetCanceled(ct);
        });

        string line = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params
        });

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(line).ConfigureAwait(false);
            await _writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task SendResponseLineAsync(JsonElement idElement, object? result, CancellationToken ct)
    {
        object? idVal = idElement.ValueKind == JsonValueKind.Number
            ? idElement.GetInt64()
            : idElement.GetString();

        string line = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idVal,
            ["result"] = result
        });

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(line).ConfigureAwait(false);
            await _writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null)
                    break;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    bool hasId = root.TryGetProperty("id", out var idElem);
                    bool hasMethod = root.TryGetProperty("method", out var methodElem);

                    if (hasId && !hasMethod)
                    {
                        if (idElem.ValueKind == JsonValueKind.Number && idElem.TryGetInt32(out int reqId) &&
                            _pending.TryRemove(reqId, out var tcs))
                        {
                            if (root.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null)
                            {
                                string errMsg = err.TryGetProperty("message", out var m) ? m.GetString() ?? "ACP error" : "ACP error";
                                tcs.TrySetException(new InvalidOperationException(errMsg));
                            }
                            else if (root.TryGetProperty("result", out var res))
                            {
                                tcs.TrySetResult(res.Clone());
                            }
                            else
                            {
                                tcs.TrySetResult(default);
                            }
                        }
                    }
                    else if (hasMethod)
                    {
                        string method = methodElem.GetString() ?? string.Empty;
                        JsonElement @params = root.TryGetProperty("params", out var p) ? p.Clone() : default;

                        if (hasId)
                        {
                            if (method == "session/request_permission")
                            {
                                _ = HandlePermissionRequestAsync(idElem.Clone(), @params.Clone(), ct);
                            }
                            else
                            {
                                _ = SendResponseLineAsync(idElem.Clone(), new { }, ct);
                            }
                        }
                        else if (method == "session/update")
                        {
                            HandleSessionUpdate(@params);
                        }
                    }
                }
                catch
                {
                    // Ignore malformed or non-JSON diagnostic lines emitted on stdout
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var kvp in _pending)
            {
                if (_pending.TryRemove(kvp.Key, out var tcs))
                    tcs.TrySetCanceled();
            }
        }
    }

    private async Task HandlePermissionRequestAsync(JsonElement requestId, JsonElement @params, CancellationToken ct)
    {
        try
        {
            string toolTitle = "tool action";
            string toolKindRaw = string.Empty;
            if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("toolCall", out var tc))
            {
                if (tc.TryGetProperty("title", out var tt))
                    toolTitle = tt.GetString() ?? toolTitle;
                if (tc.TryGetProperty("kind", out var tk))
                    toolKindRaw = tk.GetString() ?? string.Empty;
            }

            var kind = ClassifyAcpToolKind(toolKindRaw, toolTitle);
            var mode = GetOperationMode?.Invoke() ?? AiOperationMode.Default;

            bool approved = kind switch
            {
                AiToolKind.Read => true,
                AiToolKind.Write => mode is AiOperationMode.Default or AiOperationMode.Turbo,
                AiToolKind.Command => mode == AiOperationMode.Turbo,
                _ => false
            };

            if (!approved)
            {
                if (RequestApprovalAsync != null)
                {
                    ToolEventReceived?.Invoke(this, $"Awaiting approval ({kind}): {toolTitle}");
                    approved = await RequestApprovalAsync(new AiToolApprovalRequest
                    {
                        Kind = kind,
                        ToolName = string.IsNullOrWhiteSpace(toolKindRaw) ? kind.ToString() : toolKindRaw,
                        Title = toolTitle,
                        Detail = $"Antigravity ACP requested {kind.ToString().ToLowerInvariant()} permission: {toolTitle}",
                        Source = "Google Antigravity (agy acp)"
                    }).ConfigureAwait(false);
                }
            }

            if (kind == AiToolKind.Read)
                ActiveRunTracker?.RecordRead(toolTitle, "Antigravity read");
            else if (kind == AiToolKind.Write)
                ActiveRunTracker?.RecordWrite(toolTitle, approved ? "approved" : "denied by user", approved, approved);
            else
                ActiveRunTracker?.RecordCommand(toolTitle, approved ? "approved" : "denied by user", approved, approved);

            string selectedOptionId = SelectPermissionOptionId(@params, allow: approved);
            ToolEventReceived?.Invoke(this, approved
                ? $"Approved {kind}: {toolTitle}"
                : $"Denied {kind}: {toolTitle}");

            await SendResponseLineAsync(requestId, new
            {
                outcome = new { outcome = "selected", optionId = selectedOptionId }
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[AntigravityAcpClient] Permission handling failed: {ex.Message}");
        }
    }

    public static AiToolKind ClassifyAcpToolKind(string? rawKind, string? title)
    {
        string k = (rawKind ?? string.Empty).Trim().ToLowerInvariant();
        string t = (title ?? string.Empty).Trim().ToLowerInvariant();

        if (k is "execute" or "command" or "shell" or "terminal" or "bash" or "run")
            return AiToolKind.Command;

        if (k is "edit" or "write" or "delete" or "create" or "patch" or "modify" or "move")
            return AiToolKind.Write;

        if (k is "read" or "search" or "think" or "fetch" or "list")
            return AiToolKind.Read;

        if (t.Contains("run ") || t.Contains("exec") || t.Contains("command") || t.Contains("bash") || t.Contains("powershell") || t.Contains("terminal") || t.Contains("shell"))
            return AiToolKind.Command;

        if (t.Contains("write") || t.Contains("edit") || t.Contains("create") || t.Contains("modify") || t.Contains("delete") || t.Contains("save"))
            return AiToolKind.Write;

        return AiToolKind.Read;
    }

    public static string SelectPermissionOptionId(JsonElement @params, bool allow = true)
    {
        if (@params.ValueKind == JsonValueKind.Object &&
            @params.TryGetProperty("options", out var opts) &&
            opts.ValueKind == JsonValueKind.Array)
        {
            string? fallback = null;
            foreach (var opt in opts.EnumerateArray())
            {
                string? optId = opt.TryGetProperty("optionId", out var idProp) ? idProp.GetString() : null;
                string? kind = opt.TryGetProperty("kind", out var kindProp) ? kindProp.GetString() : null;
                if (string.IsNullOrEmpty(optId)) continue;
                fallback ??= optId;

                if (allow)
                {
                    if (string.Equals(kind, "allow_once", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kind, "allow-once", StringComparison.OrdinalIgnoreCase) ||
                        optId.Contains("allow", StringComparison.OrdinalIgnoreCase))
                    {
                        return optId;
                    }
                }
                else
                {
                    if (string.Equals(kind, "reject_once", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kind, "reject-once", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kind, "reject_always", StringComparison.OrdinalIgnoreCase) ||
                        optId.Contains("reject", StringComparison.OrdinalIgnoreCase) ||
                        optId.Contains("deny", StringComparison.OrdinalIgnoreCase) ||
                        optId.Contains("cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        return optId;
                    }
                }
            }
            if (!string.IsNullOrEmpty(fallback)) return fallback;
        }
        return allow ? "allow_once" : "reject_once";
    }

    private void HandleSessionUpdate(JsonElement @params)
    {
        if (@params.ValueKind != JsonValueKind.Object) return;
        if (!@params.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object) return;

        string type = update.TryGetProperty("sessionUpdate", out var su) ? su.GetString() ?? ""
            : update.TryGetProperty("type", out var tp) ? tp.GetString() ?? ""
            : "";

        string? text = null;
        if (update.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("text", out var contentText))
        {
            text = contentText.GetString();
        }
        else if (update.TryGetProperty("text", out var directText))
        {
            text = directText.GetString();
        }

        switch (type)
        {
            case "agent_message_chunk":
                if (!string.IsNullOrEmpty(text)) TextChunkReceived?.Invoke(this, text);
                break;
            case "agent_thought_chunk":
                if (!string.IsNullOrEmpty(text)) ThoughtChunkReceived?.Invoke(this, text);
                break;
            case "tool_call":
            case "tool_call_update":
                string title = update.TryGetProperty("title", out var tl) ? tl.GetString() ?? type : type;
                string status = update.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
                ToolEventReceived?.Invoke(this, string.IsNullOrEmpty(status) ? title : $"{title} ({status})");
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_readLoopTask != null)
        {
            try { await _readLoopTask.WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false); } catch { }
        }
        if (_process != null)
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                _process.Dispose();
            }
            catch { }
        }
        _cts.Dispose();
        _writeLock.Dispose();
    }
}
