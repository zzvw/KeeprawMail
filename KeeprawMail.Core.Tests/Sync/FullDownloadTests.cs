using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Reading;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using KeeprawMail.Core.Tests.Fakes;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace KeeprawMail.Core.Tests.Sync;

/// <summary>完整 .eml 落地：真实 MailKit 客户端连接本地 ScriptedImapServer，存储是真实 SQLite 与真实文件。</summary>
public class FullDownloadTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private ScriptedImapServer _server = null!;

    public async Task InitializeAsync()
    {
        _server = new ScriptedImapServer();
        _server.AddMailbox("INBOX");
        await _db.WithAccountsAsync("acc");
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _db.Dispose();
    }

    private async Task<MailKitImapSession> SessionAsync()
    {
        var client = new ImapClient { Timeout = 10000 };
        await client.ConnectAsync("127.0.0.1", _server.Port, SecureSocketOptions.None);
        await client.AuthenticateAsync("user", "pass");
        return await MailKitImapSession.CreateAsync(client);
    }

    private static MimeMessage Simple(int i, long attachmentBytes = 0)
    {
        var builder = new BodyBuilder
        {
            HtmlBody = $"<p>正文 {i} local-first</p>",
            TextBody = $"正文 {i} local-first",
        };
        if (attachmentBytes > 0)
            builder.Attachments.Add($"file{i}.bin", Enumerable.Repeat((byte)(i + 7), (int)attachmentBytes).ToArray(), new ContentType("application", "octet-stream"));
        var m = new MimeMessage
        {
            Subject = $"完整邮件 {i}",
            Date = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).AddMinutes(i),
            Body = builder.ToMessageBody(),
        };
        m.From.Add(new MailboxAddress("发件人", $"sender{i}@example.test"));
        m.To.Add(new MailboxAddress("我", "me@example.test"));
        return m;
    }

    private RawMessageDownloader Downloader() =>
        new(_db.Emails, _db.RawStore, async (_, _) => await SessionAsync());

    private FullDownloadService Downloads(RawMessageDownloader? downloader = null)
    {
        downloader ??= Downloader();
        return new FullDownloadService(_db.Emails, _db.RawStore, downloader, async (_, _) => await SessionAsync(), _db.Time);
    }

    private async Task SyncHeadersAsync()
    {
        await using var s = await SessionAsync();
        await _db.Engine().SyncAsync(s, "acc", "INBOX");
    }

    [Fact]
    public async Task FullDownload_WritesCompleteEml_ByAccountAndMailbox_NewestFirst()
    {
        var appended = new List<ScriptedImapServer.Message>();
        for (var i = 1; i <= 3; i++) appended.Add(_server.Append("INBOX", Simple(i, attachmentBytes: i == 2 ? 2048 : 0)));
        await SyncHeadersAsync();
        Assert.Empty(_server.SectionsSent); // 元数据同步本身仍不下载正文

        _server.ResetCounters();
        var result = await Downloads().RunOnceAsync("acc", RawDownloadPolicy.Default);

        Assert.Equal(3, result.Total);
        Assert.Equal(3, result.Completed);
        Assert.Equal(0, result.Failed);
        Assert.Equal(new uint[] { 3, 2, 1 }, _server.SectionsSent.Select(s => s.Uid)); // 新到旧
        Assert.All(_server.SectionsSent, s => Assert.Equal("", s.Section)); // BODY.PEEK[] 整封原文
        Assert.All(_server.Commands.Where(c => c.Contains("BODY", StringComparison.OrdinalIgnoreCase) && c.Contains("FETCH", StringComparison.OrdinalIgnoreCase)), c => Assert.Contains("BODY.PEEK[]", c, StringComparison.OrdinalIgnoreCase));

        var rows = await _db.MailboxAsync("acc", "INBOX");
        Assert.All(rows, r => Assert.Equal(MailDownloadState.Complete, r.BodyState));
        foreach (var serverMessage in appended)
        {
            var row = rows.Single(r => r.ImapUid == serverMessage.Uid);
            Assert.EndsWith(Path.Combine("INBOX", serverMessage.Uid + ".eml"), row.BodyLocalPath);
            Assert.True(_db.RawStore.IsInside(row.BodyLocalPath));
            Assert.Equal(serverMessage.Raw, await File.ReadAllBytesAsync(row.BodyLocalPath));
            Assert.Equal(serverMessage.Raw.LongLength, row.BodySize);
            var local = await LocalMailReader.LoadAsync(row.BodyLocalPath);
            Assert.Contains("正文 " + serverMessage.Uid, local.Body);
            Assert.Contains("local-first", row.Snippet);
            if (serverMessage.Uid == 2)
            {
                var attachment = Assert.Single(local.Attachments, a => a.FileName == "file2.bin");
                var target = Path.Combine(_db.Root, "saved-attachment.bin");
                await LocalMailReader.SaveAttachmentAsync(row.BodyLocalPath, attachment.Index, target);
                Assert.Equal(Enumerable.Repeat((byte)9, 2048).ToArray(), await File.ReadAllBytesAsync(target)); // 附件内容从本地 .eml 解码，不再访问服务器
                Assert.True(row.HasAttachment);
                var page = ReaderDocument.Build(row.Subject, row.SenderName, row.SenderAddress, "", local.Body, local.IsHtml, local.Attachments, actionToken: "T");
                Assert.Contains($"keepraw-attachment-open:T-{attachment.Index}", page);
                Assert.Contains($"keepraw-attachment-save:T-{attachment.Index}", page);
            }
        }

        _server.ResetCounters();
        var firstRow = rows.Single(r => r.ImapUid == 1);
        var offlineOpen = await Downloader().EnsureAsync(RawMessageRequest.From(firstRow)!);
        Assert.True(offlineOpen.Success);
        Assert.True(offlineOpen.FromCache);
        Assert.Empty(_server.Commands); // 已有完整 .eml 时打开邮件不连接服务器，断网也能看
    }

    [Fact]
    public async Task FullDownload_ConnectionDropThenResume_DoesNotRedownloadCompletedMessages()
    {
        for (var i = 1; i <= 3; i++) _server.Append("INBOX", Simple(i));
        await SyncHeadersAsync();
        _server.RawFetchFault = uid => uid == 2 ? "DROP" : null;

        var first = await Downloads().RunOnceAsync("acc", RawDownloadPolicy.Default);
        Assert.Equal(2, first.Completed); // UID 3 最新先完成；UID 2 断线失败后换新连接继续 UID 1
        Assert.Equal(1, first.Failed);
        Assert.Equal(new uint[] { 3, 1 }, _server.SectionsSent.Select(s => s.Uid));

        _server.RawFetchFault = null;
        _server.ResetCounters();
        var second = await Downloads().RunOnceAsync("acc", RawDownloadPolicy.Default);

        Assert.Equal(3, second.Completed);
        Assert.Equal(0, second.Failed);
        Assert.Equal(new uint[] { 2 }, _server.SectionsSent.Select(s => s.Uid)); // 已完成的 UID 3 / UID 1 不重复下载
        var rows = await _db.MailboxAsync("acc", "INBOX");
        Assert.Equal(3, rows.Count(r => r.BodyState == MailDownloadState.Complete && File.Exists(r.BodyLocalPath)));
    }


    [Fact]
    public async Task CopiedBackup_IndexHasOldAbsolutePath_UsesCurrentEmlWithoutNetwork()
    {
        _server.Append("INBOX", Simple(1));
        await SyncHeadersAsync();
        var result = await Downloads().RunOnceAsync("acc", RawDownloadPolicy.Default);
        Assert.Equal(1, result.Completed);
        var row = (await _db.MailboxAsync("acc", "INBOX")).Single();
        var correctPath = row.BodyLocalPath;
        var stalePath = Path.Combine(Path.GetTempPath(), "old-machine", "Emails", "acc", "INBOX", "1.eml");
        await _db.ExecAsync($"UPDATE Emails SET BodyLocalPath = {QuoteSql(stalePath)} WHERE Id = {QuoteSql(row.Id)}");

        _server.ResetCounters();
        var opened = await Downloader().EnsureAsync(RawMessageRequest.From(row)!);

        Assert.True(opened.Success, opened.Error);
        Assert.True(opened.FromCache);
        Assert.Equal(correctPath, opened.BodyLocalPath);
        Assert.Empty(_server.Commands); // 数据目录换位置后仍能按 账号/文件夹/UID 找到现有 .eml，不重新下载
        Assert.Equal(correctPath, (await _db.Emails.GetByIdAsync(row.Id))!.BodyLocalPath);
    }

    private static string QuoteSql(string value) => "'" + value.Replace("'", "''") + "'";

    [Fact]
    public async Task ServerDelete_ThenSync_LocalEmlDeleted()
    {
        _server.Append("INBOX", Simple(1));
        _server.Append("INBOX", Simple(2));
        await SyncHeadersAsync();
        var result = await Downloads().RunOnceAsync("acc", RawDownloadPolicy.Default);
        Assert.Equal(2, result.Completed);
        var doomed = (await _db.MailboxAsync("acc", "INBOX")).Single(r => r.ImapUid == 1);
        Assert.True(File.Exists(doomed.BodyLocalPath));

        _server.Expunge("INBOX", 1);
        await SyncHeadersAsync();

        Assert.Null(await _db.Emails.GetByIdAsync(doomed.Id));
        Assert.False(File.Exists(doomed.BodyLocalPath));
        var kept = (await _db.MailboxAsync("acc", "INBOX")).Single(r => r.ImapUid == 2);
        Assert.True(File.Exists(kept.BodyLocalPath));
    }

    [Fact]
    public async Task Rebuild_FromEmlFolder_RestoresMessageCountAndContent()
    {
        _server.Append("INBOX", Simple(1, attachmentBytes: 128));
        _server.Append("INBOX", Simple(2));
        await SyncHeadersAsync();
        var result = await Downloads().RunOnceAsync("acc", RawDownloadPolicy.Default);
        Assert.Equal(2, result.Completed);
        var before = await _db.MailboxAsync("acc", "INBOX");
        var expected = before.ToDictionary(r => r.Id, r => (r.Subject, r.Snippet, Bytes: File.ReadAllBytes(r.BodyLocalPath)));

        var dbPath = Path.Combine(_db.Root, "keepraw.db");
        SqliteConnection.ClearAllPools();
        File.Delete(dbPath);
        await _db.Repo.EnsureSchemaAsync();

        var rebuilt = await new RawMailRebuilder(_db.Cs, _db.RawStore).RebuildAsync();
        Assert.Equal(2, rebuilt);
        var rows = await _db.MailboxAsync("acc", "INBOX");
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
        {
            var want = expected[row.Id];
            Assert.Equal(want.Subject, row.Subject);
            Assert.Equal(want.Snippet, row.Snippet);
            Assert.Equal(want.Bytes, await File.ReadAllBytesAsync(row.BodyLocalPath));
            Assert.Equal(MailDownloadState.Complete, row.BodyState);
            var local = await LocalMailReader.LoadAsync(row.BodyLocalPath);
            Assert.Contains("local-first", local.Snippet);
        }
    }
    [Fact]
    public async Task DownloadPolicy_RecentDaysAndSizeLimit_SkipsOnlyExcludedMessages()
    {
        var smallMessage = Simple(1);
        smallMessage.Date = _db.Time.GetUtcNow();
        var small = _server.Append("INBOX", smallMessage);
        var oldMessage = Simple(2);
        oldMessage.Date = _db.Time.GetUtcNow().AddDays(-10);
        var old = _server.Append("INBOX", oldMessage);
        var largeMessage = Simple(3, attachmentBytes: 4096);
        largeMessage.Date = _db.Time.GetUtcNow();
        var large = _server.Append("INBOX", largeMessage);
        await SyncHeadersAsync();

        var maxBytes = large.Raw.LongLength - 1;
        var result = await Downloads().RunOnceAsync("acc", new RawDownloadPolicy(FullDownloadScope.RecentDays, 7, maxBytes));

        var rows = await _db.MailboxAsync("acc", "INBOX");
        Assert.Equal(1, result.Completed);
        Assert.Equal(1, result.Total);
        Assert.Equal(2, result.Skipped);
        Assert.Equal(MailDownloadState.Complete, rows.Single(r => r.ImapUid == small.Uid).BodyState);
        Assert.Equal(MailDownloadState.Skipped, rows.Single(r => r.ImapUid == old.Uid).BodyState);
        Assert.Equal(MailDownloadState.Skipped, rows.Single(r => r.ImapUid == large.Uid).BodyState);
        Assert.Equal(new uint[] { small.Uid }, _server.SectionsSent.Select(x => x.Uid)); // 被策略排除的邮件不下载

        // “先只下邮件头”不是禁止下载：用户打开这一封时优先下载完整 .eml。
        var largeRow = rows.Single(r => r.ImapUid == large.Uid);
        var opened = await Downloader().EnsureAsync(RawMessageRequest.From(largeRow)!);
        Assert.True(opened.Success);
        Assert.True(File.Exists(opened.BodyLocalPath));
        Assert.Equal(MailDownloadState.Complete, (await _db.Emails.GetByIdAsync(largeRow.Id))!.BodyState);
    }


    [Theory]
    [InlineData("INBOX")]
    [InlineData("Archive/2026")]
    [InlineData("中文 文件夹/账单 & 发票")]
    [InlineData("./../CON")]
    [InlineData("/leading//empty/")]
    public void MailboxPathEncoding_RoundTrips(string mailbox)
    {
        var encoded = RawMailStore.EncodeMailboxPath(mailbox);
        var roundTripped = string.Join('/', encoded.Split(Path.DirectorySeparatorChar).Select(RawMailStore.DecodeSegment));
        Assert.Equal(mailbox, roundTripped);
        Assert.DoesNotContain("..", encoded.Split(Path.DirectorySeparatorChar));
    }

    private sealed class SlowRawSession : IImapMailSession
    {
        private readonly int _delayMs;
        public SlowRawSession(int delayMs) => _delayMs = delayMs;
        public bool IsConnected => true;
        public bool SupportsCondStore => false;
        public bool SupportsQResync => false;
        public bool SupportsUidPlus => false;
        public Task<MailboxSnapshot> OpenMailboxAsync(string mailboxName, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<uint>> SearchUidsFromAsync(uint minUid, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<uint>> SearchAllUidsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemoteMessage>> FetchMetadataAsync(IReadOnlyList<uint> uids, CancellationToken ct) => throw new NotSupportedException();
        public Task<FlagFetchResult> FetchFlagsAsync(uint minUid, uint maxUid, ulong? changedSince, CancellationToken ct) => throw new NotSupportedException();
        public async Task FetchRawMessageAsync(string mailboxName, uint uid, Stream output, CancellationToken ct)
        {
            await Task.Delay(_delayMs, ct);
            var bytes = System.Text.Encoding.UTF8.GetBytes(
                "From: Slow <slow@example.test>\r\n"
                + "Subject: slow " + uid + "\r\n"
                + "Content-Type: text/plain\r\n\r\n"
                + "slow body " + uid);
            await output.WriteAsync(bytes, ct);
        }
        public Task<uint?> AppendMessageAsync(string mailboxName, MimeKit.MimeMessage message, bool seen, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemoteMailboxInfo>> ListMailboxesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetSeenAsync(string mailboxName, IReadOnlyList<uint> uids, bool seen, CancellationToken ct) => throw new NotSupportedException();
        public Task SetFlaggedAsync(string mailboxName, IReadOnlyList<uint> uids, bool flagged, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<UidMapping>> MoveMessagesAsync(string sourceMailbox, IReadOnlyList<uint> uids, string destinationMailbox, CancellationToken ct) => throw new NotSupportedException();
        public Task PermanentlyDeleteMessagesAsync(string mailboxName, IReadOnlyList<uint> uids, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private async Task SeedPendingRowsAsync(int count)
    {
        await _db.Emails.SaveAsync(Enumerable.Range(1, count).Select(i => new StoredEmail
        {
            Id = EmailIdentity.Build("acc", "INBOX", (uint)i),
            AccountId = "acc",
            Mailbox = "INBOX",
            ImapUid = (uint)i,
            Subject = "slow " + i,
            Date = DateTimeOffset.UtcNow.AddMinutes(-i),
        }).ToList());
    }

    private (FullDownloadService Service, TaskCompletionSource<FullDownloadProgress> Final) SlowService(int delayMs)
    {
        var final = new TaskCompletionSource<FullDownloadProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloader = new RawMessageDownloader(_db.Emails, _db.RawStore, (_, _) => Task.FromResult<IImapMailSession>(new SlowRawSession(delayMs)));
        var service = new FullDownloadService(_db.Emails, _db.RawStore, downloader, (_, _) => Task.FromResult<IImapMailSession>(new SlowRawSession(delayMs)), _db.Time);
        service.ProgressChanged += (_, p) => { if (!p.Active) final.TrySetResult(p); };
        return (service, final);
    }

    private async Task<T> WaitAsync<T>(Task<T> task)
    {
        // Windows CI 并行跑完整套件时线程池和计时器可能明显变慢；这里等的是后台任务结果，不是 UI 响应，给足调度余量。
        var done = await Task.WhenAny(task, Task.Delay(15000));
        if (!ReferenceEquals(task, done))
        {
            var rows = await _db.MailboxAsync("acc", "INBOX");
            Assert.Fail("等待超时；下载状态=" + string.Join(";", rows.Select(r => $"{r.ImapUid}:{r.BodyState}:{r.BodyError}")));
        }
        return await task;
    }

    [Fact]
    public async Task FullDownload_PauseAndResume_StopsBetweenMessagesThenContinues()
    {
        await SeedPendingRowsAsync(5);
        var (service, final) = SlowService(150);
        var first = new TaskCompletionSource<FullDownloadProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ProgressChanged += (_, p) => { if (p.Active && p.Completed + p.Failed > 0) first.TrySetResult(p); };

        Assert.True(service.Start("acc", RawDownloadPolicy.Default));
        await WaitAsync(first.Task);
        service.PauseAll();
        await Task.Delay(100);
        var pausedFiles = Directory.Exists(_db.RawStore.Root) ? Directory.GetFiles(_db.RawStore.Root, "*.eml", SearchOption.AllDirectories).Length : 0;
        var debugRows = await _db.MailboxAsync("acc", "INBOX");
        Assert.True(pausedFiles >= 1 && pausedFiles <= 2, $"files={pausedFiles}; rows=" + string.Join(";", debugRows.Select(r => $"{r.ImapUid}:{r.BodyState}:{r.BodyError}"))); // 暂停指令到达时至多已有一封正在进行
        await Task.Delay(250); // 让暂停前已经开始的一封完成；暂停不应让第三封开始
        var settledFiles = Directory.GetFiles(_db.RawStore.Root, "*.eml", SearchOption.AllDirectories).Length;
        Assert.InRange(settledFiles, pausedFiles, 2);
        await Task.Delay(400);
        var stillPausedFiles = Directory.GetFiles(_db.RawStore.Root, "*.eml", SearchOption.AllDirectories).Length;
        Assert.Equal(settledFiles, stillPausedFiles); // 暂停期间不开始新的网络下载

        service.ResumeAll();
        var done = await WaitAsync(final.Task);
        Assert.Equal(5, done.Completed);
        Assert.Equal(0, done.Failed);
        Assert.Equal(5, Directory.GetFiles(_db.RawStore.Root, "*.eml", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task FullDownload_Cancel_KeepsCompletedFilesAndDoesNotFinishRest()
    {
        await SeedPendingRowsAsync(5);
        var (service, final) = SlowService(150);
        var first = new TaskCompletionSource<FullDownloadProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ProgressChanged += (_, p) => { if (p.Active && p.Completed + p.Failed > 0) first.TrySetResult(p); };

        Assert.True(service.Start("acc", RawDownloadPolicy.Default));
        await WaitAsync(first.Task);
        service.Cancel("acc");
        var done = await WaitAsync(final.Task);
        Assert.Equal("已取消", done.Message);
        var count = Directory.GetFiles(_db.RawStore.Root, "*.eml", SearchOption.AllDirectories).Length;
        Assert.InRange(count, 1, 4);

        // 再次启动就是断点续传：已完成文件不重复写，剩余邮件继续。
        var second = SlowService(1);
        var result = await second.Service.RunOnceAsync("acc", RawDownloadPolicy.Default);
        Assert.Equal(5, result.Completed);
        Assert.Equal(0, result.Failed);
        Assert.Equal(5, Directory.GetFiles(_db.RawStore.Root, "*.eml", SearchOption.AllDirectories).Length);
    }

}

