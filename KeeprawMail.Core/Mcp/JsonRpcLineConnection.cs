using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KeeprawMail.Core.Mcp;

/// <summary>
/// 一行一个 UTF-8 JSON-RPC 消息的双向字节流循环。单条消息超过 4 MiB 时拒绝；
/// 插件 stdio 与 MCP 命名管道 / bridge 共用这套格式。当前实现按收到顺序串行处理请求。
/// </summary>
public static class JsonRpcLineConnection
{
    public const int MaxLineBytes = 4 * 1024 * 1024;

    public static async Task RunAsync(
        Stream input,
        Stream output,
        Func<JsonNode?, CancellationToken, Task<JsonObject?>> handleMessage,
        CancellationToken ct = default)
    {
        var reader = new LineReader(input);
        while (!ct.IsCancellationRequested)
        {
            byte[] line;
            try
            {
                var read = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (read == null) break;
                line = read;
            }
            catch (InvalidDataException)
            {
                await WriteAsync(output, Error(null, -32600, "消息超过 4 MiB 上限。"), ct).ConfigureAwait(false);
                break;
            }

            if (line.Length == 0 || line.All(b => b is (byte)' ' or (byte)'\t' or (byte)'\r')) continue;
            JsonNode? message;
            try
            {
                message = JsonNode.Parse(Encoding.UTF8.GetString(line));
            }
            catch (JsonException)
            {
                await WriteAsync(output, Error(null, -32700, "Parse error: 不是合法 JSON。"), ct).ConfigureAwait(false);
                continue;
            }

            var response = await handleMessage(message, ct).ConfigureAwait(false);
            if (response != null)
                await WriteAsync(output, response, ct).ConfigureAwait(false);
        }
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

    private static async Task WriteAsync(Stream output, JsonObject message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
        await output.WriteAsync(bytes, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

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
                        _offset++; // \n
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
                    // 一行最多 4 MiB，内部缓冲只有 8 KiB；这里只需要压缩已消费部分。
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
