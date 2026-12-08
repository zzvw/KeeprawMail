using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using KeeprawMail.Core.Plugins;

namespace KeeprawMail.Core.Tests;

/// <summary>插件宿主双向 JSON-RPC、UI 事件、崩溃和非法 JSON 测试；使用内存管道，不启动真实进程。</summary>
public class PluginHostTests
{
    [Fact]
    public async Task Start_InitializesPlugin_AndReadingButtonEventReachesPlugin()
    {
        var fixture = new Fixture();
        var host = fixture.CreateHost();
        var start = host.StartAsync();
        var init = await fixture.PluginSide.NextRequestAsync();
        Assert.Equal("plugin.initialize", init.Method);
        Assert.Equal(fixture.Installation.Id, init.Params!["installationId"]!.GetValue<string>());
        await init.RespondAsync(new JsonObject { ["ok"] = true });
        await start;
        Assert.Equal(PluginHostState.Running, host.State);

        await host.NotifyReadingButtonAsync("summarize", "mail-1", "summary");
        var notification = await fixture.PluginSide.NextNotificationAsync();
        Assert.Equal("ui.readingButtonClicked", notification.Method);
        Assert.Equal("mail-1", notification.Params!["emailId"]!.GetValue<string>());
        Assert.Equal("summary", notification.Params["panel"]!.GetValue<string>());

        await host.StopAsync();
        Assert.True(fixture.Process.KillCalled || fixture.Process.HasExited);
    }

    [Fact]
    public async Task PluginRequest_IsDispatchedToBackendWithHostBoundInstallationId()
    {
        var fixture = new Fixture();
        var host = fixture.CreateHost();
        await fixture.StartHostAsync(host);

        var responseTask = fixture.PluginSide.CallAsync("mail.accounts.list", new JsonObject());
        var response = await responseTask;

        Assert.Equal("plugin-request", fixture.Backend.LastMethod);
        Assert.Equal(fixture.Installation.Id, fixture.Backend.LastInstallationId);
        Assert.True(response["ok"]!.GetValue<bool>());
        await host.StopAsync();
    }

    [Fact]
    public async Task ProcessExit_MarksHostStopped_WithoutThrowingInUiThread()
    {
        var fixture = new Fixture();
        var host = fixture.CreateHost();
        await fixture.StartHostAsync(host);

        fixture.Process.Exit(3);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (host.State != PluginHostState.Stopped && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.Equal(PluginHostState.Stopped, host.State);
        Assert.Contains("退出码 3", host.LastError);
        await host.DisposeAsync();
    }


    [Fact]
    public async Task PluginPingTimeout_MarksUnresponsive_ButDoesNotKillUiOrOtherHosts()
    {
        var fixture = new Fixture();
        var host = fixture.CreateHost(pingInterval: TimeSpan.FromMilliseconds(20), pingTimeout: TimeSpan.FromMilliseconds(30));
        await fixture.StartHostAsync(host);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (host.State != PluginHostState.Unresponsive && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Equal(PluginHostState.Unresponsive, host.State);
        Assert.False(fixture.Process.KillCalled);
        await host.StopAsync();
        Assert.True(fixture.Process.KillCalled || fixture.Process.HasExited);
    }

    [Fact]
    public async Task InvalidJson_GetsParseErrorResponse_AndMarksProtocolFailure()
    {
        var fixture = new Fixture();
        var host = fixture.CreateHost();
        await fixture.StartHostAsync(host);

        await fixture.HostInputWriter.WriteAsync(Encoding.UTF8.GetBytes("not-json\n"));
        var response = await fixture.PluginSide.NextResponseAsync();
        Assert.Equal(-32700, response["error"]!["code"]!.GetValue<int>());
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (host.State != PluginHostState.Failed && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Equal(PluginHostState.Failed, host.State);
        await host.DisposeAsync();
    }

    private sealed class Fixture
    {
        private readonly MemoryPipe _hostToPlugin = new();
        private readonly MemoryPipe _pluginToHost = new();
        private readonly MemoryPipe _stderr = new();

        public Fixture()
        {
            Process = new FakePluginProcess(_hostToPlugin, _pluginToHost, _stderr);
            var installPath = Path.Combine(Path.GetTempPath(), "plugin-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(installPath, "package"));
            File.WriteAllBytes(Path.Combine(installPath, "package", "test.exe"), new byte[] { 1 });
            Installation = new PluginInstallation(
                "plugin-1", "dev.test", "测试插件", "1.0", "hash", installPath,
                PluginInstallationStatuses.Ready, "", "{}", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            Backend = new RecordingBackend();
            PluginSide = new PluginSideHarness(_hostToPlugin, _pluginToHost);
            PluginSide.OnNotification = message => { if (message.Method == "app.shutdown") Process.Exit(0); };
            HostInputWriter = _pluginToHost;
        }

        public PluginInstallation Installation { get; }
        public FakePluginProcess Process { get; }
        public RecordingBackend Backend { get; }
        public PluginSideHarness PluginSide { get; }
        public Stream HostInputWriter { get; }

        public PluginHost CreateHost(TimeSpan? pingInterval = null, TimeSpan? pingTimeout = null)
        {
            var manifest = PluginManifest.Parse("""
            {"schemaVersion":1,"id":"dev.test","name":"测试插件","version":"1.0","entrypoint":"test.exe","args":[],"minHostApiVersion":1,"permissions":[],"ui":{"panels":[]}}
            """);
            return new PluginHost(Installation, manifest, new FakeFactory(Process), Backend, pingInterval: pingInterval, pingTimeout: pingTimeout);
        }

        public async Task StartHostAsync(PluginHost host)
        {
            var start = host.StartAsync();
            var init = await PluginSide.NextRequestAsync();
            await init.RespondAsync(new JsonObject());
            await start;
        }
    }

    private sealed class RecordingBackend : IPluginBackend
    {
        public string LastMethod { get; private set; } = "";
        public string LastInstallationId { get; private set; } = "";

        public Task<JsonObject?> HandleAsync(string installationId, string method, JsonObject? parameters, CancellationToken ct)
        {
            LastInstallationId = installationId;
            LastMethod = method == "mail.accounts.list" ? "plugin-request" : method;
            return Task.FromResult<JsonObject?>(new JsonObject { ["ok"] = true });
        }
    }

    private sealed class FakeFactory(IPluginProcess process) : IPluginProcessFactory
    {
        public IPluginProcess Start(PluginProcessStartInfo startInfo) => process;
    }

    private sealed class FakePluginProcess(Stream input, Stream output, Stream error) : IPluginProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool KillCalled { get; private set; }
        public Stream StandardInput { get; } = input;
        public Stream StandardOutput { get; } = output;
        public Stream StandardError { get; } = error;
        public bool HasExited { get; private set; }
        public int? ExitCode { get; private set; }

        public void Exit(int code)
        {
            HasExited = true;
            ExitCode = code;
            _exited.TrySetResult();
        }

        public Task WaitForExitAsync(CancellationToken ct = default) => _exited.Task.WaitAsync(ct);
        public void KillEntireTree() { KillCalled = true; Exit(-1); }

        public ValueTask DisposeAsync()
        {
            Exit(0);
            return ValueTask.CompletedTask;
        }
    }

    private sealed record PluginMessage(string Method, JsonObject? Params, JsonNode? Id, MemoryPipe Output)
    {
        public async Task RespondAsync(JsonObject result)
        {
            var response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = Id,
                ["result"] = result,
            };
            await Output.WriteAsync(Encoding.UTF8.GetBytes(response.ToJsonString() + "\n"));
        }
    }

    private sealed class PluginSideHarness
    {
        private readonly MemoryPipe _input;
        private readonly MemoryPipe _output;
        private readonly ConcurrentQueue<PluginMessage> _requests = new();
        private readonly ConcurrentQueue<PluginMessage> _notifications = new();
        private readonly ConcurrentQueue<JsonObject> _responses = new();
        private readonly Task _reader;

        public PluginSideHarness(MemoryPipe input, MemoryPipe output)
        {
            _input = input;
            _output = output;
            _reader = Task.Run(ReadLoop);
        }

        public async Task<PluginMessage> NextRequestAsync() => await NextAsync(_requests);
        public async Task<PluginMessage> NextNotificationAsync() => await NextAsync(_notifications);
        public async Task<JsonObject> NextResponseAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (_responses.TryDequeue(out var item)) return item;
                await Task.Delay(10);
            }
            throw new TimeoutException("plugin response timeout");
        }

        public Action<PluginMessage>? OnNotification { get; set; }

        public async Task<JsonObject> CallAsync(string method, JsonObject parameters)
        {
            var id = "p-test-" + Guid.NewGuid().ToString("N");
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters,
            };
            await _output.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (_responses.TryDequeue(out var obj) && obj["id"]?.GetValue<string>() == id)
                    return obj["result"] as JsonObject ?? new JsonObject();
                await Task.Delay(10);
            }
            throw new TimeoutException("plugin response timeout");
        }

        private async Task<PluginMessage> NextAsync(ConcurrentQueue<PluginMessage> queue)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (queue.TryDequeue(out var item)) return item;
                await Task.Delay(10);
            }
            throw new TimeoutException("plugin message timeout");
        }

        private async Task ReadLoop()
        {
            while (true)
            {
                var line = await _input.ReadLineAsync();
                if (line == null) return;
                var obj = JsonNode.Parse(line) as JsonObject;
                if (obj == null) continue;
                if (obj["method"]?.GetValue<string>() is not { } method)
                {
                    _responses.Enqueue(obj);
                    continue;
                }
                var message = new PluginMessage(method, obj["params"] as JsonObject, obj["id"]?.DeepClone(), _output);
                if (obj.ContainsKey("id")) _requests.Enqueue(message);
                else
                {
                    _notifications.Enqueue(message);
                    OnNotification?.Invoke(message);
                }
            }
        }

    }

    /// <summary>内存单向字节管道：一端 Write，另一端 Read；Close 后读端看到 EOF。</summary>
    private sealed class MemoryPipe : Stream
    {
        private readonly object _gate = new();
        private readonly Queue<byte[]> _chunks = new();
        private readonly SemaphoreSlim _available = new(0);
        private byte[]? _current;
        private int _currentOffset;
        private bool _closed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return ValueTask.CompletedTask;
            lock (_gate)
            {
                if (_closed) throw new IOException("pipe closed");
                _chunks.Enqueue(buffer.ToArray());
            }
            _available.Release();
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                byte[]? chunk = null;
                var offset = 0;
                lock (_gate)
                {
                    if (_current != null)
                    {
                        chunk = _current;
                        offset = _currentOffset;
                    }
                    else if (_chunks.Count != 0)
                    {
                        _current = _chunks.Dequeue();
                        _currentOffset = 0;
                        chunk = _current;
                    }
                    else if (_closed)
                    {
                        return 0;
                    }
                }

                if (chunk == null)
                {
                    await _available.WaitAsync(cancellationToken);
                    lock (_gate)
                    {
                        if (_chunks.Count != 0 && _current == null)
                        {
                            _current = _chunks.Dequeue();
                            _currentOffset = 0;
                        }
                    }
                    continue;
                }

                var count = Math.Min(buffer.Length, chunk.Length - offset);
                chunk.AsSpan(offset, count).CopyTo(buffer.Span);
                lock (_gate)
                {
                    _currentOffset += count;
                    if (_currentOffset >= chunk.Length)
                    {
                        _current = null;
                        _currentOffset = 0;
                    }
                }
                return count;
            }
        }

        public async Task<string?> ReadLineAsync()
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                var read = await ReadAsync(one);
                if (read == 0) return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
                if (one[0] == (byte)10) return Encoding.UTF8.GetString(bytes.ToArray());
                bytes.Add(one[0]);
            }
        }

        protected override void Dispose(bool disposing)
        {
            _closed = true;
            _available.Release();
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
