using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Search;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using KeeprawMail.Core.Tests.Fakes;

namespace KeeprawMail.Core.Tests.Sync;

/// <summary>服务器文件夹目录核对：新增、改名（表现为旧文件夹消失 + 新文件夹出现）、删除、Gmail All Mail 开关、列表 / 搜索共用范围筛选。</summary>
public class MailboxCatalogTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private readonly FakeImapServer _server = new();

    public async Task InitializeAsync() => await _db.WithAccountsAsync("acc");
    public Task DisposeAsync() { _db.Dispose(); return Task.CompletedTask; }

    private async Task<AccountSyncReport> SyncAsync(bool includeGmailAllMail = false, IReadOnlyList<string>? folderOrder = null)
    {
        var service = new AccountSyncService(_db.Engine());
        return await service.SyncAsync("acc", "acc@example.test", async ct =>
        {
            var session = _server.CreateSession();
            var mailboxes = await session.ListMailboxesAsync(ct);
            var folders = folderOrder ?? MailboxSyncPlan.SelectFolders(mailboxes, includeGmailAllMail);
            return new AccountSyncConnection(session, folders, mailboxes);
        });
    }

    private async Task<List<string>> CatalogNamesAsync() =>
        (await _db.Emails.GetMailboxesAsync("acc")).Select(m => m.Name).ToList();

    [Fact]
    public async Task FolderAddedOnServer_AppearsInCatalog_AndItsMailSyncs()
    {
        _server.Mailbox("INBOX").Add("inbox");
        var first = await SyncAsync();
        Assert.Equal(AccountSyncStatus.Success, first.Status);
        Assert.Equal(new[] { "INBOX" }, await CatalogNamesAsync());

        _server.Mailbox("Projects").Add("project mail");
        var second = await SyncAsync();
        Assert.Equal(AccountSyncStatus.Success, second.Status);

        var rows = await _db.Emails.GetMailboxesAsync("acc");
        Assert.Equal(new[] { "INBOX", "Projects" }, rows.Select(r => r.Name));
        Assert.Equal(RemoteMailboxRole.None, rows.Single(r => r.Name == "Projects").Role);
        Assert.Equal("project mail", (await _db.MailboxAsync("acc", "Projects")).Single().Subject);
    }

    [Fact]
    public async Task FolderRenameOnServer_OldLocalCopyRemoved_NewFolderAppears()
    {
        _server.Mailbox("INBOX").Add("inbox");
        _server.Mailbox("Projects").Add("old project mail");
        Assert.Equal(AccountSyncStatus.Success, (await SyncAsync()).Status);
        Assert.Single(await _db.MailboxAsync("acc", "Projects"));

        // IMAP LIST 不提供稳定的文件夹身份：改名在协议上表现为旧名称消失、新名称出现。
        _server.Mailboxes.TryRemove("Projects", out _);
        _server.Mailbox("Renamed Projects").Add("new project mail");
        Assert.Equal(AccountSyncStatus.Success, (await SyncAsync()).Status);

        Assert.Equal(new[] { "INBOX", "Renamed Projects" }, await CatalogNamesAsync());
        Assert.Empty(await _db.MailboxAsync("acc", "Projects"));
        Assert.Equal("new project mail", (await _db.MailboxAsync("acc", "Renamed Projects")).Single().Subject);
        Assert.Equal(0, await _db.ScalarAsync("SELECT COUNT(*) FROM MailboxSyncState WHERE AccountId = 'acc' AND MailboxName = 'Projects'"));
    }

    [Fact]
    public async Task FolderDeletedOnServer_LocalRowsAndDownloadedFileRemoved()
    {
        _server.Mailbox("INBOX").Add("inbox");
        _server.Mailbox("Projects").Add("project mail");
        Assert.Equal(AccountSyncStatus.Success, (await SyncAsync()).Status);
        var row = (await _db.MailboxAsync("acc", "Projects")).Single();
        var path = await _db.Cache.WriteTextAsync(_db.Cache.GetBodyPath("acc", row.Id), "raw project mail");
        await _db.Emails.UpdateRawMessageAsync(row.Id, path, 16, "project mail");
        Assert.True(File.Exists(path));

        _server.Mailboxes.TryRemove("Projects", out _);
        Assert.Equal(AccountSyncStatus.Success, (await SyncAsync()).Status);

        Assert.Equal(new[] { "INBOX" }, await CatalogNamesAsync());
        Assert.Empty(await _db.MailboxAsync("acc", "Projects"));
        Assert.False(File.Exists(path));
        Assert.Equal(0, await _db.ScalarAsync("SELECT COUNT(*) FROM EmailSearchDocuments WHERE EmailId = '" + row.Id + "'"));
    }

    [Fact]
    public async Task SpecialUseRoles_AreStoredInCatalog()
    {
        _server.Mailbox("INBOX").Add("inbox");
        _server.Mailbox("Sent").Add("sent");
        _server.Mailbox("Drafts").Add("draft");
        _server.Mailbox("Junk").Add("junk");
        _server.Mailbox("Trash").Add("trash");
        Assert.Equal(AccountSyncStatus.Success, (await SyncAsync()).Status);

        var rows = await _db.Emails.GetMailboxesAsync("acc");
        Assert.Equal(RemoteMailboxRole.Inbox, rows.Single(r => r.Name == "INBOX").Role);
        Assert.Equal(RemoteMailboxRole.Sent, rows.Single(r => r.Name == "Sent").Role);
        Assert.Equal(RemoteMailboxRole.Drafts, rows.Single(r => r.Name == "Drafts").Role);
        Assert.Equal(RemoteMailboxRole.Junk, rows.Single(r => r.Name == "Junk").Role);
        Assert.Equal(RemoteMailboxRole.Trash, rows.Single(r => r.Name == "Trash").Role);
    }

    [Fact]
    public void GmailAllMail_ExcludedByDefault_CanBeEnabled()
    {
        var folders = new[]
        {
            new RemoteMailboxInfo("INBOX", RemoteMailboxRole.Inbox),
            new RemoteMailboxInfo("[Gmail]/All Mail", RemoteMailboxRole.Archive),
            new RemoteMailboxInfo("Archive", RemoteMailboxRole.Archive),
        };

        Assert.Equal(new[] { "INBOX", "Archive" }, MailboxSyncPlan.SelectFolders(folders, includeGmailAllMail: false));
        Assert.Equal(new[] { "INBOX", "[Gmail]/All Mail", "Archive" }, MailboxSyncPlan.SelectFolders(folders, includeGmailAllMail: true));
    }

    [Fact]
    public async Task FirstSync_InboxRunsBeforeOtherFolders_EvenWhenInputIsUnordered()
    {
        foreach (var name in new[] { "INBOX", "Alpha", "Zed" }) _server.Mailbox(name).Add(name + " mail");
        var report = await SyncAsync(folderOrder: new[] { "Zed", "Alpha", "INBOX" });
        Assert.Equal(AccountSyncStatus.Success, report.Status);
        lock (_server.OpenOrder)
            Assert.Equal(new[] { "INBOX", "Alpha", "Zed" }, _server.OpenOrder.Take(3));
    }

    [Fact]
    public async Task ListAndScopedSearch_UseSameMailListScope()
    {
        var inbox = new StoredEmail { Id = EmailIdentity.Build("acc", "INBOX", 1), AccountId = "acc", Mailbox = "INBOX", ImapUid = 1, Subject = "alpha inbox", Date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var project = new StoredEmail { Id = EmailIdentity.Build("acc", "Projects", 1), AccountId = "acc", Mailbox = "Projects", ImapUid = 1, Subject = "alpha project", Date = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero) };
        var otherAccount = new StoredEmail { Id = EmailIdentity.Build("other", "Projects", 1), AccountId = "other", Mailbox = "Projects", ImapUid = 1, Subject = "alpha other", Date = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero) };
        await _db.WithAccountsAsync("other");
        await _db.Emails.SaveAsync(new[] { inbox, project, otherAccount });
        await new MailSearchIndexer(_db.Cs).ProcessPendingAsync();

        var allInboxes = await _db.Emails.GetPageAsync(MailListScope.AllInboxes, 20, 0);
        Assert.Equal(new[] { "alpha inbox" }, allInboxes.Items.Select(x => x.Subject));

        var scope = new MailListScope("acc", "Projects");
        var page = await _db.Emails.GetPageAsync(scope, 20, 0);
        Assert.Equal(new[] { "alpha project" }, page.Items.Select(x => x.Subject));
        var inboxScope = await _db.Emails.GetPageAsync(new MailListScope("acc", "INBOX"), 20, 0);
        Assert.Equal(new[] { "alpha inbox" }, inboxScope.Items.Select(x => x.Subject));

        Assert.True(MailSearchQuery.TryParse("alpha", out var query, out var error), error);
        var unscoped = await _db.Emails.SearchAsync(query!, 20, 0);
        Assert.Equal(3, unscoped.TotalCount);
        var scoped = await _db.Emails.SearchAsync(query!, 20, 0, scope: scope);
        Assert.Equal(new[] { "alpha project" }, scoped.Items.Select(x => x.Subject));
    }
}
