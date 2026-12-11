using System.Text;
using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Reading;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using KeeprawMail.Core.Tests.Fakes;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using MimeKit.Text;
using Xunit.Abstractions;

namespace KeeprawMail.Core.Tests.Sync;

/// <summary>
/// 真实 MailKit 4.18.1 客户端 ↔ 本地脚本化 IMAP 服务器。验证实际发出的 IMAP 命令（UID SEARCH / UID FETCH / BODY.PEEK[section]），
/// 统计命令数与字节数；元数据同步本身仍不下载正文，完整下载由独立后台任务负责。
/// </summary>
public class MailKitSessionTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _out;
    private readonly SyncTestDb _db = new();
    private ScriptedImapServer _server = null!;

    public MailKitSessionTests(ITestOutputHelper output)
    {
        _out = output;
        // 测试数据需要用 gb2312 / gbk 构造邮件（被测代码 BodyTextDecoder 自己会注册）
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public async Task InitializeAsync()
    {
        _server = new ScriptedImapServer();
        await _db.WithAccountsAsync("acc", "acc2");
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _db.Dispose();
    }

    private async Task<ImapClient> ConnectAsync()
    {
        var client = new ImapClient { Timeout = 10000 };
        await client.ConnectAsync("127.0.0.1", _server.Port, SecureSocketOptions.None);
        await client.AuthenticateAsync("user", "pass");
        return client;
    }

    private async Task<MailKitImapSession> SessionAsync() => await MailKitImapSession.CreateAsync(await ConnectAsync());

    private static MimeMessage Simple(int i, string? subject = null, long attachmentBytes = 0)
    {
        var builder = new BodyBuilder { HtmlBody = $"<p>Hello {i}</p>", TextBody = $"Hello {i}" };
        if (attachmentBytes > 0)
            builder.Attachments.Add($"report{i}.pdf", Enumerable.Repeat((byte)(i % 251), (int)attachmentBytes).ToArray(), new ContentType("application", "pdf"));
        var m = new MimeMessage
        {
            Subject = subject ?? $"Message {i}",
            Date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(i),
            Body = builder.ToMessageBody(),
            MessageId = $"m{i}@example.test",
        };
        m.From.Add(new MailboxAddress($"Sender {i}", $"s{i}@example.test"));
        m.To.Add(new MailboxAddress("Me", "me@example.test"));
        return m;
    }

    private int Count(string prefix) => _server.Commands.Count(c => c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task ListMailboxes_PreservesSpecialUse_AndIncludesCustomFolders()
    {
        _server.AddMailbox("INBOX");
        _server.AddMailbox("Sent").SpecialUse = "Sent";
        _server.AddMailbox("Drafts").SpecialUse = "Drafts";
        _server.AddMailbox("Junk").SpecialUse = "Junk";
        _server.AddMailbox("[Gmail]/All Mail").SpecialUse = "Archive";
        _server.AddMailbox("Projects/2026");

        await using var session = await SessionAsync();
        var rows = await session.ListMailboxesAsync(CancellationToken.None);

        Assert.Equal(RemoteMailboxRole.Inbox, rows.Single(x => x.Name == "INBOX").Role);
        Assert.Equal(RemoteMailboxRole.Sent, rows.Single(x => x.Name == "Sent").Role);
        Assert.Equal(RemoteMailboxRole.Drafts, rows.Single(x => x.Name == "Drafts").Role);
        Assert.Equal(RemoteMailboxRole.Junk, rows.Single(x => x.Name == "Junk").Role);
        Assert.Equal(RemoteMailboxRole.Archive, rows.Single(x => x.Name == "[Gmail]/All Mail").Role);
        Assert.Equal(RemoteMailboxRole.None, rows.Single(x => x.Name == "Projects/2026").Role);
    }



    [Fact]
    public async Task ListMailboxes_IncludesNestedFolders_UnderNoSelectParent()
    {
        // QQ 邮箱把用户自己建的文件夹放在“其他文件夹”下面，这一层本身不能打开
        _server.AddMailbox("INBOX");
        _server.AddMailbox("Sent Messages").SpecialUse = "Sent";
        _server.AddMailbox("其他文件夹").NoSelect = true;
        _server.AddMailbox("其他文件夹/发票");
        _server.AddMailbox("其他文件夹/项目");
        _server.AddMailbox("其他文件夹/项目/2026");

        await using var session = await SessionAsync();
        var rows = await session.ListMailboxesAsync(CancellationToken.None);

        Assert.Equal(
            new[] { "INBOX", "Sent Messages", "其他文件夹/发票", "其他文件夹/项目", "其他文件夹/项目/2026" },
            rows.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public async Task NestedFolder_WithNonAsciiName_CanBeOpened()
    {
        _server.AddMailbox("INBOX");
        _server.AddMailbox("其他文件夹").NoSelect = true;
        _server.AddMailbox("其他文件夹/发票");
        _server.Append("其他文件夹/发票", Simple(1, "十二月发票"));

        await using var session = await SessionAsync();
        var snapshot = await session.OpenMailboxAsync("其他文件夹/发票", CancellationToken.None);

        Assert.Equal(1, snapshot.Count);
    }

    [Fact]
    public async Task FetchMetadata_ParsesMessageIdAndInReplyToFromEnvelope()
    {
        _server.AddMailbox("INBOX");
        var reply = Simple(1, "reply");
        reply.InReplyTo = "parent@example.test";
        _server.Append("INBOX", reply);

        await using var session = await SessionAsync();
        await session.OpenMailboxAsync("INBOX", CancellationToken.None);
        var rows = await session.FetchMetadataAsync(new uint[] { 1 }, CancellationToken.None);

        var row = Assert.Single(rows);
        Assert.Equal("m1@example.test", row.MessageId);
        Assert.Equal("parent@example.test", row.InReplyTo);
    }

    [Fact]
    public async Task AppendMessage_UsesImapAppendAndReturnsUid()
    {
        _server.AddMailbox("Sent").SpecialUse = "Sent";
        await using var session = await SessionAsync();
        var message = Simple(1, "APPEND 测试");

        var uid = await session.AppendMessageAsync("Sent", message, seen: true, CancellationToken.None);

        Assert.Equal(1u, uid);
        var stored = Assert.Single(_server.Mailboxes["Sent"].Messages);
        Assert.True(stored.Seen);
        Assert.Equal("APPEND 测试", stored.Parsed.Subject);
        Assert.Contains(_server.Commands, c => c.StartsWith("APPEND ", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EndToEnd_FirstSync_Incremental_AndNoChange_UseUidCommandsOnly()
    {
        _server.AddMailbox("INBOX");
        for (var i = 0; i < 1200; i++) _server.Append("INBOX", Simple(i, attachmentBytes: i % 10 == 0 ? 50_000 : 0));

        await using (var s = await SessionAsync())
        {
            var r = await _db.Engine().SyncAsync(s, "acc", "INBOX");
            Assert.Equal(1200, r.NewMessages);
        }
        Assert.Equal(1, Count("EXAMINE"));
        Assert.Equal(1, Count("UID SEARCH ALL"));
        Assert.Equal(3, _server.Commands.Count(c => c.StartsWith("UID FETCH") && c.Contains("ENVELOPE")));
        Assert.DoesNotContain(_server.Commands, c => c.Contains("BODY[") || c.Contains("BODY.PEEK") || c.Contains("RFC822)") || c.Contains("BODYSTRUCTURE"));
        Assert.Empty(_server.SectionsSent);
        Assert.DoesNotContain(_server.Commands, c => c.StartsWith("FETCH ")); // 不再使用序号 FETCH
        var rows = await _db.MailboxAsync("acc", "INBOX");
        Assert.Equal(1200, rows.Count);
        Assert.Equal("Message 7", rows[7].Subject);
        Assert.Equal("s7@example.test", rows[7].SenderAddress);
        Assert.Equal("Sender 7", rows[7].SenderName);

        // 无变化
        _server.ResetCounters();
        await using (var s = await SessionAsync()) await _db.Engine().SyncAsync(s, "acc", "INBOX");
        _out.WriteLine("no-change commands: " + string.Join(" | ", _server.Commands));
        Assert.Equal(2, _server.MailCommandCount); // EXAMINE + UID FETCH (FLAGS) 最近 200 封
        Assert.Equal(0, _server.Commands.Count(c => c.Contains("ENVELOPE")));
        Assert.Equal(0, Count("UID SEARCH"));

        // 新增 29 封
        for (var i = 1200; i < 1229; i++) _server.Append("INBOX", Simple(i));
        _server.ResetCounters();
        await using (var s = await SessionAsync())
        {
            var r = await _db.Engine().SyncAsync(s, "acc", "INBOX");
            Assert.Equal(29, r.NewMessages);
        }
        Assert.Contains(_server.Commands, c => c.StartsWith("UID SEARCH UID 1201:*"));
        var envelopeFetch = Assert.Single(_server.Commands, c => c.Contains("ENVELOPE"));
        Assert.StartsWith("UID FETCH 1201:1229 ", envelopeFetch);
        Assert.Empty(_server.SectionsSent);
    }

    [Fact]
    public async Task UidSearchStarQuirk_TailDeleted_NoDuplicateFetch()
    {
        _server.AddMailbox("INBOX");
        for (var i = 0; i < 10; i++) _server.Append("INBOX", Simple(i));
        await using (var s = await SessionAsync()) await _db.Engine().SyncAsync(s, "acc", "INBOX");
        var extra = _server.Append("INBOX", Simple(99));
        _server.Expunge("INBOX", extra.Uid); // UIDNEXT=12，但 UID 11 已不存在；"UID 11:*" 会返回最大 UID 10
        _server.ResetCounters();

        await using (var s = await SessionAsync())
        {
            var r = await _db.Engine().SyncAsync(s, "acc", "INBOX");
            Assert.Equal(0, r.NewMessages);
        }
        Assert.Contains(_server.Commands, c => c.StartsWith("UID SEARCH UID 11:*"));
        Assert.DoesNotContain(_server.Commands, c => c.Contains("ENVELOPE"));
        Assert.Equal(11u, (await _db.States.GetAsync("acc", "INBOX"))!.LastProcessedUid);
        Assert.Equal(10, (await _db.MailboxAsync("acc", "INBOX")).Count);
    }

    [Fact]
    public async Task CondStore_ChangedSinceViaMailKit()
    {
        _server.CondStore = true;
        _server.AddMailbox("INBOX");
        for (var i = 0; i < 300; i++) _server.Append("INBOX", Simple(i));
        await using (var s = await SessionAsync())
        {
            Assert.True(s.SupportsCondStore);
            await _db.Engine().SyncAsync(s, "acc", "INBOX");
        }
        Assert.NotNull((await _db.States.GetAsync("acc", "INBOX"))!.HighestModSeq);

        _server.ResetCounters();
        await using (var s = await SessionAsync()) await _db.Engine().SyncAsync(s, "acc", "INBOX");
        Assert.Equal(1, _server.MailCommandCount); // HIGHESTMODSEQ 未变：只有 EXAMINE

        _server.SetFlags("INBOX", 3, seen: true, flagged: true);
        _server.ResetCounters();
        await using (var s = await SessionAsync())
        {
            var r = await _db.Engine().SyncAsync(s, "acc", "INBOX");
            Assert.Equal(1, r.FlagUpdates);
        }
        Assert.Contains(_server.Commands, c => c.StartsWith("UID FETCH 1:300") && c.Contains("CHANGEDSINCE"));
        var row = (await _db.MailboxAsync("acc", "INBOX")).Single(e => e.ImapUid == 3);
        Assert.True(row.IsRead);
        Assert.True(row.IsStarred);
    }

    [Fact]
    public async Task GmailStyleFolderName_ThroughMailKit()
    {
        _server.AddMailbox("INBOX");
        _server.AddMailbox("[Gmail]/Sent Mail");
        _server.Append("[Gmail]/Sent Mail", Simple(1, "已发送的邮件"));
        await using (var s = await SessionAsync())
        {
            var r = await _db.Engine().SyncAsync(s, "acc", "[Gmail]/Sent Mail");
            Assert.Equal(1, r.NewMessages);
        }
        var row = Assert.Single(await _db.MailboxAsync("acc", "[Gmail]/Sent Mail"));
        Assert.Equal("acc|[Gmail]/Sent Mail|1", row.Id);
        Assert.Equal("已发送的邮件", row.Subject);
    }

    [Fact]
    public async Task GmailAccount_WithAppPassword_LogsInWithoutOAuth_AndSyncsItsFolders()
    {
        // Gmail 用“应用专用密码”登录时走普通的密码认证，不需要任何 OAuth Token
        _server.LoginValidator = (user, pass) => user == "someone@gmail.com" && pass == "abcdefghijklmnop";
        _server.AddMailbox("INBOX");
        _server.AddMailbox("[Gmail]/Sent Mail").SpecialUse = "Sent";
        _server.AddMailbox("[Gmail]/All Mail").SpecialUse = "All";
        _server.AddMailbox("[Gmail]/Trash").SpecialUse = "Trash";
        _server.AddMailbox("Work");
        _server.Append("INBOX", Simple(1, "收到的邮件"));
        _server.Append("[Gmail]/Sent Mail", Simple(2, "发出的邮件"));
        _server.Append("[Gmail]/All Mail", Simple(1, "收到的邮件"));
        var credentials = new InMemoryCredentialStore();
        var tokens = new KeeprawMail.Core.Auth.TokenManager(credentials, _ => throw new InvalidOperationException("密码账号不应该用到 OAuth"));

        var report = await new AccountSyncService(_db.Engine()).SyncAsync("acc", "someone@gmail.com", async ct =>
        {
            var client = new ImapClient { Timeout = 10000 };
            await client.ConnectAsync("127.0.0.1", _server.Port, SecureSocketOptions.None, ct);
            await KeeprawMail.Core.Auth.MailAuthenticator.AuthenticateAsync(client, tokens, "acc", "someone@gmail.com",
                isOAuth: false, "abcdefghijklmnop", KeeprawMail.Core.Networking.ProxyEndpoint.Direct, ct);
            var session = await MailKitImapSession.CreateAsync(client);
            var mailboxes = await session.ListMailboxesAsync(ct);
            return new AccountSyncConnection(session, MailboxSyncPlan.SelectFolders(mailboxes, includeGmailAllMail: false), mailboxes);
        });

        Assert.Equal(AccountSyncStatus.Success, report.Status);
        Assert.Empty(_server.OAuthAttempts);
        Assert.Empty(credentials.Data);
        Assert.Equal("收到的邮件", Assert.Single(await _db.MailboxAsync("acc", "INBOX")).Subject);
        Assert.Equal("发出的邮件", Assert.Single(await _db.MailboxAsync("acc", "[Gmail]/Sent Mail")).Subject);
        Assert.Empty(await _db.MailboxAsync("acc", "[Gmail]/All Mail"));
        var catalog = await _db.Emails.GetMailboxesAsync("acc");
        Assert.Equal(RemoteMailboxRole.Sent, catalog.Single(m => m.Name == "[Gmail]/Sent Mail").Role);
        Assert.Contains(catalog, m => m.Name == "Work");
    }

    [Fact]
    public async Task GmailAccount_WrongAppPassword_IsRejected()
    {
        _server.LoginValidator = (_, pass) => pass == "abcdefghijklmnop";
        var client = new ImapClient { Timeout = 10000 };
        await client.ConnectAsync("127.0.0.1", _server.Port, SecureSocketOptions.None);
        var tokens = new KeeprawMail.Core.Auth.TokenManager(new InMemoryCredentialStore(), _ => throw new InvalidOperationException("密码账号不应该用到 OAuth"));

        await Assert.ThrowsAsync<AuthenticationException>(() => KeeprawMail.Core.Auth.MailAuthenticator.AuthenticateAsync(
            client, tokens, "acc", "someone@gmail.com", isOAuth: false, "wrong", KeeprawMail.Core.Networking.ProxyEndpoint.Direct));
        client.Dispose();
    }

    // ---------------------------------------------------------------- 旧同步 vs 新同步：可复现的请求与字节计数

    /// <summary>
    /// 复现 PR1 的旧算法：每个文件夹 FETCH (count-50):* 取最近 50 封邮件头，再对每封 GetMessageAsync(uid) 整封下载。
    /// </summary>
    private static async Task LegacyRefreshAsync(ImapClient client)
    {
        var folder = client.Inbox;
        await folder.OpenAsync(FolderAccess.ReadOnly);
        var start = Math.Max(0, folder.Count - 50);
        var items = await folder.FetchAsync(start, -1, MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate | MessageSummaryItems.UniqueId | MessageSummaryItems.Flags);
        foreach (var item in items.Reverse())
            _ = await folder.GetMessageAsync(item.UniqueId);
    }

    [Fact]
    public async Task RequestCount_LegacyVsIncremental_Measured()
    {
        _server.AddMailbox("INBOX");
        for (var i = 0; i < 500; i++) _server.Append("INBOX", Simple(i, attachmentBytes: i % 5 == 0 ? 200_000 : 0));

        async Task<(int Commands, long Bytes)> Measure(Func<Task> run)
        {
            _server.ResetCounters();
            await run();
            return (_server.MailCommandCount, Interlocked.Read(ref _server.BytesSent));
        }

        var legacy1 = await Measure(async () => { using var c = await ConnectAsync(); await LegacyRefreshAsync(c); });
        var legacy2 = await Measure(async () => { using var c = await ConnectAsync(); await LegacyRefreshAsync(c); });

        var new1 = await Measure(async () => { await using var s = await SessionAsync(); await _db.Engine().SyncAsync(s, "acc", "INBOX"); });
        var new2 = await Measure(async () => { await using var s = await SessionAsync(); await _db.Engine().SyncAsync(s, "acc", "INBOX"); });
        for (var i = 500; i < 510; i++) _server.Append("INBOX", Simple(i));
        var legacy3 = await Measure(async () => { using var c = await ConnectAsync(); await LegacyRefreshAsync(c); });
        var new3 = await Measure(async () => { await using var s = await SessionAsync(); await _db.Engine().SyncAsync(s, "acc", "INBOX"); });

        var report = $@"
场景（500 封，每 5 封带 200 KB 附件；每次刷新新建连接，统计 LOGIN/LIST/CAPABILITY 以外的 IMAP 命令和服务器发送字节）
旧同步 首次刷新        : {legacy1.Commands} 条命令, {legacy1.Bytes:N0} 字节（只覆盖最近 50 封）
旧同步 无变化再刷新    : {legacy2.Commands} 条命令, {legacy2.Bytes:N0} 字节
旧同步 新增 10 封后刷新: {legacy3.Commands} 条命令, {legacy3.Bytes:N0} 字节
新邮件头同步 首次（全部 500 封元数据）: {new1.Commands} 条命令, {new1.Bytes:N0} 字节
新邮件头同步 无变化再刷新    : {new2.Commands} 条命令, {new2.Bytes:N0} 字节
新邮件头同步 新增 10 封后刷新: {new3.Commands} 条命令, {new3.Bytes:N0} 字节
说明：新设计随后还会执行后台完整下载；该任务有意传输完整邮件和附件，见 full-download-metrics.txt。";
        _out.WriteLine(report);
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sync-request-comparison.txt"), report);

        Assert.Equal(52, legacy2.Commands);     // EXAMINE + FETCH + 50 × UID FETCH BODY.PEEK[]
        Assert.True(new2.Commands <= 2);
        Assert.True(new2.Bytes * 100 < legacy2.Bytes);
        Assert.True(new3.Commands <= 4);
        Assert.True(new1.Bytes < legacy1.Bytes);
    }

    [Fact]
    public async Task FullDownload_RequestCount_AndResume_Measured()
    {
        _server.AddMailbox("INBOX");
        for (var i = 0; i < 20; i++) _server.Append("INBOX", Simple(i, attachmentBytes: i % 4 == 0 ? 20_000 : 0));
        await using (var s = await SessionAsync()) await _db.Engine().SyncAsync(s, "acc", "INBOX");

        var downloader = new RawMessageDownloader(_db.Emails, _db.RawStore, async (_, _) => await SessionAsync());
        var downloads = new FullDownloadService(_db.Emails, _db.RawStore, downloader, async (_, _) => await SessionAsync(), _db.Time);

        _server.ResetCounters();
        var first = await downloads.RunOnceAsync("acc", RawDownloadPolicy.Default);
        var firstCommands = _server.MailCommandCount;
        var firstBytes = Interlocked.Read(ref _server.BytesSent);
        var emlBytes = Directory.GetFiles(_db.RawStore.Root, "*.eml", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

        _server.ResetCounters();
        var second = await downloads.RunOnceAsync("acc", RawDownloadPolicy.Default);
        var secondCommands = _server.MailCommandCount;
        var secondBytes = Interlocked.Read(ref _server.BytesSent);

        var report = $@"
完整下载实测（20 封，其中 5 封各带 20 KB 附件；统计 LOGIN/LIST/CAPABILITY 以外的 IMAP 命令和服务器发送字节）
首次完整下载: {firstCommands} 条命令, {firstBytes:N0} 字节；本地 .eml 共 {emlBytes:N0} 字节
完成后再次运行: {secondCommands} 条命令, {secondBytes:N0} 字节（应为 0：已存在的 .eml 不重复下载）
完成/总数/失败/跳过: {first.Completed}/{first.Total}/{first.Failed}/{first.Skipped}；再次完成计数 {second.Completed}/{second.Total}";
        _out.WriteLine(report);
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "full-download-metrics.txt"), report, new UTF8Encoding(false));

        Assert.Equal(20, first.Completed);
        Assert.Equal(0, first.Failed);
        Assert.True(firstBytes >= emlBytes);
        Assert.Equal(0, secondCommands);
        Assert.Equal(0, secondBytes);
    }
}
