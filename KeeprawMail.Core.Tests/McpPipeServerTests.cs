using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Mcp;
using KeeprawMail.Core.Tests.Sync;

namespace KeeprawMail.Core.Tests;

/// <summary>MCP 命名管道与按开关启动 / 停止的测试。管道在本机，不监听 TCP。</summary>
public class McpPipeServerTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();

    public async Task InitializeAsync() => await _db.WithAccountsAsync("a");
    public Task DisposeAsync() { _db.Dispose(); return Task.CompletedTask; }

    [Fact]
    public async Task PipeServer_AnswersInitializeOverRealNamedPipe()
    {
        var store = new ExternalPermissionStore(_db.Cs);
        var profile = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "pipe-test");
        await store.SetEnabledAsync(profile.Type, profile.Id, true);
        var pipeName = "krm-test-" + Guid.NewGuid().ToString("N");
        var server = CreateServer(profile.Id, pipeName);
        server.Start();

        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        await WriteLineAsync(client, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        var response = JsonNode.Parse(await ReadLineAsync(client))!;
        Assert.Equal(1, response["id"]!.GetValue<int>());
        Assert.Equal("KeeprawMail", response["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        await server.DisposeAsync();
    }

    [Fact]
    public async Task HostController_McpOffOrNoEnabledProfiles_StartsNoPipeServer()
    {
        var store = new ExternalPermissionStore(_db.Cs);
        var created = 0;
        await using var controller = new McpHostController(store, profile =>
        {
            created++;
            return CreateServer(profile.Id, "unused-" + profile.Id);
        });

        await controller.ReloadAsync(false);
        Assert.Equal(0, controller.ServerCount);
        Assert.Equal(0, created);

        var profile = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "off");
        await controller.ReloadAsync(true);
        Assert.Equal(0, controller.ServerCount);
        Assert.Equal(0, created);

        await store.SetEnabledAsync(profile.Type, profile.Id, true);
        await controller.ReloadAsync(true);
        Assert.Equal(1, controller.ServerCount);
        Assert.Equal(1, created);

        await controller.ReloadAsync(false);
        Assert.Equal(0, controller.ServerCount);
    }

    [Fact]
    public void PipeNames_ArePerUserAndProfile_AndRejectUnsafeParts()
    {
        var name = McpPipeNames.ForProfile("S-1-5-21-100", "0123456789abcdef0123456789abcdef");
        Assert.Equal("KeeprawMail.Mcp.S-1-5-21-100.0123456789abcdef0123456789abcdef", name);
        Assert.Throws<ArgumentException>(() => McpPipeNames.ForProfile("S-1.bad", "abc"));
        Assert.Throws<ArgumentException>(() => McpPipeNames.ForProfile("S-1-5", "../abc"));
    }


    [Fact]
    public async Task Bridge_ForwardsStdinToPipeAndPipeToStdout_WithoutParsingJson()
    {
        var pipeName = "krm-bridge-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync();
        var input = new NeverEndingInputStream(Encoding.UTF8.GetBytes("raw bytes, not json" + "\n"));
        using var output = new MemoryStream();
        using var cts = new CancellationTokenSource();

        var bridge = Task.Run(() => McpBridge.RunAsync(input, output, async ct =>
        {
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000, ct);
            return client;
        }, cts.Token));

        await accept.WaitAsync(TimeSpan.FromSeconds(5));
        var line = await ReadLineAsync(server);
        Assert.Equal("raw bytes, not json", line);
        await WriteLineAsync(server, "pipe reply");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!Encoding.UTF8.GetString(output.ToArray()).Contains("pipe reply") && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Contains("pipe reply", Encoding.UTF8.GetString(output.ToArray()));
        cts.Cancel();
        await bridge.WaitAsync(TimeSpan.FromSeconds(5));
    }


    [Fact]
    public async Task FifthConcurrentConnection_IsRejected()
    {
        var store = new ExternalPermissionStore(_db.Cs);
        var profile = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "pipe-limit-test");
        await store.SetEnabledAsync(profile.Type, profile.Id, true);
        var pipeName = "krm-test-limit-" + Guid.NewGuid().ToString("N");
        var server = CreateServer(profile.Id, pipeName);
        server.Start();

        var clients = new List<NamedPipeClientStream>();
        for (var i = 0; i < McpProfileServer.MaxConcurrentConnections + 1; i++)
        {
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000);
            clients.Add(client);
        }

        for (var i = 0; i < McpProfileServer.MaxConcurrentConnections; i++)
        {
            await WriteLineAsync(clients[i], """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
            Assert.NotNull(JsonNode.Parse(await ReadLineAsync(clients[i]))!["result"]);
        }

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await WriteLineAsync(clients[McpProfileServer.MaxConcurrentConnections], """{"jsonrpc":"2.0","id":2,"method":"ping"}""");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var one = new byte[1];
            while (true) await clients[McpProfileServer.MaxConcurrentConnections].ReadExactlyAsync(one, cts.Token);
        });

        foreach (var client in clients) await client.DisposeAsync();
        await server.DisposeAsync();
    }

    private sealed class NeverEndingInputStream : Stream
    {
        private readonly byte[] _initial;
        private int _offset;
        public NeverEndingInputStream(byte[] initial) => _initial = initial;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _initial.Length)
            {
                var take = Math.Min(buffer.Length, _initial.Length - _offset);
                _initial.AsMemory(_offset, take).CopyTo(buffer);
                _offset += take;
                return take;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private McpProfileServer CreateServer(string profileId, string pipeName)
    {
        var mail = new ExternalMailAccessService(_db.Cs, _db.Root, new ExternalPermissionStore(_db.Cs), (_, _) => throw new InvalidOperationException("不应联网"));
        return new McpProfileServer(profileId, pipeName, mail, () => new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            McpProfileServer.MaxConcurrentConnections + 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous));
    }

    private static async Task WriteLineAsync(Stream stream, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private static async Task<string> ReadLineAsync(Stream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < JsonRpcLineConnection.MaxLineBytes)
        {
            var read = await stream.ReadAsync(one);
            if (read == 0) throw new EndOfStreamException();
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(bytes.ToArray());
            bytes.Add(one[0]);
        }
        throw new InvalidDataException("line too long");
    }
}
