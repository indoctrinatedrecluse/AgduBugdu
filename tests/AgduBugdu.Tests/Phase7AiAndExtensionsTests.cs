using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AgduBugdu.App.ViewModels;
using AgduBugdu.App.ViewModels.Tools;
using AgduBugdu.Core.Ai;
using AgduBugdu.Infrastructure.Ai;
using AgduBugdu.Plugin.HexViewer;
using AgduBugdu.Plugin.SqliteExplorer;
using AgduBugdu.Plugin.TodoExplorer;
using AgduBugdu.PluginContracts;
using Microsoft.Extensions.AI;
using Xunit;

namespace AgduBugdu.Tests;

public class Phase7AiAndExtensionsTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase7AiAndExtensionsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"agdubugdu_phase7_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void AiChatHistoryService_IsolatesWorkspacesAndModels_AndAutoLoadsLatest()
    {
        string historyBase = Path.Combine(_tempRoot, ".AgduBugdu");
        var history = new AiChatHistoryService(historyBase);

        string wsAlpha = Path.Combine(_tempRoot, "ProjectAlpha");
        string wsBeta = Path.Combine(_tempRoot, "ProjectBeta");

        var antigravitySettings = new AiSettings { Provider = AiProviderKind.AntigravityAcp };
        var openAiSettings = new AiSettings { Provider = AiProviderKind.OpenAi, ModelName = "gpt-4o" };

        string expectedAgDir = Path.Combine(historyBase, "ProjectAlpha", "Antigravity");
        Assert.Equal(expectedAgDir, history.GetHistoryDirectory(wsAlpha, antigravitySettings));

        var alphaMsgs1 = new List<AiChatMessage>
        {
            new() { Role = "user", Content = "First alpha prompt" },
            new() { Role = "assistant", Content = "First alpha answer", ActionSummaryText = "Writes (1): Foo.cs" }
        };
        string? firstPath = history.SaveSession(wsAlpha, antigravitySettings, "sess1", alphaMsgs1, isArchived: true);
        Assert.NotNull(firstPath);
        File.SetLastWriteTimeUtc(firstPath!, DateTime.UtcNow.AddMinutes(-10));

        var alphaMsgs2 = new List<AiChatMessage>
        {
            new() { Role = "user", Content = "Second alpha prompt" },
            new() { Role = "assistant", Content = "Second alpha answer" }
        };
        history.SaveSession(wsAlpha, antigravitySettings, "sess2", alphaMsgs2, isArchived: true);

        // Save different workspace + different model bucket
        history.SaveSession(wsBeta, antigravitySettings, "beta1", new[]
        {
            new AiChatMessage { Role = "user", Content = "Beta question" }
        }, isArchived: true);

        history.SaveSession(wsAlpha, openAiSettings, "oai1", new[]
        {
            new AiChatMessage { Role = "user", Content = "OpenAI prompt in Alpha" }
        }, isArchived: true);

        var alphaAgList = history.ListSessions(wsAlpha, antigravitySettings);
        Assert.Equal(2, alphaAgList.Count);
        Assert.Equal("sess2", alphaAgList[0].SessionId); // newest first
        Assert.All(alphaAgList, s => Assert.Equal("ProjectAlpha", s.WorkspaceName));

        var latestAlphaAg = history.LoadLatestSession(wsAlpha, antigravitySettings);
        Assert.NotNull(latestAlphaAg);
        Assert.Equal("sess2", latestAlphaAg!.Value.SessionId);
        Assert.Contains(latestAlphaAg.Value.Messages, m => m.Content == "Second alpha answer");

        var betaList = history.ListSessions(wsBeta, antigravitySettings);
        Assert.Single(betaList);
        Assert.Equal("beta1", betaList[0].SessionId);

        var alphaOpenAiList = history.ListSessions(wsAlpha, openAiSettings);
        Assert.Single(alphaOpenAiList);
        Assert.Equal("oai1", alphaOpenAiList[0].SessionId);

        // Conservative cross-session context only includes matching workspace & bucket
        string ctx = history.BuildConservativeHistoryContext(wsAlpha, antigravitySettings, excludeSessionId: "sess2");
        Assert.Contains("First alpha prompt", ctx);
        Assert.Contains("Writes (1): Foo.cs", ctx);
        Assert.DoesNotContain("Beta question", ctx);
        Assert.DoesNotContain("OpenAI prompt", ctx);
    }

    [Fact]
    public void AiChatHistoryService_TruncatesOversizedChatToHalfMaxLength()
    {
        var longMessages = new List<AiChatMessage>();
        for (int i = 0; i < 20; i++)
        {
            longMessages.Add(new AiChatMessage
            {
                Role = i % 2 == 0 ? "user" : "assistant",
                Content = $"Msg {i}: " + new string('X', 200)
            });
        }

        // Max allowed 1000 chars -> target should truncate down to <= 500 chars (+ truncation marker)
        var truncated = AiChatHistoryService.TruncateIfOversized(longMessages, maxTotalChars: 1000, maxMessages: 20);
        Assert.True(truncated.Count < longMessages.Count);
        Assert.Contains("Truncated", truncated[0].Content);

        int keptPayloadChars = truncated.Skip(1).Sum(m => m.Content.Length);
        Assert.True(keptPayloadChars <= 500, $"Expected <= 500 kept chars, got {keptPayloadChars}");
        Assert.Contains("Msg 19:", truncated[^1].Content);
    }

    [Fact]
    public async Task AiChatToolViewModel_WorkspaceSwitch_AutoRestoresAndArchivesChats()
    {
        string historyBase = Path.Combine(_tempRoot, ".AgduBugdu");
        string ws1 = Path.Combine(_tempRoot, "RepoOne");
        string ws2 = Path.Combine(_tempRoot, "RepoTwo");
        Directory.CreateDirectory(ws1);
        Directory.CreateDirectory(ws2);

        string activeWs = ws1;
        var settings = new AiSettings
        {
            Provider = AiProviderKind.OpenAi,
            ModelName = "gpt-4o",
            ApiKey = "sk-test-fake",
            EnableWorkspaceTools = false,
            EnableAutoCompaction = false
        };

        using var vm = new AiChatToolViewModel(
            new AiService(_ => new StubStreamChatClient("Reply from **RepoOne**")),
            new AiChatHistoryService(historyBase))
        {
            GetSettingsFunc = () => settings,
            GetWorkspaceRootFunc = () => activeWs
        };

        vm.RefreshProviderBadge();
        vm.PromptInput = "Hello RepoOne";
        await vm.SendMessageCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Messages.Count);

        // Start New Chat archives current session cleanly
        vm.StartNewChatCommand.Execute(null);
        Assert.Empty(vm.Messages);
        Assert.Single(vm.ArchivedSessions);

        // Switch to RepoTwo -> isolated (empty)
        activeWs = ws2;
        vm.OnWorkspaceChanged(ws2);
        Assert.Empty(vm.Messages);
        Assert.Empty(vm.ArchivedSessions);

        // Switch back to RepoOne -> auto-loads RepoOne's latest archived chat
        activeWs = ws1;
        vm.OnWorkspaceChanged(ws1);
        Assert.Equal(2, vm.Messages.Count);
        Assert.Single(vm.ArchivedSessions);
        Assert.Contains("Hello RepoOne", vm.Messages[0].Content);
    }

    [Fact]
    public async Task WorkspaceAiTools_OperationModes_EnforceReadWriteAndCommandPolicies()
    {
        string wsDir = Path.Combine(_tempRoot, "WorkspaceTools");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "sample.txt"), "hello world");

        var currentMode = AiOperationMode.Default;
        var approvalRequests = new List<AiToolApprovalRequest>();
        bool nextApprovalAnswer = false;
        var tracker = new AiActionTracker();

        var tools = new WorkspaceAiTools(
            () => wsDir,
            getOperationMode: () => currentMode,
            requestApprovalAsync: req =>
            {
                approvalRequests.Add(req);
                return Task.FromResult(nextApprovalAnswer);
            },
            getActiveTracker: () => tracker);

        // 1. Default mode: reads allowed without prompt; writes allowed without prompt; commands ask!
        string readRes = await tools.ReadWorkspaceFileAsync("sample.txt");
        Assert.Contains("hello world", readRes);
        Assert.Empty(approvalRequests);

        string writeRes = await tools.WriteWorkspaceFileAsync("created.txt", "alpha beta");
        Assert.Contains("Successfully wrote", writeRes);
        Assert.Equal("alpha beta", File.ReadAllText(Path.Combine(wsDir, "created.txt")));
        Assert.Empty(approvalRequests);

        string editRes = await tools.EditWorkspaceFileAsync("created.txt", "beta", "gamma");
        Assert.Contains("Successfully edited", editRes);
        Assert.Equal("alpha gamma", File.ReadAllText(Path.Combine(wsDir, "created.txt")));
        Assert.Empty(approvalRequests);

        // Traversal is always blocked regardless of mode
        string traversal = await tools.WriteWorkspaceFileAsync("../escape.txt", "bad");
        Assert.Contains("path escapes", traversal);

        // Command in Default mode triggers approval and denies when false
        nextApprovalAnswer = false;
        string cmdDenied = await tools.RunWorkspaceCommandAsync("dotnet", "--version");
        Assert.Single(approvalRequests);
        Assert.Equal(AiToolKind.Command, approvalRequests[0].Kind);
        Assert.Contains("Permission denied", cmdDenied);

        // 2. Safe / ReadOnly mode: writes ask approval!
        currentMode = AiOperationMode.ReadOnly;
        approvalRequests.Clear();
        nextApprovalAnswer = false;
        string writeDenied = await tools.WriteWorkspaceFileAsync("blocked.txt", "no");
        Assert.Single(approvalRequests);
        Assert.Equal(AiToolKind.Write, approvalRequests[0].Kind);
        Assert.Contains("Permission denied", writeDenied);
        Assert.False(File.Exists(Path.Combine(wsDir, "blocked.txt")));

        // 3. Turbo mode: commands execute automatically without prompting
        currentMode = AiOperationMode.Turbo;
        approvalRequests.Clear();
        string cmdTurbo = await tools.RunWorkspaceCommandAsync("dotnet", "--version");
        Assert.Empty(approvalRequests);
        Assert.Contains("Exit Code: 0", cmdTurbo);

        // Write & Command Call Summary includes both writes and commands
        string summary = tracker.BuildWriteAndCommandSummary();
        Assert.Contains("Writes", summary);
        Assert.Contains("created.txt", summary);
        Assert.Contains("Commands", summary);
        Assert.Contains("dotnet --version", summary);
    }

    [Fact]
    public async Task AntigravityAcpClient_PermissionClassification_And_DefaultModeCommandPrompting()
    {
        Assert.Equal(AiToolKind.Read, AntigravityAcpClient.ClassifyAcpToolKind("read", "Read file Program.cs"));
        Assert.Equal(AiToolKind.Write, AntigravityAcpClient.ClassifyAcpToolKind("edit", "Edit Program.cs"));
        Assert.Equal(AiToolKind.Command, AntigravityAcpClient.ClassifyAcpToolKind("execute", "Run dotnet test"));
        Assert.Equal(AiToolKind.Command, AntigravityAcpClient.ClassifyAcpToolKind("", "Run bash command ls"));

        using var c2a = new MemoryChannelStream();
        using var a2c = new MemoryChannelStream();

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
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idElem.GetInt32(), result = new { protocolVersion = 1 } }));
                }
                else if (method == "session/new" && hasId)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idElem.GetInt32(), result = new { sessionId = "s_mode" } }));
                }
                else if (method == "session/prompt" && hasId)
                {
                    int promptId = idElem.GetInt32();

                    // Ask command permission in Default mode -> expect reject_once because handler returns false
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = 501,
                        method = "session/request_permission",
                        @params = new
                        {
                            toolCall = new { title = "Run rm -rf build", kind = "execute" },
                            options = new[]
                            {
                                new { optionId = "allow_once", kind = "allow_once" },
                                new { optionId = "reject_once", kind = "reject_once" }
                            }
                        }
                    }));

                    string? permReply = await reader.ReadLineAsync();
                    Assert.NotNull(permReply);
                    Assert.Contains("reject_once", permReply);

                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = promptId,
                        result = new { text = "Done safely." }
                    }));
                    break;
                }
            }
        });

        var tracker = new AiActionTracker();
        var prompted = new List<AiToolApprovalRequest>();

        await using var client = new AntigravityAcpClient(a2c, c2a)
        {
            GetOperationMode = () => AiOperationMode.Default,
            ActiveRunTracker = tracker,
            RequestApprovalAsync = req =>
            {
                prompted.Add(req);
                return Task.FromResult(false);
            }
        };

        await client.InitializeAndStartSessionAsync(Environment.CurrentDirectory);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var resp = await client.SendPromptAsync("Try running a shell command", ct: cts.Token);

        Assert.True(resp.Success);
        Assert.Single(prompted);
        Assert.Equal(AiToolKind.Command, prompted[0].Kind);
        Assert.Contains("DENIED", tracker.BuildWriteAndCommandSummary());

        await agentTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void AiMarkdownParser_ParsesStructuredBlocksAndInlineFormatting()
    {
        string md = """
        # Title Header

        Here is **bold** and *italic* with `inlineCode()`.

        > A quoted insight

        - Bullet one
        1. Ordered item

        ---

        ```csharp
        Console.WriteLine("hi");
        ```

        ```python
        print("streaming unclosed
        """;

        var blocks = AiMarkdownParser.ParseBlocks(md);
        Assert.Contains(blocks, b => b is AiMarkdownHeadingBlock h && h.Level == 1 && h.Text == "Title Header");
        Assert.Contains(blocks, b => b is AiMarkdownParagraphBlock);
        Assert.Contains(blocks, b => b is AiMarkdownQuoteBlock q && q.Text == "A quoted insight");
        Assert.Contains(blocks, b => b is AiMarkdownListBlock l && l.Bullet == "•" && l.Text == "Bullet one");
        Assert.Contains(blocks, b => b is AiMarkdownListBlock l && l.Bullet == "1." && l.Text == "Ordered item");
        Assert.Contains(blocks, b => b is AiMarkdownDividerBlock);
        Assert.Contains(blocks, b => b is AiMarkdownCodeBlock c && c.Language == "csharp" && c.Code.Contains("Console.WriteLine"));
        Assert.Contains(blocks, b => b is AiMarkdownCodeBlock c && c.Language == "python" && c.Code.Contains("streaming unclosed"));

        var runs = AiMarkdownParser.ParseInlineSegments("Here is **bold** and `code()`.");
        Assert.Contains(runs, r => r.Kind == AiInlineRunKind.Bold && r.Text == "bold");
        Assert.Contains(runs, r => r.Kind == AiInlineRunKind.InlineCode && r.Text == "code()");
    }

    [Fact]
    public async Task ExtensionUpgrades_RestCurlJson_ColorInput_HexSearch_TodoFilter_Work()
    {
        // 1. REST Client cURL generation & JSON formatting
        var rest = new RestClientToolViewModel
        {
            Method = "POST",
            Url = "https://api.example.com/v1/items",
            HeadersText = "Authorization: Bearer tok'123",
            BodyText = "{\"a\":1,\"b\":\"two\"}"
        };
        rest.FormatBodyCommand.Execute(null);
        Assert.Contains("\n", rest.BodyText);
        string curl = rest.BuildCurlCommand();
        Assert.Contains("curl -X POST 'https://api.example.com/v1/items'", curl);
        Assert.Contains("-H 'Authorization: Bearer tok'\\''123'", curl);

        // 2. Color Picker bidirectional parse
        var colorVm = new ColorPickerToolViewModel();
        colorVm.CustomColorInput = "#FF5733";
        colorVm.ApplyColorInputCommand.Execute(null);
        Assert.Equal(255, colorVm.Red);
        Assert.Equal(87, colorVm.Green);
        Assert.Equal(51, colorVm.Blue);

        colorVm.CustomColorInput = "not-a-color";
        colorVm.ApplyColorInputCommand.Execute(null);
        Assert.Contains("Invalid", colorVm.ParseFeedback);

        // 3. Hex Viewer search integration
        string binPath = Path.Combine(_tempRoot, "sample.bin");
        File.WriteAllBytes(binPath, new byte[] { 0x00, 0x11, 0x4D, 0x5A, 0x90 });
        var hexTool = new HexViewerToolViewModel();
        hexTool.AttachModel(new HexViewerViewModel());
        hexTool.LoadFile(binPath);
        hexTool.SearchIsHex = true;
        hexTool.SearchQuery = "4D 5A";
        hexTool.SearchBytesCommand.Execute(null);
        Assert.Contains("0x00000002", hexTool.SearchResultStatus);

        // 4. TodoExplorer search & tag filter integration
        string todoWs = Path.Combine(_tempRoot, "TodoWs");
        Directory.CreateDirectory(todoWs);
        File.WriteAllText(Path.Combine(todoWs, "Work.cs"), "// TODO: write docs\n// FIXME: handle null\n");

        var todoModel = new TodoExplorerViewModel(new StubExtensionContext(todoWs));
        todoModel.Refresh(todoWs);
        var todoVm = new TodoToolViewModel();
        todoVm.AttachModel(todoModel);
        Assert.Equal(2, todoVm.FilteredItems.Count);
        todoVm.SetTagFilterCommand.Execute("FIXME");
        Assert.Single(todoVm.FilteredItems);
        Assert.Contains("handle null", todoVm.FilteredItems[0].Message);

        // 5. SQLite CSV export
        var sqliteDbPath = Path.Combine(_tempRoot, "test.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={sqliteDbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE t(id INT, name TEXT); INSERT INTO t VALUES (1, 'a,b');";
            cmd.ExecuteNonQuery();
        }
        var sqliteModel = new SqliteExplorerViewModel();
        sqliteModel.OpenDatabase(sqliteDbPath);
        await sqliteModel.ExecuteQueryAsync("SELECT id, name FROM t;");
        string csv = sqliteModel.FormatResultAsCsv();
        Assert.Contains("id,name", csv);
        Assert.Contains("1,\"a,b\"", csv);
    }

    [Fact]
    public async Task ByokTestConnection_QueriesGeminiAndAnthropicModels_AndPopulatesDropdown()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            string uri = req.RequestUri?.ToString() ?? "";
            if (uri.Contains("generativelanguage.googleapis.com"))
            {
                if (!req.Headers.TryGetValues("x-goog-api-key", out var keys) || keys.FirstOrDefault() != "good-gem-key")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("""{"error":{"message":"API key not valid"}}""")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {
                      "models": [
                        { "name": "models/gemini-2.5-flash", "supportedGenerationMethods": ["generateContent"] },
                        { "name": "models/gemini-2.5-pro", "supportedGenerationMethods": ["generateContent"] },
                        { "name": "models/embedding-001", "supportedGenerationMethods": ["embedContent"] }
                      ]
                    }
                    """)
                };
            }

            if (uri.Contains("api.anthropic.com"))
            {
                if (!req.Headers.TryGetValues("x-api-key", out var keys) || keys.FirstOrDefault() != "good-ant-key")
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("""{"error":{"message":"invalid x-api-key"}}""")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {
                      "data": [
                        { "id": "claude-sonnet-4-20250514" },
                        { "id": "claude-3-5-haiku-latest" }
                      ]
                    }
                    """)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        using var aiService = new AiService(null, httpClient);

        // Missing key check
        var emptyGem = await aiService.ListModelsAsync(new AiSettings { Provider = AiProviderKind.Gemini, ApiKey = "" });
        Assert.False(emptyGem.Success);
        Assert.Contains("API key is required", emptyGem.ErrorMessage);

        // Bad key check (Gemini)
        var badGem = await aiService.ListModelsAsync(new AiSettings { Provider = AiProviderKind.Gemini, ApiKey = "bad" });
        Assert.False(badGem.Success);
        Assert.Contains("API key not valid", badGem.ErrorMessage);

        // Valid Gemini & Anthropic queries filter and strip models/ prefix
        var goodGem = await aiService.ListModelsAsync(new AiSettings { Provider = AiProviderKind.Gemini, ApiKey = "good-gem-key" });
        Assert.True(goodGem.Success);
        Assert.Equal(new[] { "gemini-2.5-flash", "gemini-2.5-pro" }, goodGem.Models);

        var goodAnt = await aiService.ListModelsAsync(new AiSettings { Provider = AiProviderKind.Anthropic, ApiKey = "good-ant-key" });
        Assert.True(goodAnt.Success);
        Assert.Equal(new[] { "claude-sonnet-4-20250514", "claude-3-5-haiku-latest" }, goodAnt.Models);

        // SettingsModalViewModel TestAiConnection populates dropdown & syncs selection to AiModelName
        var settingsService = new AgduBugdu.Infrastructure.Settings.SettingsService(Path.Combine(_tempRoot, "conn_settings.json"));
        var modal = new SettingsModalViewModel(settingsService, () => new AiService(null, new HttpClient(handler)));
        modal.AiProvider = AiProviderKind.Gemini;
        modal.AiApiKey = "good-gem-key";

        await modal.TestAiConnectionCommand.ExecuteAsync(null);
        Assert.True(modal.AiConnectionSucceeded);
        Assert.True(modal.HasDiscoveredAiModels);
        Assert.Contains("gemini-2.5-pro", modal.DiscoveredAiModels);

        modal.SelectedDiscoveredAiModel = "gemini-2.5-pro";
        Assert.Equal("gemini-2.5-pro", modal.AiModelName);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }

    private sealed class StubStreamChatClient : IChatClient
    {
        private readonly string _reply;
        public StubStreamChatClient(string reply) => _reply = reply;
        public ChatClientMetadata Metadata => new("Stub");
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _reply)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, _reply);
            await Task.CompletedTask;
        }
    }

    private sealed class StubExtensionContext : IExtensionContext
    {
        public StubExtensionContext(string dir) => WorkspaceService = new StubWorkspaceService(dir);
        public ICommandRegistry Commands => throw new NotImplementedException();
        public IToolWindowRegistry ToolWindows => throw new NotImplementedException();
        public IEditorService EditorService => throw new NotImplementedException();
        public IWorkspaceService WorkspaceService { get; }
        public ILanguageService Languages => throw new NotImplementedException();
        public IDebugService DebugService => throw new NotImplementedException();
        public void Log(string message, string level = "Info") { }
    }

    private sealed class StubWorkspaceService : IWorkspaceService
    {
        public StubWorkspaceService(string dir) => CurrentDirectory = dir;
        public string? CurrentDirectory { get; }
#pragma warning disable CS0067
        public event EventHandler<WorkspaceChangedEventArgs>? WorkspaceChanged;
#pragma warning restore CS0067
        public void OpenFolder(string folderPath) { }
    }

    private sealed class MemoryChannelStream : Stream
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
