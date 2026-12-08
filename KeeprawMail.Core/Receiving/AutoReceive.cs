using KeeprawMail.Core.Auth;
using KeeprawMail.Core.Sync;

namespace KeeprawMail.Core.Receiving;

public enum AutoReceiveState { Online, Reconnecting, AuthorizationRequired }

public enum IdleWaitResult { ChangeDetected, TimedOut }

/// <summary>进入 IDLE 前 SELECT / EXAMINE 看到的最高 UID（由 UIDNEXT-1 得出；服务器不给 UIDNEXT 时为 null）。</summary>
public sealed record IdleMailboxState(uint? HighestUid);

/// <summary>专门用于 IMAP IDLE 的连接。它只观察 INBOX，不写本地同步游标；真正写游标的仍是普通账号同步。</summary>
public interface IImapIdleSession : IAsyncDisposable
{
    bool IsConnected { get; }
    bool SupportsIdle { get; }
    Task<IdleMailboxState> OpenMailboxForIdleAsync(string mailboxName, CancellationToken ct);
    Task<IdleWaitResult> WaitForMailboxChangeAsync(string mailboxName, TimeSpan maxWait, CancellationToken ct);
}

public sealed record AutoReceiveOptions
{
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan IdleRenewInterval { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan InitialReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromMinutes(5);
}

public sealed record AutoReceiveAccountStatus(string AccountId, string Email, AutoReceiveState State, string? Error);

public sealed class AutoReceiveNewMailEventArgs : EventArgs
{
    public AutoReceiveNewMailEventArgs(string accountId, string email, IReadOnlyList<string> messageIds)
    {
        AccountId = accountId;
        Email = email;
        MessageIds = messageIds;
    }

    public string AccountId { get; }
    public string Email { get; }
    public IReadOnlyList<string> MessageIds { get; }
}

/// <summary>
/// 自动收信协调器：每个账号一条后台循环。
/// IDLE 连接只负责等待服务器推送；收到推送后调用传入的普通同步委托，因此手动同步、自动同步仍共用同一个
/// AccountSyncService / AccountCriticalSection，不会有两条连接同时写同一文件夹游标。
/// 服务器不支持 IDLE 时按固定间隔轮询。连接失败按逐步拉长的间隔重连；Refresh Token 失效后标成“需要重新授权”。
/// </summary>
public sealed class AutoReceiveService : IAsyncDisposable
{
    private readonly Func<string, CancellationToken, Task<IImapIdleSession>> _connectIdle;
    private readonly Func<string, CancellationToken, Task<AccountSyncReport>> _syncAccount;
    private readonly AutoReceiveOptions _options;
    private readonly Dictionary<string, Runner> _runners = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private bool _disposed;

    public event EventHandler<AutoReceiveAccountStatus>? StateChanged;
    public event EventHandler<AutoReceiveNewMailEventArgs>? NewMailDetected;

    public AutoReceiveService(
        Func<string, CancellationToken, Task<IImapIdleSession>> connectIdle,
        Func<string, CancellationToken, Task<AccountSyncReport>> syncAccount,
        AutoReceiveOptions? options = null)
    {
        _connectIdle = connectIdle;
        _syncAccount = syncAccount;
        _options = options ?? new AutoReceiveOptions();
    }

    public void StartAccount(string accountId, string email)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_runners.ContainsKey(accountId)) return;
            var cts = new CancellationTokenSource();
            var runner = new Runner(cts);
            runner.Task = Task.Run(() => RunAccountAsync(accountId, email, cts.Token));
            _runners.Add(accountId, runner);
        }
    }

    public async Task StopAccountAsync(string accountId)
    {
        Runner? runner;
        lock (_gate)
        {
            if (!_runners.Remove(accountId, out runner)) return;
        }
        runner.Cancellation.Cancel();
        await runner.Task.ConfigureAwait(false);
        runner.Cancellation.Dispose();
    }

    public async Task RestartAccountAsync(string accountId, string email)
    {
        await StopAccountAsync(accountId).ConfigureAwait(false);
        StartAccount(accountId, email);
    }

    public IReadOnlyList<string> RunningAccountIds
    {
        get
        {
            lock (_gate) return _runners.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
    }

    private async Task RunAccountAsync(string accountId, string email, CancellationToken ct)
    {
        IImapIdleSession? idle = null;
        var reconnectDelay = _options.InitialReconnectDelay;
        var initialSyncDone = false;
        uint? inboxCursor = null;
        SetState(accountId, email, AutoReceiveState.Reconnecting, null);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (idle == null || !idle.IsConnected)
                {
                    if (idle != null) await idle.DisposeAsync().ConfigureAwait(false);
                    idle = await _connectIdle(accountId, ct).ConfigureAwait(false);
                }

                if (!initialSyncDone)
                {
                    var first = await _syncAccount(accountId, ct).ConfigureAwait(false);
                    ThrowForFatal(first);
                    inboxCursor = first.UidCursors.TryGetValue("INBOX", out var firstCursor) ? firstCursor : inboxCursor;
                    RaiseNewMail(accountId, email, first);
                    initialSyncDone = true;
                }

                SetState(accountId, email, AutoReceiveState.Online, null);

                AccountSyncReport report;
                if (idle.SupportsIdle)
                {
                    var idleState = await idle.OpenMailboxForIdleAsync("INBOX", ct).ConfigureAwait(false);
                    var missedBeforeIdle = inboxCursor is uint cursor && idleState.HighestUid is uint highest && highest > cursor;
                    if (!missedBeforeIdle)
                    {
                        var wait = await idle.WaitForMailboxChangeAsync("INBOX", _options.IdleRenewInterval, ct).ConfigureAwait(false);
                        if (wait == IdleWaitResult.TimedOut) continue;
                    }
                    report = await _syncAccount(accountId, ct).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(_options.PollInterval, ct).ConfigureAwait(false);
                    report = await _syncAccount(accountId, ct).ConfigureAwait(false);
                }

                ThrowForFatal(report);
                inboxCursor = report.UidCursors.TryGetValue("INBOX", out var reportCursor) ? reportCursor : inboxCursor;
                RaiseNewMail(accountId, email, report);
                reconnectDelay = _options.InitialReconnectDelay;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsAuthorizationRequired(ex))
            {
                SetState(accountId, email, AutoReceiveState.AuthorizationRequired, ex.Message);
                break;
            }
            catch (Exception ex)
            {
                if (idle != null)
                {
                    await idle.DisposeAsync().ConfigureAwait(false);
                    idle = null;
                }
                SetState(accountId, email, AutoReceiveState.Reconnecting, ex.Message);
                try
                {
                    await Task.Delay(reconnectDelay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                reconnectDelay = TimeSpan.FromTicks(Math.Min(reconnectDelay.Ticks * 2, _options.MaxReconnectDelay.Ticks));
            }
        }

        if (idle != null) await idle.DisposeAsync().ConfigureAwait(false);
    }

    private void RaiseNewMail(string accountId, string email, AccountSyncReport report)
    {
        if (report.NewMessageIds.Count > 0)
            NewMailDetected?.Invoke(this, new AutoReceiveNewMailEventArgs(accountId, email, report.NewMessageIds.ToArray()));
    }

    private static void ThrowForFatal(AccountSyncReport report)
    {
        if (report.Fatal != null) throw report.Fatal;
        var inboxFailure = report.FolderFailures.FirstOrDefault(f => f.Folder.Equals("INBOX", StringComparison.OrdinalIgnoreCase));
        if (inboxFailure != null && !report.UidCursors.ContainsKey("INBOX"))
            throw new MailSyncException(inboxFailure.Stage, inboxFailure.Message);
    }

    private static bool IsAuthorizationRequired(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is OAuthReauthorizationRequiredException) return true;
        }
        return false;
    }

    private void SetState(string accountId, string email, AutoReceiveState state, string? error)
        => StateChanged?.Invoke(this, new AutoReceiveAccountStatus(accountId, email, state, error));

    public async ValueTask DisposeAsync()
    {
        List<Runner> runners;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            runners = _runners.Values.ToList();
            _runners.Clear();
        }
        foreach (var runner in runners) runner.Cancellation.Cancel();
        await Task.WhenAll(runners.Select(r => r.Task)).ConfigureAwait(false);
        foreach (var runner in runners) runner.Cancellation.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AutoReceiveService));
    }

    private sealed class Runner
    {
        public Runner(CancellationTokenSource cancellation) => Cancellation = cancellation;
        public CancellationTokenSource Cancellation { get; }
        public Task Task { get; set; } = System.Threading.Tasks.Task.CompletedTask;
    }
}
