using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KeeprawMail.Core.Plugins;

public sealed class JsonRpcRemoteException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// 一行一个 UTF-8 JSON-RPC 消息的双向连接。双方都能发请求；本端请求 id 使用固定前缀，避免冲突。
/// 只用 JsonObject DOM，不用反射式序列化。
/// </summary>
public sealed class JsonRpcDuplex : IAsyncDisposable
{
    public const int MaxLineBytes = 4 * 1024 * 1024;

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Func<string, JsonObject?, CancellationToken, Task<JsonObject?>> _handleRequest;
    private readonly string _idPrefix;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _pendingGate = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonObject>> _pending = new(StringComparer.Ordinal);
    private readonly Task _readLoop;
    private int _nextId;
    private int _disposed;

    public JsonRpcDuplex(
        Stream input,
        Stream output,
        string idPrefix,
        Func<string, JsonObject?, CancellationToken, Task<JsonObject?>> handleRequest)
    {
        _input = input;
        _output = output;
        _idPrefix = idPrefix;
        _handleRequest = handleRequest;
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public event Action? Closed;
    public event Action<string>? ProtocolError;

    public async Task<JsonObject> CallAsync(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken ct = default)
    {
        var id = _idPrefix + Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingGate) _pending[id] = tcs;
        try
        {
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
            };
            if (parameters != null) request["params"] = parameters;
            await WriteMessageAsync(request, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using var registration = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_pendingGate) _pending.Remove(id);
        }
    }

    public Task NotifyAsync(string method, JsonObject? parameters, CancellationToken ct = default)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters != null) request["params"] = parameters;
        return WriteMessageAsync(request, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        try { await _readLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (TimeoutException) { }
        FailAllPending(new IOException("JSON-RPC 连接已关闭。"));
        _cts.Dispose();
        _writeGate.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        var reader = new LineReader(_input);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line == null) break;
                if (line.Length == 0) continue;
                _ = Task.Run(() => HandleLineAsync(line));
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ProtocolError?.Invoke(ex.GetType().Name);
        }
        finally
        {
            FailAllPending(new IOException("JSON-RPC 连接已关闭。"));
            Closed?.Invoke();
        }
    }

    private async Task HandleLineAsync(byte[] line)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(Encoding.UTF8.GetString(line));
        }
        catch (JsonException)
        {
            await WriteMessageAsync(Error(null, -32700, "Parse error: 不是合法 JSON。"), _cts.Token).ConfigureAwait(false);
            ProtocolError?.Invoke("parse_error");
            return;
        }

        if (node is not JsonObject obj)
        {
            await WriteMessageAsync(Error(null, -32600, "Invalid Request: 只接受单个 JSON-RPC 对象。"), _cts.Token).ConfigureAwait(false);
            ProtocolError?.Invoke("invalid_request");
            return;
        }

        var idNode = obj.TryGetPropertyValue("id", out var existingId) ? existingId?.DeepClone() : null;
        var idText = IdText(idNode);
        if (obj["method"]?.GetValue<string>() is { Length: > 0 } method)
        {
            var hasId = obj.ContainsKey("id");
            JsonObject? response = null;
            try
            {
                var result = await _handleRequest(method, obj["params"] as JsonObject, _cts.Token).ConfigureAwait(false);
                if (hasId)
                {
                    response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = idNode,
                        ["result"] = result ?? new JsonObject(),
                    };
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                return;
            }
            catch (JsonRpcRemoteException ex)
            {
                if (hasId) response = Error(idNode, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                if (hasId) response = Error(idNode, -32603, ex.Message);
            }
            if (response != null) await WriteMessageAsync(response, _cts.Token).ConfigureAwait(false);
            return;
        }

        if (idText != null)
        {
            TaskCompletionSource<JsonObject>? pending;
            lock (_pendingGate) pending = _pending.TryGetValue(idText, out var found) ? found : null;
            if (pending != null)
            {
                if (obj["error"] is JsonObject error)
                {
                    var code = error["code"]?.GetValue<int>() ?? -32000;
                    var message = error["message"]?.GetValue<string>() ?? "远端 JSON-RPC 错误。";
                    pending.TrySetException(new JsonRpcRemoteException(code, message));
                }
                else
                {
                    pending.TrySetResult(obj["result"] as JsonObject ?? new JsonObject());
                }
            }
        }
    }

    private void FailAllPending(Exception ex)
    {
        List<TaskCompletionSource<JsonObject>> pending;
        lock (_pendingGate) pending = _pending.Values.ToList();
        foreach (var item in pending) item.TrySetException(ex);
    }

    private async Task WriteMessageAsync(JsonObject message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static string? IdText(JsonNode? id)
    {
        if (id is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text;
            if (value.TryGetValue<long>(out var number)) return number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return null;
    }

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private sealed class LineReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer = new byte[8192];
        private readonly MemoryStream _line = new();
        private int _offset;
        private int _count;
        private bool _eof;

        public LineReader(Stream stream) => _stream = stream;

        public async Task<byte[]?> ReadLineAsync(CancellationToken ct)
        {
            while (true)
            {
                if (_offset < _count)
                {
                    var end = Array.IndexOf(_buffer, (byte)'\n', _offset, _count - _offset);
                    var takeEnd = end >= 0 ? end : _count;
                    var take = takeEnd - _offset;
                    if (take > 0)
                    {
                        if (_line.Length + take > MaxLineBytes) throw new InvalidDataException("line too long");
                        _line.Write(_buffer, _offset, take);
                        _offset += take;
                    }
                    if (end >= 0)
                    {
                        _offset++;
                        var bytes = _line.ToArray();
                        _line.SetLength(0);
                        if (bytes.Length > 0 && bytes[^1] == (byte)'\r') Array.Resize(ref bytes, bytes.Length - 1);
                        return bytes;
                    }
                }

                if (_eof)
                {
                    if (_line.Length == 0) return null;
                    var bytes = _line.ToArray();
                    _line.SetLength(0);
                    return bytes;
                }

                if (_offset == _count)
                {
                    _offset = 0;
                    _count = 0;
                }
                if (_count == _buffer.Length)
                {
                    Buffer.BlockCopy(_buffer, _offset, _buffer, 0, _count - _offset);
                    _count -= _offset;
                    _offset = 0;
                }
                var read = await _stream.ReadAsync(_buffer.AsMemory(_count, _buffer.Length - _count), ct).ConfigureAwait(false);
                if (read == 0) _eof = true;
                else _count += read;
            }
        }
    }
}
