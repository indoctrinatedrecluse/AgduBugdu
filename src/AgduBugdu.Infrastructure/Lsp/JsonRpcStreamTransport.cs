using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgduBugdu.Infrastructure.Lsp;

/// <summary>
/// Full JSON-RPC 2.0 stream transport using standard LSP Content-Length header framing.
/// Works identically over process stdio streams or in-memory test streams.
/// </summary>
public sealed class JsonRpcStreamTransport : IAsyncDisposable
{
    private readonly Stream _readerStream;
    private readonly Stream _writerStream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pendingRequests = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _readBuf = new byte[8192];
    private int _bufPos;
    private int _bufLen;
    private Task? _readLoopTask;
    private int _nextId;

    public event EventHandler<(string Method, JsonElement Params)>? NotificationReceived;
    public event EventHandler<Exception>? TransportFaulted;

    public JsonRpcStreamTransport(Stream inputFromServer, Stream outputToServer)
    {
        _readerStream = inputFromServer ?? throw new ArgumentNullException(nameof(inputFromServer));
        _writerStream = outputToServer ?? throw new ArgumentNullException(nameof(outputToServer));
    }

    public void Start()
    {
        if (_readLoopTask == null)
        {
            _readLoopTask = Task.Run(() => ReadLoopAsync(_cts.Token));
        }
    }

    public async Task<JsonElement> SendRequestAsync(string method, object? @params, CancellationToken ct = default)
    {
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = tcs;

        using var reg = ct.Register(() =>
        {
            if (_pendingRequests.TryRemove(id, out var removed))
            {
                removed.TrySetCanceled(ct);
            }
        });

        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params
        };

        await WriteFrameAsync(payload, ct).ConfigureAwait(false);
        return await tcs.Task.ConfigureAwait(false);
    }

    public Task SendNotificationAsync(string method, object? @params, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = @params
        };
        return WriteFrameAsync(payload, ct);
    }

    public Task SendResponseAsync(JsonElement idElement, object? result, CancellationToken ct = default)
    {
        object? idVal = idElement.ValueKind == JsonValueKind.Number
            ? idElement.GetInt64()
            : idElement.GetString();

        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idVal,
            ["result"] = result
        };
        return WriteFrameAsync(payload, ct);
    }

    private async Task WriteFrameAsync(object payload, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        byte[] bodyBytes = Encoding.UTF8.GetBytes(json);
        byte[] headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {bodyBytes.Length}\r\n\r\n");

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writerStream.WriteAsync(headerBytes, 0, headerBytes.Length, ct).ConfigureAwait(false);
            await _writerStream.WriteAsync(bodyBytes, 0, bodyBytes.Length, ct).ConfigureAwait(false);
            await _writerStream.FlushAsync(ct).ConfigureAwait(false);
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
                int contentLength = await ReadContentLengthAsync(ct).ConfigureAwait(false);
                if (contentLength <= 0)
                    break;

                byte[] buffer = new byte[contentLength];
                int read = 0;
                while (read < contentLength)
                {
                    if (_bufPos < _bufLen)
                    {
                        int copy = Math.Min(contentLength - read, _bufLen - _bufPos);
                        Buffer.BlockCopy(_readBuf, _bufPos, buffer, read, copy);
                        _bufPos += copy;
                        read += copy;
                        continue;
                    }

                    int n = await _readerStream.ReadAsync(buffer, read, contentLength - read, ct).ConfigureAwait(false);
                    if (n <= 0)
                        return;
                    read += n;
                }

                string json = Encoding.UTF8.GetString(buffer);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                bool hasId = root.TryGetProperty("id", out var idElem);
                bool hasMethod = root.TryGetProperty("method", out var methodElem);

                if (hasId && !hasMethod)
                {
                    // Response to our request
                    if (idElem.ValueKind == JsonValueKind.Number && idElem.TryGetInt32(out int reqId) &&
                        _pendingRequests.TryRemove(reqId, out var tcs))
                    {
                        if (root.TryGetProperty("error", out var errElem) && errElem.ValueKind != JsonValueKind.Null)
                        {
                            string errMsg = errElem.TryGetProperty("message", out var msg) ? msg.GetString() ?? "LSP error" : "LSP error";
                            tcs.TrySetException(new InvalidOperationException(errMsg));
                        }
                        else if (root.TryGetProperty("result", out var resElem))
                        {
                            tcs.TrySetResult(resElem.Clone());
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
                        // Server-to-client request (e.g. client/registerCapability or workspace/configuration)
                        _ = SendResponseAsync(idElem.Clone(), null, ct);
                    }
                    else
                    {
                        NotificationReceived?.Invoke(this, (method, @params));
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            TransportFaulted?.Invoke(this, ex);
        }
        finally
        {
            foreach (var kvp in _pendingRequests)
            {
                if (_pendingRequests.TryRemove(kvp.Key, out var tcs))
                {
                    tcs.TrySetCanceled();
                }
            }
        }
    }

    private async Task<int> ReadByteBufferedAsync(CancellationToken ct)
    {
        if (_bufPos >= _bufLen)
        {
            _bufPos = 0;
            _bufLen = await _readerStream.ReadAsync(_readBuf, 0, _readBuf.Length, ct).ConfigureAwait(false);
            if (_bufLen <= 0)
                return -1;
        }
        return _readBuf[_bufPos++];
    }

    private async Task<int> ReadContentLengthAsync(CancellationToken ct)
    {
        int contentLength = -1;
        var lineBytes = new List<byte>(64);

        while (!ct.IsCancellationRequested)
        {
            lineBytes.Clear();
            while (true)
            {
                int b = await ReadByteBufferedAsync(ct).ConfigureAwait(false);
                if (b < 0)
                    return -1;

                if (b == '\n')
                    break;
                if (b != '\r')
                    lineBytes.Add((byte)b);
            }

            if (lineBytes.Count == 0)
            {
                if (contentLength >= 0)
                    return contentLength;
                continue;
            }

            string header = Encoding.ASCII.GetString(lineBytes.ToArray());
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                string numStr = header.Substring("Content-Length:".Length).Trim();
                int.TryParse(numStr, out contentLength);
            }
        }

        return -1;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_readLoopTask != null)
        {
            try { await _readLoopTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
        _writeLock.Dispose();
    }
}
