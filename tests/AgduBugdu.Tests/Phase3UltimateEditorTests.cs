using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgduBugdu.App.ViewModels.Tools;
using AgduBugdu.Core.Ai;
using AgduBugdu.Core.Lsp;
using AgduBugdu.Core.Tasks;
using AgduBugdu.Infrastructure.Ai;
using AgduBugdu.Infrastructure.Lsp;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgduBugdu.Tests;

public class Phase3UltimateEditorTests
{
    [Fact]
    public async Task LspClient_JsonRpcFramingAndProtocolCycle_WorksOverLiveStreams()
    {
        using var c2s = new ChannelStream();
        using var s2c = new ChannelStream();
        var serverRead = c2s;
        var serverWrite = s2c;

        var serverTask = Task.Run(async () =>
        {
            var frameReader = new BufferedLspFrameReader(serverRead);
            while (true)
            {
                string? frame = await frameReader.ReadFrameAsync();
                if (frame == null) break;

                using var doc = JsonDocument.Parse(frame);
                var root = doc.RootElement;
                string method = root.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
                bool hasId = root.TryGetProperty("id", out var idElem);

                if (method == "initialize" && hasId)
                {
                    await WriteLspFrameAsync(serverWrite, new { jsonrpc = "2.0", id = idElem.GetInt32(), result = new { capabilities = new { hoverProvider = true } } });
                }
                else if (method == "textDocument/didOpen")
                {
                    await WriteLspFrameAsync(serverWrite, new
                    {
                        jsonrpc = "2.0",
                        method = "textDocument/publishDiagnostics",
                        @params = new
                        {
                            uri = "file:///C:/repo/app.cs",
                            diagnostics = new[]
                            {
                                new
                                {
                                    range = new { start = new { line = 4, character = 2 }, end = new { line = 4, character = 10 } },
                                    severity = 1,
                                    source = "csharp-ls",
                                    message = "Undefined symbol 'foo'"
                                }
                            }
                        }
                    });
                }
                else if (method == "textDocument/definition" && hasId)
                {
                    await WriteLspFrameAsync(serverWrite, new
                    {
                        jsonrpc = "2.0",
                        id = idElem.GetInt32(),
                        result = new[] { new { uri = "file:///C:/repo/def.cs", range = new { start = new { line = 9, character = 4 }, end = new { line = 9, character = 7 } } } }
                    });
                }
                else if (method == "textDocument/hover" && hasId)
                {
                    await WriteLspFrameAsync(serverWrite, new
                    {
                        jsonrpc = "2.0",
                        id = idElem.GetInt32(),
                        result = new { contents = new { kind = "markdown", value = "int Count" } }
                    });
                }
                else if (method == "textDocument/completion" && hasId)
                {
                    await WriteLspFrameAsync(serverWrite, new
                    {
                        jsonrpc = "2.0",
                        id = idElem.GetInt32(),
                        result = new { items = new[] { new { label = "ToString", kind = 2, detail = "string object.ToString()" } } }
                    });
                }
                else if (method == "textDocument/rename" && hasId)
                {
                    await WriteLspFrameAsync(serverWrite, new
                    {
                        jsonrpc = "2.0",
                        id = idElem.GetInt32(),
                        result = new
                        {
                            changes = new Dictionary<string, object>
                            {
                                ["file:///C:/repo/app.cs"] = new[]
                                {
                                    new { range = new { start = new { line = 4, character = 2 }, end = new { line = 4, character = 5 } }, newText = "bar" }
                                }
                            }
                        }
                    });
                }
                else if (method == "shutdown" && hasId)
                {
                    await WriteLspFrameAsync(serverWrite, new { jsonrpc = "2.0", id = idElem.GetInt32(), result = (object?)null });
                }
                else if (method == "exit")
                {
                    break;
                }
            }
        });

        await using var client = new LspClient("csharp", s2c, c2s);
        var diagTcs = new TaskCompletionSource<List<LspDiagnostic>>();
        client.DiagnosticsPublished += (s, args) => diagTcs.TrySetResult(args.Diagnostics);

        Assert.True(await client.InitializeAsync(Environment.CurrentDirectory));
        await client.DidOpenAsync(@"C:\repo\app.cs", "csharp", "class A {}");

        var diags = await diagTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Single(diags);
        Assert.Equal("Undefined symbol 'foo'", diags[0].Message);
        Assert.Equal(5, diags[0].OneBasedLine);

        var defs = await client.GetDefinitionAsync(@"C:\repo\app.cs", 5, 3);
        Assert.Single(defs);
        Assert.Equal(9, defs[0].Range.Start.Line);

        string? hover = await client.GetHoverAsync(@"C:\repo\app.cs", 5, 3);
        Assert.Equal("int Count", hover);

        var comps = await client.GetCompletionsAsync(@"C:\repo\app.cs", 5, 3);
        Assert.Single(comps);
        Assert.Equal("ToString", comps[0].Label);

        var rename = await client.RenameSymbolAsync(@"C:\repo\app.cs", 5, 3, "bar");
        Assert.NotNull(rename);
        Assert.Single(rename!.Changes);

        await client.ShutdownAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AiService_MeaiPipeline_StreamingToolsCompactionAndValidation_Work()
    {
        // 1. Endpoint & validation checks across BYOK + Local + Antigravity providers
        Assert.Equal("https://openrouter.ai/api/v1", ChatClientFactory.ResolveOpenAiEndpoint(new AiSettings { Provider = AiProviderKind.OpenRouter, EndpointUrl = "" }));
        Assert.Equal("https://api.deepseek.com", ChatClientFactory.ResolveOpenAiEndpoint(new AiSettings { Provider = AiProviderKind.DeepSeek, EndpointUrl = "" }));
        Assert.Contains("API key is required", ChatClientFactory.ValidateSettings(new AiSettings { Provider = AiProviderKind.Gemini, ModelName = "gemini-2.5-flash", ApiKey = "" }));
        Assert.Contains("API key is required", ChatClientFactory.ValidateSettings(new AiSettings { Provider = AiProviderKind.OpenRouter, ModelName = "anthropic/claude-sonnet-4", ApiKey = "" }));
        Assert.Null(ChatClientFactory.ValidateSettings(new AiSettings { Provider = AiProviderKind.Ollama, EndpointUrl = "http://localhost:11434", ModelName = "qwen2.5-coder:7b" }));
        Assert.Null(ChatClientFactory.ValidateSettings(new AiSettings { Provider = AiProviderKind.AntigravityAcp }));

        string wsDir = Path.Combine(Path.GetTempPath(), $"agdu_ai_ws_{Guid.NewGuid():N}");
        Directory.CreateDirectory(wsDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(wsDir, "Program.cs"), "// hello from workspace\nreturn 42;");

            var toolCallingClient = new RecordingChatClient(wsDir);
            using var ai = new AiService(_ => toolCallingClient);

            // 2. Streaming + FunctionInvocation tool loop against WorkspaceAiTools
            var streamedChunks = new List<string>();
            var toolEvents = new List<string>();
            var tools = new WorkspaceAiTools(() => wsDir).CreateTools();

            var streamResp = await ai.ChatStreamAsync(
                new AiSettings { Provider = AiProviderKind.OpenAi, ModelName = "gpt-4o", ApiKey = "sk-test", EnableWorkspaceTools = true, EnableAutoCompaction = false },
                new[] { new AiChatMessage { Role = "user", Content = "Read Program.cs" } },
                tools,
                onTextDelta: delta => streamedChunks.Add(delta),
                onToolStatus: status => toolEvents.Add(status));

            Assert.True(streamResp.Success, streamResp.ErrorMessage);
            Assert.Contains("42", streamResp.Content);
            Assert.NotEmpty(streamedChunks);
            Assert.Contains(toolCallingClient.ObservedToolResults, r => r.Contains("hello from workspace"));

            // 3. Inline edit strips markdown fences cleanly
            var editResp = await ai.EditCodeAsync(
                new AiSettings { Provider = AiProviderKind.DeepSeek, ModelName = "deepseek-chat", ApiKey = "ds-key" },
                "test.cs", "return 0;", "return 42");
            Assert.True(editResp.Success);
            Assert.DoesNotContain("```", editResp.Content);

            // 4. Context compaction reduces long history cleanly
            var longHistory = new List<AiChatMessage>();
            for (int i = 0; i < 16; i++)
            {
                longHistory.Add(new AiChatMessage { Role = i % 2 == 0 ? "user" : "assistant", Content = $"Message #{i} discussing codebase architecture and refactoring." });
            }
            var compacted = await ai.CompactHistoryAsync(
                new AiSettings { Provider = AiProviderKind.OpenAi, ModelName = "gpt-4o", ApiKey = "sk-test", CompactionTargetMessages = 6 },
                longHistory);
            Assert.True(compacted.Count < longHistory.Count);
        }
        finally
        {
            try { Directory.Delete(wsDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TokenBudgetManager_And_WorkspaceAiTools_WorkSafely()
    {
        int tok = TokenBudgetManager.CountTokens("public static void Main(string[] args) { }", "gpt-4o");
        Assert.InRange(tok, 5, 30);

        var msgs = new[]
        {
            new AiChatMessage { Role = "user", Content = string.Concat(System.Linq.Enumerable.Repeat("public async Task<int> ComputeAsync(int x) => x + 1;\n", 180)) }
        };
        Assert.True(TokenBudgetManager.ShouldCompact(msgs, new AiSettings { EnableAutoCompaction = true, MaxContextTokens = 2048 }));
        Assert.False(TokenBudgetManager.ShouldCompact(msgs, new AiSettings { EnableAutoCompaction = false, MaxContextTokens = 2048 }));

        string wsDir = Path.Combine(Path.GetTempPath(), $"agdu_tools_{Guid.NewGuid():N}");
        Directory.CreateDirectory(wsDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(wsDir, "notes.txt"), "line1\nneedle target\nline3");
            var tools = new WorkspaceAiTools(
                () => wsDir,
                () => new[]
                {
                    new LspDiagnostic
                    {
                        FilePath = "notes.txt",
                        Severity = LspDiagnosticSeverity.Warning,
                        Message = "Sample warning",
                        Range = new LspRange { Start = new LspPosition { Line = 1, Character = 0 } }
                    }
                });

            string readOk = await tools.ReadWorkspaceFileAsync("notes.txt", 1, 10);
            Assert.Contains("needle target", readOk);

            string traversalBlocked = await tools.ReadWorkspaceFileAsync("../../etc/passwd", 1, 10);
            Assert.Contains("path escapes", traversalBlocked);

            string files = tools.ListWorkspaceFiles();
            Assert.Contains("notes.txt", files);

            string search = await tools.SearchWorkspaceAsync("needle");
            Assert.Contains("notes.txt:2", search);

            string diags = tools.GetDiagnostics();
            Assert.Contains("Sample warning", diags);
        }
        finally
        {
            try { Directory.Delete(wsDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AntigravityAcpClient_FullNdjsonProtocolCycle_WorksOverStreams()
    {
        // CLI detection helpers
        var missing = AntigravityAcpClient.DetectAgyInstallation(Path.Combine(Path.GetTempPath(), $"nonexistent_agy_{Guid.NewGuid():N}.exe"));
        Assert.False(string.IsNullOrWhiteSpace(missing.PrimaryInstallCommand));
        Assert.False(string.IsNullOrWhiteSpace(missing.SetupInstructions));

        string fakeAgyFile = Path.GetTempFileName();
        try
        {
            var detected = AntigravityAcpClient.DetectAgyInstallation(fakeAgyFile);
            Assert.True(detected.IsInstalled);
            Assert.Equal(Path.GetFullPath(fakeAgyFile), detected.ExecutablePath);
        }
        finally
        {
            try { File.Delete(fakeAgyFile); } catch { }
        }

        // Full NDJSON JSON-RPC 2.0 ACP handshake + streaming prompt + permission callback
        using var c2a = new ChannelStream();
        using var a2c = new ChannelStream();

        var agentTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(c2a, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(a2c, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

            while (true)
            {
                string? line = await reader.ReadLineAsync();
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string method = root.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
                bool hasId = root.TryGetProperty("id", out var idElem);

                if (method == "initialize" && hasId)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = idElem.GetInt32(),
                        result = new { protocolVersion = 1, agentInfo = new { name = "agy-test", title = "Antigravity CLI" } }
                    }));
                }
                else if (method == "session/new" && hasId)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = idElem.GetInt32(),
                        result = new { sessionId = "sess_123" }
                    }));
                }
                else if (method == "session/prompt" && hasId)
                {
                    int promptReqId = idElem.GetInt32();

                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        method = "session/update",
                        @params = new { update = new { sessionUpdate = "agent_thought_chunk", content = new { type = "text", text = "Analyzing file..." } } }
                    }));
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        method = "session/update",
                        @params = new { update = new { sessionUpdate = "tool_call", title = "read_file", status = "running" } }
                    }));
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = 999,
                        method = "session/request_permission",
                        @params = new { options = new[] { new { optionId = "allow_once", kind = "allow_once" } } }
                    }));

                    // Wait for client's permission response line
                    string? permLine = await reader.ReadLineAsync();
                    Assert.NotNull(permLine);
                    Assert.Contains("allow_once", permLine);

                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        method = "session/update",
                        @params = new { update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "Hello from Antigravity!" } } }
                    }));
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = promptReqId,
                        result = new { stopReason = "end_turn" }
                    }));
                    break;
                }
            }
        });

        await using var client = new AntigravityAcpClient(a2c, c2a);
        bool initOk = await client.InitializeAndStartSessionAsync(Environment.CurrentDirectory);
        Assert.True(initOk);
        Assert.Equal("Antigravity CLI", client.AgentTitle);
        Assert.Equal("sess_123", client.ActiveSessionId);

        var chunks = new List<string>();
        var thoughts = new List<string>();
        var tools = new List<string>();

        using var promptTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var resp = await client.SendPromptAsync(
            "Explain code",
            onTextDelta: d => chunks.Add(d),
            onThoughtDelta: t => thoughts.Add(t),
            onToolEvent: e => tools.Add(e),
            ct: promptTimeoutCts.Token);

        Assert.True(resp.Success, resp.ErrorMessage);
        Assert.Equal("Hello from Antigravity!", resp.Content);
        Assert.Contains("Analyzing file...", thoughts);
        Assert.Contains(tools, t => t.Contains("read_file"));

        await agentTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AiChatToolViewModel_AntigravityMissingAndReload_UpdatesSetupCard()
    {
        bool installed = false;
        var settings = new AiSettings { Provider = AiProviderKind.AntigravityAcp };

        using var vm = new AiChatToolViewModel(new AiService(_ => new RecordingChatClient(null)))
        {
            GetSettingsFunc = () => settings,
            DetectAgyFunc = _ => installed
                ? new AgyInstallStatus
                {
                    IsInstalled = true,
                    ExecutablePath = @"C:\tools\agy.exe",
                    StatusSummary = "Installed"
                }
                : new AgyInstallStatus
                {
                    IsInstalled = false,
                    StatusSummary = "Not installed",
                    PrimaryInstallCommand = "winget install -e --id Google.AntigravityCLI",
                    AlternateInstallCommand = "irm https://antigravity.google/cli/install.ps1 | iex",
                    SetupInstructions = "Install and run agy."
                }
        };

        vm.RefreshProviderBadge();
        Assert.True(vm.IsAntigravityMode);
        Assert.True(vm.ShowAntigravitySetupCard);
        Assert.Contains("Not Detected", vm.ProviderSummary);

        // Reload while still missing keeps card visible with updated headline
        await vm.ReloadAntigravityCommand.ExecuteAsync(null);
        Assert.True(vm.ShowAntigravitySetupCard);
        Assert.Contains("Still Not Found", vm.AgySetupHeadline);

        // Once CLI is detected, RefreshProviderBadge clears the missing card cleanly
        installed = true;
        vm.RefreshProviderBadge();
        Assert.False(vm.ShowAntigravitySetupCard);
        Assert.Contains("Ready", vm.ProviderSummary);
    }

    [Fact]
    public void WorkspaceTaskEngine_DiscoversProjectTasksAndParsesCompilerDiagnostics()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"agdu_tasks_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "App.sln"), "");
            File.WriteAllText(Path.Combine(tempDir, "package.json"), "{\"scripts\":{\"dev\":\"vite\",\"test\":\"vitest\"}}");
            File.WriteAllText(Path.Combine(tempDir, "Makefile"), "build:\n\techo build\n");

            var tasks = WorkspaceTaskEngine.DiscoverTasks(tempDir);
            Assert.Contains(tasks, t => t.Command == "dotnet" && t.Arguments == "build");
            Assert.Contains(tasks, t => t.Name == "npm: dev");
            Assert.Contains(tasks, t => t.Name == "make: build");

            string compilerOut =
                "src/Program.cs(14,9): error CS1002: ; expected\n" +
                "main.cpp:8:3: warning: unused variable 'x'\n";

            var diags = WorkspaceTaskEngine.ParseCompilerDiagnostics(compilerOut, tempDir);
            Assert.Equal(2, diags.Count);
            Assert.Equal(LspDiagnosticSeverity.Error, diags[0].Severity);
            Assert.Equal(14, diags[0].OneBasedLine);
            Assert.Equal(9, diags[0].OneBasedColumn);
            Assert.Equal(LspDiagnosticSeverity.Warning, diags[1].Severity);
            Assert.Equal(8, diags[1].OneBasedLine);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class RecordingChatClient : IChatClient
    {
        private readonly string? _workspaceDir;
        public List<string> ObservedToolResults { get; } = new();

        public RecordingChatClient(string? workspaceDir)
        {
            _workspaceDir = workspaceDir;
        }

        public ChatClientMetadata Metadata => new("recording-test");

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "```csharp\nreturn 42;\n```")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();

            bool sawToolResult = false;
            foreach (var msg in messages)
            {
                foreach (var item in msg.Contents)
                {
                    if (item is FunctionResultContent frc)
                    {
                        sawToolResult = true;
                        ObservedToolResults.Add(frc.Result?.ToString() ?? string.Empty);
                    }
                }
            }

            if (!sawToolResult && options?.Tools != null && options.Tools.Count > 0 && _workspaceDir != null)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, new AIContent[]
                {
                    new FunctionCallContent("call_1", "read_workspace_file", new Dictionary<string, object?>
                    {
                        ["relativePath"] = "Program.cs",
                        ["startLine"] = 1,
                        ["maxLines"] = 20
                    })
                });
                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "Workspace file returns ");
            yield return new ChatResponseUpdate(ChatRole.Assistant, "42.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class BufferedLspFrameReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buf = new byte[8192];
        private int _pos;
        private int _len;

        public BufferedLspFrameReader(Stream stream) => _stream = stream;

        private async Task<int> ReadByteAsync()
        {
            if (_pos >= _len)
            {
                _pos = 0;
                _len = await _stream.ReadAsync(_buf, 0, _buf.Length).ConfigureAwait(false);
                if (_len <= 0) return -1;
            }
            return _buf[_pos++];
        }

        public async Task<string?> ReadFrameAsync()
        {
            int contentLen = -1;
            var line = new List<byte>(64);
            while (true)
            {
                line.Clear();
                while (true)
                {
                    int b = await ReadByteAsync().ConfigureAwait(false);
                    if (b < 0) return null;
                    if (b == '\n') break;
                    if (b != '\r') line.Add((byte)b);
                }
                if (line.Count == 0 && contentLen >= 0) break;
                string hdr = Encoding.ASCII.GetString(line.ToArray());
                if (hdr.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(hdr.Substring(15).Trim(), out contentLen);
            }

            byte[] payload = new byte[contentLen];
            int read = 0;
            while (read < contentLen)
            {
                if (_pos < _len)
                {
                    int copy = Math.Min(contentLen - read, _len - _pos);
                    Buffer.BlockCopy(_buf, _pos, payload, read, copy);
                    _pos += copy;
                    read += copy;
                    continue;
                }

                int n = await _stream.ReadAsync(payload, read, contentLen - read).ConfigureAwait(false);
                if (n <= 0) return null;
                read += n;
            }
            return Encoding.UTF8.GetString(payload);
        }
    }

    private static async Task WriteLspFrameAsync(Stream stream, object payload)
    {
        byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        byte[] hdr = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await stream.WriteAsync(hdr);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private sealed class ChannelStream : Stream
    {
        private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            _channel.Writer.TryWrite(copy);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var copy = buffer.ToArray();
            if (copy.Length > 0) _channel.Writer.TryWrite(copy);
            return ValueTask.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_current == null || _pos >= _current.Length)
            {
                if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
                if (_channel.Reader.TryRead(out var chunk))
                {
                    _current = chunk;
                    _pos = 0;
                }
            }

            int toCopy = Math.Min(buffer.Length, _current.Length - _pos);
            _current.AsMemory(_pos, toCopy).CopyTo(buffer);
            _pos += toCopy;
            return toCopy;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _channel.Writer.TryComplete();
            base.Dispose(disposing);
        }
    }
}
