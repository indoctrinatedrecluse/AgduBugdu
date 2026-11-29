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
using AgduBugdu.Core.Ai;
using AgduBugdu.Core.Lsp;
using AgduBugdu.Core.Tasks;
using AgduBugdu.Infrastructure.Ai;
using AgduBugdu.Infrastructure.Lsp;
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
            while (true)
            {
                string? frame = await ReadLspFrameAsync(serverRead);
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

        var diags = await diagTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AiService_AllProvidersFormatAndParseCorrectly()
    {
        var handler = new RecordingHttpHandler();
        using var ai = new AiService(handler);

        // 1. Ollama chat & model list
        handler.NextResponse = "{\"message\":{\"content\":\"```csharp\\nreturn 42;\\n```\"}}";
        var ollamaResp = await ai.EditCodeAsync(
            new AiSettings { Provider = AiProviderKind.Ollama, EndpointUrl = "http://localhost:11434", ModelName = "qwen2.5" },
            "test.cs", "return 0;", "return 42");
        Assert.True(ollamaResp.Success);
        Assert.Equal("return 42;", ollamaResp.Content);
        Assert.EndsWith("/api/chat", handler.LastUri);

        handler.NextResponse = "{\"models\":[{\"name\":\"qwen2.5-coder:7b\"},{\"name\":\"llama3.2\"}]}";
        var (ok, models, _) = await ai.ListModelsAsync(new AiSettings { Provider = AiProviderKind.Ollama, EndpointUrl = "http://localhost:11434" });
        Assert.True(ok);
        Assert.Equal(2, models.Count);

        // 2. OpenAI-Compatible
        handler.NextResponse = "{\"choices\":[{\"message\":{\"content\":\"openai reply\"}}]}";
        var openAiResp = await ai.ChatAsync(
            new AiSettings { Provider = AiProviderKind.OpenAiCompatible, EndpointUrl = "https://api.example.com", ModelName = "gpt-4o", ApiKey = "sk-test" },
            new[] { new AiChatMessage { Role = "user", Content = "hi" } });
        Assert.True(openAiResp.Success);
        Assert.Equal("openai reply", openAiResp.Content);
        Assert.Equal("Bearer sk-test", handler.LastAuthHeader);

        // 3. Anthropic
        handler.NextResponse = "{\"content\":[{\"text\":\"claude reply\"}]}";
        var claudeResp = await ai.ChatAsync(
            new AiSettings { Provider = AiProviderKind.Anthropic, ModelName = "claude-3-5-sonnet", ApiKey = "ant-key" },
            new[] { new AiChatMessage { Role = "user", Content = "hi" } });
        Assert.True(claudeResp.Success);
        Assert.Equal("claude reply", claudeResp.Content);

        // 4. Gemini (also validate missing key handling)
        var missingKeyResp = await ai.ChatAsync(
            new AiSettings { Provider = AiProviderKind.Gemini, ModelName = "gemini-2.5-flash", ApiKey = "" },
            new[] { new AiChatMessage { Role = "user", Content = "hi" } });
        Assert.False(missingKeyResp.Success);
        Assert.Contains("API key is required", missingKeyResp.ErrorMessage);

        handler.NextResponse = "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"gemini reply\"}]}}]}";
        var geminiResp = await ai.ChatAsync(
            new AiSettings { Provider = AiProviderKind.Gemini, ModelName = "gemini-2.5-flash", ApiKey = "gem-key" },
            new[] { new AiChatMessage { Role = "user", Content = "hi" } });
        Assert.True(geminiResp.Success);
        Assert.Equal("gemini reply", geminiResp.Content);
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

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public string NextResponse { get; set; } = "{}";
        public string LastUri { get; private set; } = string.Empty;
        public string? LastAuthHeader { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri?.ToString() ?? string.Empty;
            LastAuthHeader = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(NextResponse, Encoding.UTF8, "application/json")
            });
        }
    }

    private static async Task<string?> ReadLspFrameAsync(Stream stream)
    {
        int len = -1;
        var line = new List<byte>();
        var single = new byte[1];
        while (true)
        {
            line.Clear();
            while (true)
            {
                int n = await stream.ReadAsync(single, 0, 1);
                if (n <= 0) return null;
                if (single[0] == (byte)'\n') break;
                if (single[0] != (byte)'\r') line.Add(single[0]);
            }
            if (line.Count == 0 && len >= 0) break;
            string hdr = Encoding.ASCII.GetString(line.ToArray());
            if (hdr.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                int.TryParse(hdr.Substring(15).Trim(), out len);
        }
        byte[] buf = new byte[len];
        int read = 0;
        while (read < len)
        {
            int n = await stream.ReadAsync(buf, read, len - read);
            if (n <= 0) return null;
            read += n;
        }
        return Encoding.UTF8.GetString(buf);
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
