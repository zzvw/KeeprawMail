using System.IO.Pipes;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Sync;

namespace KeeprawMail.Core.Mcp;

/// <summary>
/// 一个 MCP profile 的本机命名管道服务。协议处理在 Core；管道实例由调用方工厂创建，
/// Windows 应用工厂负责加“仅当前用户”ACL，测试可以使用普通本机管道。
/// </summary>
public sealed class McpProfileServer : IAsyncDisposable
{
    public const int MaxConcurrentConnections = 4;

    private readonly string _profileId;
    private readonly string _pipeName;
    private readonly ExternalMailAccessService _mail;
    private readonly Func<NamedPipeServerStream> _pipeFactory;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _connectionTasksGate = new();
    private readonly HashSet<Task> _connectionTasks = new();
    private int _activeConnections;
    private int _started;

    public McpProfileServer(
        string profileId,
        string pipeName,
        ExternalMailAccessService mail,
        Func<NamedPipeServerStream> pipeFactory)
    {
        _profileId = profileId;
        _pipeName = pipeName;
        _mail = mail;
        _pipeFactory = pipeFactory;
    }

    public int ActiveConnections => Volatile.Read(ref _activeConnections);
    public string PipeName => _pipeName;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("MCP profile server 只能启动一次。");
        _ = ListenAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _stopped.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (TimeoutException) { DiagnosticLog.Write("mcp", $"pipe stop timeout profile={_profileId}"); }
        Task[] connections;
        lock (_connectionTasksGate) connections = _connectionTasks.ToArray();
        try { await Task.WhenAll(connections).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (TimeoutException) { DiagnosticLog.Write("mcp", $"pipe connections stop timeout profile={_profileId}"); }
        _cts.Dispose();
    }

    private async Task ListenAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var pipe = _pipeFactory();
                try
                {
                    await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                catch (Exception ex)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    DiagnosticLog.Write("mcp", $"pipe accept failed profile={_profileId}: {ex.GetType().Name}");
                    break;
                }

                if (ActiveConnections >= MaxConcurrentConnections)
                {
                    DiagnosticLog.Write("mcp", $"pipe connection rejected: busy profile={_profileId}");
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                Interlocked.Increment(ref _activeConnections);
                var task = HandleConnectionAsync(pipe, _cts.Token);
                lock (_connectionTasksGate) _connectionTasks.Add(task);
                _ = task.ContinueWith(t =>
                {
                    lock (_connectionTasksGate) _connectionTasks.Remove(t);
                }, TaskContinuationOptions.ExecuteSynchronously);
            }
        }
        finally
        {
            _stopped.TrySetResult();
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await using (pipe.ConfigureAwait(false))
            {
                var handler = new McpProtocolHandler(ExternalPrincipalTypes.Mcp, _profileId, _mail);
                await JsonRpcLineConnection.RunAsync(pipe, pipe, handler.HandleAsync, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("mcp", $"pipe connection failed profile={_profileId}: {ex.GetType().Name}");
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }
}
