using KeeprawMail.Core.Auth;
using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Receiving;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using KeeprawMail.Core.Tests.Fakes;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;

namespace KeeprawMail.Core.Tests.Sync;

public class AutoReceiveTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private ScriptedImapServer _server = null!;

    public async Task InitializeAsync()
    {
        _server = new ScriptedImapServer();
        await _db.WithAccountsAsync("acc");
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _db.Dispose();
    }

    private async Task<ImapClient> ConnectPlainAsync(CancellationToken ct = default)
    {
        var client = new ImapClient { Timeout = 10000 };
        await client.ConnectAsync("127.0.0.1", _server.Port, SecureSocketOptions.None, ct);
        await client.AuthenticateAsync("user", "pass", ct);
        return client;
    }

    private async Task<MailKitImapSession> PlainSessionAsync(CancellationToken ct = default) =>
        await MailKitImapSession.CreateAsync(await ConnectPlainAsync(ct), enableQResync: false, ct: ct);

    private static MimeMessage Simple(int i)
    {
        var m = new MimeMessage
        {
            Subject = "新邮件 " + i,
            Date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(i),
            Body = new TextPart("plain") { Text = "正文 " + i },
            MessageId = $"m{i}@example.test",
        };
        m.From.Add(new MailboxAddress("发件人 " + i, $"s{i}@example.test"));
        m.To.Add(new MailboxAddress("Me", "me@example.test"));
        return m;
    }

    private AutoReceiveService CreateService(
        Func<string, CancellationToken, Task<IImapIdleSession>> idleFactory,
        AccountSyncService syncService,
        AccountCriticalSection critical)
    {
        return new AutoReceiveService(
            idleFactory,
            (accountId, ct) => syncService.SyncAsync(accountId, "acc@example.test", async token =>
            {
                var session = await PlainSessionAsync(token);
                return new AccountSyncConnection(session, new[] { "INBOX" });
            }, null, ct),
            new AutoReceiveOptions
            {
                IdleRenewInterval = TimeSpan.FromSeconds(30),
                PollInterval = TimeSpan.FromMilliseconds(80),
                InitialReconnectDelay = TimeSpan.FromMilliseconds(20),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(80),
            });
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(30);
        }
        throw new TimeoutException("等待超时：" + what);
    }

    [Fact]
    public async Task IdlePush_TriggersIncrementalSync_AndReportsOnlyTheNewMail()
    {
        _server.AddMailbox("INBOX");
        _server.Append("INBOX", Simple(1));
        var critical = new AccountCriticalSection();
        var syncService = new AccountSyncService(_db.Engine(), criticalSection: critical);
        var notifications = new List<AutoReceiveNewMailEventArgs>();
        await using var auto = CreateService(async (_, ct) => await PlainSessionAsync(ct), syncService, critical);
        auto.NewMailDetected += (_, e) => notifications.Add(e);

        auto.StartAccount("acc", "acc@example.test");
        await WaitUntilAsync(async () => (await _db.MailboxAsync("acc", "INBOX")).Count == 1, "首次同步");
        await WaitUntilAsync(() => Task.FromResult(_server.Commands.Count(c => c.StartsWith("IDLE", StringComparison.OrdinalIgnoreCase)) >= 1), "进入 IDLE");

        _server.Append("INBOX", Simple(2));
        await WaitUntilAsync(async () => (await _db.MailboxAsync("acc", "INBOX")).Count == 2, "IDLE 新邮件同步");
        await WaitUntilAsync(() => Task.FromResult(notifications.Count >= 1), "IDLE 新邮件通知");

        Assert.Contains(_server.Commands, c => c.StartsWith("IDLE", StringComparison.OrdinalIgnoreCase));
        var notice = Assert.Single(notifications);
        Assert.Equal(new[] { EmailIdentity.Build("acc", "INBOX", 2) }, notice.MessageIds);
        var rows = await _db.Emails.GetByIdsAsync(notice.MessageIds);
        Assert.Equal("新邮件 2", Assert.Single(rows).Subject);
    }

    [Fact]
    public async Task FirstIncrementalSync_AfterOfflineArrival_RaisesNewMailNotification()
    {
        _server.AddMailbox("INBOX");
        _server.Append("INBOX", Simple(1));
        var critical = new AccountCriticalSection();
        var syncService = new AccountSyncService(_db.Engine(), criticalSection: critical);

        async Task<AccountSyncReport> SyncOnceAsync(CancellationToken ct) =>
            await syncService.SyncAsync("acc", "acc@example.test", async token =>
            {
                var session = await PlainSessionAsync(token);
                return new AccountSyncConnection(session, new[] { "INBOX" });
            }, null, ct);

        await SyncOnceAsync(CancellationToken.None);
        _server.Append("INBOX", Simple(2));

        var notifications = new List<AutoReceiveNewMailEventArgs>();
        await using var auto = CreateService(async (_, ct) => await PlainSessionAsync(ct), syncService, critical);
        auto.NewMailDetected += (_, e) => notifications.Add(e);
        auto.StartAccount("acc", "acc@example.test");

        await WaitUntilAsync(() => Task.FromResult(notifications.Count >= 1), "离线期间到达邮件的通知");
        Assert.Equal(new[] { EmailIdentity.Build("acc", "INBOX", 2) }, notifications[0].MessageIds);
    }

    [Fact]
    public async Task MailArrivingAfterSync_BeforeIdleEntry_IsCaughtByUidComparison()
    {
        _server.AddMailbox("INBOX");
        _server.Append("INBOX", Simple(1));
        var critical = new AccountCriticalSection();
        var syncService = new AccountSyncService(_db.Engine(), criticalSection: critical);
        var openCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = new List<AutoReceiveNewMailEventArgs>();

        await using var auto = new AutoReceiveService(
            async (_, ct) => new GatedIdleSession(await PlainSessionAsync(ct), openCalled, allowOpen.Task),
            (accountId, ct) => syncService.SyncAsync(accountId, "acc@example.test", async token =>
            {
                var session = await PlainSessionAsync(token);
                return new AccountSyncConnection(session, new[] { "INBOX" });
            }, null, ct),
            new AutoReceiveOptions
            {
                IdleRenewInterval = TimeSpan.FromSeconds(30),
                InitialReconnectDelay = TimeSpan.FromMilliseconds(20),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(80),
            });
        auto.NewMailDetected += (_, e) => notifications.Add(e);

        auto.StartAccount("acc", "acc@example.test");
        await openCalled.Task;
        _server.Append("INBOX", Simple(2));
        allowOpen.SetResult();

        await WaitUntilAsync(async () => (await _db.MailboxAsync("acc", "INBOX")).Count == 2, "进入 IDLE 前到达邮件的补同步");
        await WaitUntilAsync(() => Task.FromResult(notifications.Count >= 1), "补同步通知");
        var notice = Assert.Single(notifications);
        Assert.Equal(new[] { EmailIdentity.Build("acc", "INBOX", 2) }, notice.MessageIds);
    }

    [Fact]
    public async Task ServerWithoutIdle_UsesConfiguredPollingInterval()
    {
        _server.Idle = false;
        _server.AddMailbox("INBOX");
        _server.Append("INBOX", Simple(1));
        var critical = new AccountCriticalSection();
        var syncService = new AccountSyncService(_db.Engine(), criticalSection: critical);
        var notifications = new List<AutoReceiveNewMailEventArgs>();
        await using var auto = CreateService(async (_, ct) => await PlainSessionAsync(ct), syncService, critical);
        auto.NewMailDetected += (_, e) => notifications.Add(e);

        auto.StartAccount("acc", "acc@example.test");
        await WaitUntilAsync(async () => (await _db.MailboxAsync("acc", "INBOX")).Count == 1, "首次同步");

        _server.Append("INBOX", Simple(2));
        await WaitUntilAsync(async () => (await _db.MailboxAsync("acc", "INBOX")).Count == 2, "轮询新邮件同步");
        await WaitUntilAsync(() => Task.FromResult(notifications.Count >= 1), "轮询新邮件通知");

        Assert.DoesNotContain(_server.Commands, c => c.StartsWith("IDLE", StringComparison.OrdinalIgnoreCase));
        var notice = Assert.Single(notifications);
        Assert.Equal(new[] { EmailIdentity.Build("acc", "INBOX", 2) }, notice.MessageIds);
    }

    [Fact]
    public async Task DroppedIdleConnection_ReconnectsAutomatically()
    {
        _server.AddMailbox("INBOX");
        _server.Append("INBOX", Simple(1));
        var critical = new AccountCriticalSection();
        var syncService = new AccountSyncService(_db.Engine(), criticalSection: critical);
        var states = new List<AutoReceiveAccountStatus>();
        await using var auto = CreateService(async (_, ct) => await PlainSessionAsync(ct), syncService, critical);
        auto.StateChanged += (_, s) => { lock (states) states.Add(s); };

        auto.StartAccount("acc", "acc@example.test");
        await WaitUntilAsync(() => Task.FromResult(_server.Commands.Count(c => c.StartsWith("IDLE", StringComparison.OrdinalIgnoreCase)) >= 1), "第一次 IDLE");

        _server.DropConnections();
        await WaitUntilAsync(() => Task.FromResult(_server.Commands.Count(c => c.StartsWith("IDLE", StringComparison.OrdinalIgnoreCase)) >= 2), "IDLE 断线重连");

        lock (states)
        {
            Assert.Contains(states, s => s.State == AutoReceiveState.Reconnecting);
            Assert.Contains(states, s => s.State == AutoReceiveState.Online);
        }
    }

    [Fact]
    public async Task ExpiredOAuthToken_IsRefreshed_WhenIdleConnectionReconnects()
    {
        _server.AddMailbox("INBOX");
        _server.Append("INBOX", Simple(1));
        var store = new InMemoryCredentialStore();
        var refresher = new CountingRefresher();
        var tokens = new TokenManager(store, refresher);
        await tokens.SaveAsync("acc", new OAuthTokenSet("refresh-token", "token-1", DateTimeOffset.UtcNow.AddHours(1)));
        string accepted = "token-1";
        _server.OAuthValidator = (user, token) => user == "acc@example.test" && token == accepted;

        async Task<MailKitImapSession> OAuthSessionAsync(CancellationToken ct)
        {
            var client = new ImapClient { Timeout = 10000 };
            await client.ConnectAsync("127.0.0.1", _server.Port, SecureSocketOptions.None, ct);
            await MailAuthenticator.AuthenticateAsync(client, tokens, "acc", "acc@example.test", true, null, ProxyEndpoint.Direct, ct);
            return await MailKitImapSession.CreateAsync(client, enableQResync: false, ct: ct);
        }

        var critical = new AccountCriticalSection();
        var syncService = new AccountSyncService(_db.Engine(), criticalSection: critical);
        await using var auto = new AutoReceiveService(
            async (_, ct) => await OAuthSessionAsync(ct),
            (accountId, ct) => syncService.SyncAsync(accountId, "acc@example.test", async token =>
            {
                var session = await OAuthSessionAsync(token);
                return new AccountSyncConnection(session, new[] { "INBOX" });
            }, null, ct),
            new AutoReceiveOptions
            {
                IdleRenewInterval = TimeSpan.FromSeconds(30),
                InitialReconnectDelay = TimeSpan.FromMilliseconds(20),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(80),
            });

        auto.StartAccount("acc", "acc@example.test");
        await WaitUntilAsync(() => Task.FromResult(_server.Commands.Count(c => c.StartsWith("IDLE", StringComparison.OrdinalIgnoreCase)) >= 1), "第一次 OAuth IDLE");
        Assert.Equal(0, refresher.Count);

        // 让保存的 token-1 过期；服务器也只接受刷新后的 token-2，然后切断当前 IDLE 连接。
        await tokens.SaveAsync("acc", new OAuthTokenSet("refresh-token", "token-1", DateTimeOffset.UtcNow.AddMinutes(-10)));
        accepted = "token-2";
        _server.DropConnections();

        await WaitUntilAsync(() => Task.FromResult(refresher.Count >= 1 && _server.Commands.Count(c => c.StartsWith("IDLE", StringComparison.OrdinalIgnoreCase)) >= 2), "Token 刷新后重连 IDLE");
        Assert.Contains(_server.OAuthAttempts, x => x.Token == "token-2");
    }

    [Fact]
    public async Task RefreshTokenRejected_MarksAuthorizationRequired_AndStopsReconnecting()
    {
        _server.AddMailbox("INBOX");
        var store = new InMemoryCredentialStore();
        var refresher = new CountingRefresher { ThrowAuthorizationRequired = true };
        var tokens = new TokenManager(store, refresher);
        await tokens.SaveAsync("acc", new OAuthTokenSet("refresh-token", "token-1", DateTimeOffset.UtcNow.AddMinutes(-10)));

        async Task<MailKitImapSession> OAuthSessionAsync(CancellationToken ct)
        {
            var client = new ImapClient { Timeout = 10000 };
            await client.ConnectAsync("127.0.0.1", _server.Port, SecureSocketOptions.None, ct);
            await MailAuthenticator.AuthenticateAsync(client, tokens, "acc", "acc@example.test", true, null, ProxyEndpoint.Direct, ct);
            return await MailKitImapSession.CreateAsync(client, enableQResync: false, ct: ct);
        }

        var critical = new AccountCriticalSection();
        var syncService = new AccountSyncService(_db.Engine(), criticalSection: critical);
        var states = new List<AutoReceiveAccountStatus>();
        await using var auto = new AutoReceiveService(
            async (_, ct) => await OAuthSessionAsync(ct),
            (accountId, ct) => syncService.SyncAsync(accountId, "acc@example.test", async token =>
            {
                var session = await OAuthSessionAsync(token);
                return new AccountSyncConnection(session, new[] { "INBOX" });
            }, null, ct),
            new AutoReceiveOptions
            {
                InitialReconnectDelay = TimeSpan.FromMilliseconds(20),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(40),
            });
        auto.StateChanged += (_, s) => { lock (states) states.Add(s); };

        auto.StartAccount("acc", "acc@example.test");
        await WaitUntilAsync(() =>
        {
            lock (states) return Task.FromResult(states.Any(s => s.State == AutoReceiveState.AuthorizationRequired));
        }, "需要重新授权状态");
        var attempts = refresher.Count;
        await Task.Delay(120);
        Assert.Equal(attempts, refresher.Count);
    }

    private sealed class GatedIdleSession : IImapIdleSession
    {
        private readonly IImapIdleSession _inner;
        private readonly TaskCompletionSource _openCalled;
        private readonly Task _allowOpen;

        public GatedIdleSession(IImapIdleSession inner, TaskCompletionSource openCalled, Task allowOpen)
        {
            _inner = inner;
            _openCalled = openCalled;
            _allowOpen = allowOpen;
        }

        public bool IsConnected => _inner.IsConnected;
        public bool SupportsIdle => _inner.SupportsIdle;

        public async Task<IdleMailboxState> OpenMailboxForIdleAsync(string mailboxName, CancellationToken ct)
        {
            _openCalled.TrySetResult();
            await _allowOpen.WaitAsync(ct);
            return await _inner.OpenMailboxForIdleAsync(mailboxName, ct);
        }

        public Task<IdleWaitResult> WaitForMailboxChangeAsync(string mailboxName, TimeSpan maxWait, CancellationToken ct) =>
            _inner.WaitForMailboxChangeAsync(mailboxName, maxWait, ct);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class CountingRefresher : ITokenRefresher
    {
        public int Count;
        public bool ThrowAuthorizationRequired { get; set; }
        public Task<TokenRefreshResult> RefreshAsync(string refreshToken, ProxyEndpoint proxy, CancellationToken cancellationToken)
        {
            Count++;
            if (ThrowAuthorizationRequired) throw new OAuthReauthorizationRequiredException("acc", "invalid_grant");
            return Task.FromResult(new TokenRefreshResult("token-2", DateTimeOffset.UtcNow.AddHours(1), null));
        }
    }

}
