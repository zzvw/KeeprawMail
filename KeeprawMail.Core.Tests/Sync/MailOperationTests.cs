using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Operations;
using KeeprawMail.Core.Search;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using KeeprawMail.Core.Tests.Fakes;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;

namespace KeeprawMail.Core.Tests.Sync;

/// <summary>邮件写操作：真实 MailKit 连接本地 ScriptedImapServer，本地状态用真实 SQLite 与真实 .eml 文件断言。</summary>
public class MailOperationTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private ScriptedImapServer _server = null!;
    private int _connections;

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
        _connections++;
        return await MailKitImapSession.CreateAsync(client);
    }

    private MailOperationService Service() =>
        new(_db.Emails, _db.RawStore, async (_, _) => await SessionAsync(), new AccountCriticalSection());

    private static MimeMessage Simple(int i)
    {
        var m = new MimeMessage
        {
            Subject = $"操作邮件 {i}",
            Date = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).AddMinutes(i),
            Body = new TextPart("plain") { Text = $"正文内容 {i}" },
        };
        m.From.Add(new MailboxAddress("发件人", $"sender{i}@example.test"));
        m.To.Add(new MailboxAddress("我", "me@example.test"));
        return m;
    }

    private async Task<List<StoredEmail>> SeedDownloadedAsync(int count)
    {
        for (var i = 1; i <= count; i++) _server.Append("INBOX", Simple(i));
        await using var session = await SessionAsync();
        await _db.Engine().SyncAsync(session, "acc", "INBOX");
        var downloader = new RawMessageDownloader(_db.Emails, _db.RawStore, async (_, _) => await SessionAsync());
        var downloads = new FullDownloadService(_db.Emails, _db.RawStore, downloader, async (_, _) => await SessionAsync(), _db.Time);
        var result = await downloads.RunOnceAsync("acc", RawDownloadPolicy.Default);
        Assert.Equal(count, result.Completed);
        var rows = await _db.MailboxAsync("acc", "INBOX");
        Assert.Equal(count, rows.Count);
        return rows;
    }

    private static List<MailOperationTarget> Targets(IEnumerable<StoredEmail> rows) =>
        rows.Select(r => new MailOperationTarget(r.AccountId, r.Id, r.Mailbox, r.ImapUid!.Value)).ToList();

    private async Task IndexAllAsync()
    {
        var progress = await new MailSearchIndexer(_db.Cs).ProcessPendingAsync();
        Assert.Equal(0, progress.Failed);
    }

    private static string Sql(string value) => "'" + value.Replace("'", "''") + "'";

    [Fact]
    public async Task Delete_MovesBatchToTrash_ServerDatabaseEmlAndSearchMoveTogether()
    {
        var trash = _server.AddMailbox("Trash");
        trash.SpecialUse = "Trash";
        var rows = await SeedDownloadedAsync(3);
        await IndexAllAsync();
        _connections = 0;
        var oldPaths = rows.Select(r => r.BodyLocalPath).ToList();

        var result = await Service().DeleteAsync(Targets(rows));

        Assert.True(result.Success, string.Join(" | ", result.Failures.Select(f => f.Error)));
        Assert.Equal(3, result.SucceededIds.Count);
        Assert.Equal(1, _connections); // 三封邮件同账号同文件夹，只开一条连接、发送一个批量 UID MOVE
        Assert.Equal(1, _server.Commands.Count(c => c.StartsWith("UID MOVE ", StringComparison.OrdinalIgnoreCase)));
        Assert.Empty(_server.Mailboxes["INBOX"].Messages);
        Assert.Equal(3, _server.Mailboxes["Trash"].Messages.Count);
        Assert.Empty(await _db.MailboxAsync("acc", "INBOX"));
        var movedRows = await _db.MailboxAsync("acc", "Trash");
        Assert.Equal(3, movedRows.Count);
        Assert.All(movedRows, row =>
        {
            Assert.True(File.Exists(row.BodyLocalPath), row.BodyLocalPath);
            Assert.EndsWith(Path.Combine("Trash", row.ImapUid + ".eml"), row.BodyLocalPath);
        });
        Assert.All(oldPaths, path => Assert.False(File.Exists(path)));
        foreach (var row in movedRows)
        {
            var docs = await _db.ScalarAsync($"SELECT COUNT(*) FROM EmailSearchDocuments WHERE EmailId = {Sql(row.Id)}");
            Assert.Equal(1, docs); // 搜索文档在同一事务中改到新邮件 ID，移动后立即可搜
        }
    }

    [Theory]
    [InlineData("NO")]
    [InlineData("DROP")]
    public async Task Delete_ServerRefusesOrDisconnects_LocalAndServerUnchanged(string fault)
    {
        var trash = _server.AddMailbox("Trash");
        trash.SpecialUse = "Trash";
        var rows = await SeedDownloadedAsync(2);
        _server.OperationFault = command => command.StartsWith("UID MOVE", StringComparison.OrdinalIgnoreCase) ? fault : null;

        var result = await Service().DeleteAsync(Targets(rows));

        Assert.Empty(result.SucceededIds);
        Assert.Equal(2, result.Failures.Count);
        Assert.Equal(2, _server.Mailboxes["INBOX"].Messages.Count);
        Assert.Empty(_server.Mailboxes["Trash"].Messages);
        var local = await _db.MailboxAsync("acc", "INBOX");
        Assert.Equal(rows.Select(r => r.Id).OrderBy(x => x), local.Select(r => r.Id).OrderBy(x => x));
        Assert.All(local, row => Assert.True(File.Exists(row.BodyLocalPath)));
    }

    [Fact]
    public async Task Delete_InTrash_PermanentlyDeletesServerDatabaseAndEml()
    {
        var trash = _server.AddMailbox("Trash");
        trash.SpecialUse = "Trash";
        var rows = await SeedDownloadedAsync(1);
        var first = await Service().DeleteAsync(Targets(rows));
        Assert.True(first.Success, string.Join(" | ", first.Failures.Select(f => f.Error)));
        var trashRows = await _db.MailboxAsync("acc", "Trash");
        var trashRow = Assert.Single(trashRows);
        var path = trashRow.BodyLocalPath;
        Assert.True(File.Exists(path));

        var second = await Service().DeleteAsync(Targets(trashRows));

        Assert.True(second.Success, string.Join(" | ", second.Failures.Select(f => f.Error)));
        Assert.Equal(1, _server.Commands.Count(c => c.StartsWith("UID EXPUNGE ", StringComparison.OrdinalIgnoreCase)));
        Assert.Empty(_server.Mailboxes["Trash"].Messages);
        Assert.Null(await _db.Emails.GetByIdAsync(trashRow.Id));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Move_ToChosenFolder_BatchesUidsAndMovesCompleteEml()
    {
        _server.AddMailbox("Work");
        var rows = await SeedDownloadedAsync(2);
        var originalBytes = await File.ReadAllBytesAsync(rows[0].BodyLocalPath);
        _connections = 0;

        var result = await Service().MoveAsync(Targets(rows), "Work");

        Assert.True(result.Success, string.Join(" | ", result.Failures.Select(f => f.Error)));
        Assert.Equal(1, _connections);
        Assert.Equal(1, _server.Commands.Count(c => c.StartsWith("UID MOVE ", StringComparison.OrdinalIgnoreCase)));
        Assert.Empty(_server.Mailboxes["INBOX"].Messages);
        Assert.Equal(2, _server.Mailboxes["Work"].Messages.Count);
        var moved = await _db.MailboxAsync("acc", "Work");
        Assert.Equal(2, moved.Count);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(moved.Single(r => r.Subject == rows[0].Subject).BodyLocalPath));
        foreach (var row in rows) Assert.Null(await _db.Emails.GetByIdAsync(row.Id));
    }

    [Fact]
    public async Task Move_WhenServerOmitsUidMapping_ThatMessageStaysLocalAndIsReported()
    {
        _server.AddMailbox("Work");
        var rows = await SeedDownloadedAsync(2);
        var missing = rows[1];
        Assert.Equal(1, _server.Mailboxes["INBOX"].Messages.RemoveAll(m => m.Uid == missing.ImapUid!.Value));

        var result = await Service().MoveAsync(Targets(rows), "Work");

        Assert.Single(result.SucceededIds);
        var failure = Assert.Single(result.Failures);
        Assert.Equal(missing.Id, failure.Target.EmailId);
        Assert.Contains("目标 UID 映射", failure.Error);
        Assert.Empty(_server.Mailboxes["INBOX"].Messages); // 服务器上真实存在的一封已移走；缺失 UID 没有映射，只在本地保留并报告
        Assert.Single(_server.Mailboxes["Work"].Messages);
        var inbox = await _db.MailboxAsync("acc", "INBOX");
        Assert.Single(inbox);
        Assert.Equal(missing.Id, inbox[0].Id);
    }

    [Theory]
    [InlineData("NO")]
    [InlineData("DROP")]
    public async Task Move_ServerRefusesOrDisconnects_LocalAndServerUnchanged(string fault)
    {
        _server.AddMailbox("Work");
        var rows = await SeedDownloadedAsync(2);
        _server.OperationFault = command => command.StartsWith("UID MOVE", StringComparison.OrdinalIgnoreCase) ? fault : null;

        var result = await Service().MoveAsync(Targets(rows), "Work");

        Assert.Empty(result.SucceededIds);
        Assert.Equal(2, result.Failures.Count);
        Assert.Equal(2, _server.Mailboxes["INBOX"].Messages.Count);
        Assert.Empty(_server.Mailboxes["Work"].Messages);
        Assert.Equal(2, (await _db.MailboxAsync("acc", "INBOX")).Count);
        Assert.Empty(await _db.MailboxAsync("acc", "Work"));
    }

    [Fact]
    public async Task Archive_Gmail_RemovesFromInboxIntoAllMail()
    {
        var allMail = _server.AddMailbox("[Gmail]/All Mail");
        allMail.SpecialUse = "Archive";
        var rows = await SeedDownloadedAsync(2);

        var result = await Service().ArchiveAsync(Targets(rows), isGmail: true);

        Assert.True(result.Success, string.Join(" | ", result.Failures.Select(f => f.Error)));
        Assert.Empty(_server.Mailboxes["INBOX"].Messages);
        Assert.Equal(2, _server.Mailboxes["[Gmail]/All Mail"].Messages.Count);
        Assert.Equal(2, (await _db.MailboxAsync("acc", "[Gmail]/All Mail")).Count);
        Assert.Empty(await _db.MailboxAsync("acc", "INBOX"));
    }

    [Fact]
    public async Task Archive_NonGmailWithoutArchiveFolder_FailsBeforeServerOrLocalChange()
    {
        var rows = await SeedDownloadedAsync(1);

        var result = await Service().ArchiveAsync(Targets(rows), isGmail: false);

        Assert.Empty(result.SucceededIds);
        var failure = Assert.Single(result.Failures);
        Assert.Contains("没有 Archive 文件夹", failure.Error);
        Assert.Single(_server.Mailboxes["INBOX"].Messages);
        Assert.Single(await _db.MailboxAsync("acc", "INBOX"));
    }

    [Theory]
    [InlineData("NO")]
    [InlineData("DROP")]
    public async Task Archive_ServerRefusesOrDisconnects_LocalAndServerUnchanged(string fault)
    {
        var archive = _server.AddMailbox("Archive");
        archive.SpecialUse = "Archive";
        var rows = await SeedDownloadedAsync(2);
        _server.OperationFault = command => command.StartsWith("UID MOVE", StringComparison.OrdinalIgnoreCase) ? fault : null;

        var result = await Service().ArchiveAsync(Targets(rows), isGmail: false);

        Assert.Empty(result.SucceededIds);
        Assert.Equal(2, result.Failures.Count);
        Assert.Equal(2, _server.Mailboxes["INBOX"].Messages.Count);
        Assert.Empty(_server.Mailboxes["Archive"].Messages);
        Assert.Equal(2, (await _db.MailboxAsync("acc", "INBOX")).Count);
    }

    [Fact]
    public async Task MarkReadAndUnread_ServerSuccess_LocalFlagsMatch()
    {
        var rows = await SeedDownloadedAsync(2);
        _connections = 0;

        var read = await Service().SetReadAsync(Targets(rows), read: true);
        Assert.True(read.Success, string.Join(" | ", read.Failures.Select(f => f.Error)));
        Assert.All(_server.Mailboxes["INBOX"].Messages, m => Assert.True(m.Seen));
        Assert.All(await _db.MailboxAsync("acc", "INBOX"), r => Assert.True(r.IsRead));

        var unread = await Service().SetReadAsync(Targets(rows), read: false);
        Assert.True(unread.Success, string.Join(" | ", unread.Failures.Select(f => f.Error)));
        Assert.All(_server.Mailboxes["INBOX"].Messages, m => Assert.False(m.Seen));
        Assert.All(await _db.MailboxAsync("acc", "INBOX"), r => Assert.False(r.IsRead));
        Assert.Equal(1, _server.Commands.Count(c => c.StartsWith("UID STORE ", StringComparison.OrdinalIgnoreCase) && c.Contains("+FLAGS")));
        Assert.Equal(1, _server.Commands.Count(c => c.StartsWith("UID STORE ", StringComparison.OrdinalIgnoreCase) && c.Contains("-FLAGS")));
    }

    [Theory]
    [InlineData("NO")]
    [InlineData("DROP")]
    public async Task MarkRead_ServerRefusesOrDisconnects_LocalAndServerUnchanged(string fault)
    {
        var rows = await SeedDownloadedAsync(2);
        _server.OperationFault = command => command.StartsWith("UID STORE", StringComparison.OrdinalIgnoreCase) ? fault : null;

        var result = await Service().SetReadAsync(Targets(rows), read: true);

        Assert.Empty(result.SucceededIds);
        Assert.Equal(2, result.Failures.Count);
        Assert.All(_server.Mailboxes["INBOX"].Messages, m => Assert.False(m.Seen));
        Assert.All(await _db.MailboxAsync("acc", "INBOX"), r => Assert.False(r.IsRead));
    }

    [Fact]
    public async Task StarAndUnstar_ServerSuccess_LocalFlagsMatch()
    {
        var rows = await SeedDownloadedAsync(2);

        var starred = await Service().SetStarredAsync(Targets(rows), starred: true);
        Assert.True(starred.Success, string.Join(" | ", starred.Failures.Select(f => f.Error)));
        Assert.All(_server.Mailboxes["INBOX"].Messages, m => Assert.True(m.Flagged));
        Assert.All(await _db.MailboxAsync("acc", "INBOX"), r => Assert.True(r.IsStarred));

        var unstarred = await Service().SetStarredAsync(Targets(rows), starred: false);
        Assert.True(unstarred.Success, string.Join(" | ", unstarred.Failures.Select(f => f.Error)));
        Assert.All(_server.Mailboxes["INBOX"].Messages, m => Assert.False(m.Flagged));
        Assert.All(await _db.MailboxAsync("acc", "INBOX"), r => Assert.False(r.IsStarred));
    }

    [Theory]
    [InlineData("NO")]
    [InlineData("DROP")]
    public async Task Star_ServerRefusesOrDisconnects_LocalAndServerUnchanged(string fault)
    {
        var rows = await SeedDownloadedAsync(2);
        _server.OperationFault = command => command.StartsWith("UID STORE", StringComparison.OrdinalIgnoreCase) ? fault : null;

        var result = await Service().SetStarredAsync(Targets(rows), starred: true);

        Assert.Empty(result.SucceededIds);
        Assert.Equal(2, result.Failures.Count);
        Assert.All(_server.Mailboxes["INBOX"].Messages, m => Assert.False(m.Flagged));
        Assert.All(await _db.MailboxAsync("acc", "INBOX"), r => Assert.False(r.IsStarred));
    }

    [Fact]
    public async Task LocalImportedMessage_FlagUpdatesWriteOnlyLocalDatabaseWithoutImapConnection()
    {
        var row = await SeedLocalImportAsync();
        _connections = 0;
        var target = new MailOperationTarget(row.AccountId, row.Id, row.Mailbox, row.ImapUid!.Value, IsLocal: true);

        var read = await Service().SetReadAsync(new[] { target }, read: true);
        Assert.True(read.Success, string.Join(" | ", read.Failures.Select(f => f.Error)));
        Assert.True((await _db.Emails.GetByIdAsync(row.Id))!.IsRead);

        var starred = await Service().SetStarredAsync(new[] { target }, starred: true);
        Assert.True(starred.Success, string.Join(" | ", starred.Failures.Select(f => f.Error)));
        Assert.True((await _db.Emails.GetByIdAsync(row.Id))!.IsStarred);
        Assert.Equal(0, _connections);
    }

    [Fact]
    public async Task LocalImportedMessage_DeleteFailsBeforeAnyImapConnectionAndKeepsLocalFile()
    {
        var row = await SeedLocalImportAsync();
        _connections = 0;
        var target = new MailOperationTarget(row.AccountId, row.Id, row.Mailbox, row.ImapUid!.Value, IsLocal: true);

        var result = await Service().DeleteAsync(new[] { target });

        Assert.Empty(result.SucceededIds);
        var failure = Assert.Single(result.Failures);
        Assert.Contains("本地导入邮件只在本地", failure.Error);
        Assert.NotNull(await _db.Emails.GetByIdAsync(row.Id));
        Assert.True(File.Exists(row.BodyLocalPath));
        Assert.Equal(0, _connections);
    }

    [Fact]
    public async Task LocalImportedMessage_MoveFailsBeforeAnyImapConnectionAndKeepsLocalFile()
    {
        var row = await SeedLocalImportAsync();
        _connections = 0;
        var target = new MailOperationTarget(row.AccountId, row.Id, row.Mailbox, row.ImapUid!.Value, IsLocal: true);

        var result = await Service().MoveAsync(new[] { target }, "Archive");

        Assert.Empty(result.SucceededIds);
        var failure = Assert.Single(result.Failures);
        Assert.Contains("本地导入邮件只在本地", failure.Error);
        Assert.NotNull(await _db.Emails.GetByIdAsync(row.Id));
        Assert.True(File.Exists(row.BodyLocalPath));
        Assert.Equal(0, _connections);
    }

    private async Task<StoredEmail> SeedLocalImportAsync()
    {
        var source = Path.Combine(_db.Root, "local-import.eml");
        await File.WriteAllTextAsync(source,
            "From: A <a@example.test>\r\nSubject: local import\r\nDate: Fri, 02 Jan 2026 03:04:05 +0000\r\n\r\nlocal body\r\n",
            System.Text.Encoding.UTF8);
        var imported = await new LocalMailTransferService(_db.Cs, _db.RawStore).ImportEmlFilesAsync("acc", "INBOX", new[] { source });
        var row = await _db.Emails.GetByIdAsync(imported.EmailIds[0]);
        Assert.NotNull(row);
        Assert.True(row!.IsLocal);
        return row;
    }
}
