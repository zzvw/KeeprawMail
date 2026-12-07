using System.Text;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Tests.Sync;

namespace KeeprawMail.Core.Tests;

public sealed class LocalMailTransferTests
{
    [Fact]
    public async Task ImportEml_ThenExportMessage_PreservesExactBytes_AndSyncIgnoresLocalUid()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acct");
        var service = new LocalMailTransferService(db.Cs, db.RawStore);
        var source = Path.Combine(db.Root, "input.eml");
        var bytes = Encoding.UTF8.GetBytes("From: A <a@example.test>\r\nSubject: imported\r\nDate: Fri, 02 Jan 2026 03:04:05 +0000\r\n\r\nhello imported\r\n");
        await File.WriteAllBytesAsync(source, bytes);

        var imported = await service.ImportEmlFilesAsync("acct", "INBOX", new[] { source });
        Assert.Equal(1, imported.Imported);
        var row = await db.Emails.GetByIdAsync(imported.EmailIds[0]);
        Assert.NotNull(row);
        Assert.True(row!.IsLocal);
        Assert.Equal(MailDownloadState.Complete, row.BodyState);
        Assert.False(row.IsRead);
        Assert.False(row.IsStarred);

        var output = Path.Combine(db.Root, "output.eml");
        await service.ExportMessageAsync(row.Id, output);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(output));

        // 服务器核对即使报告这个 UID 已不存在，也不能删除 IsLocal 邮件。
        var removal = await db.Emails.RemoveLocalAsync("acct", "INBOX", new[] { row.ImapUid!.Value }, removeUnparsable: true, state: null);
        Assert.Equal(0, removal.Removed);
        Assert.NotNull(await db.Emails.GetByIdAsync(row.Id));
    }

    [Fact]
    public async Task ImportMbox_ParsesTwoMessagesAndMozillaFlags_FolderExportWritesEmlFiles()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acct");
        var mbox = Path.Combine(db.Root, "thunderbird.mbox");
        await File.WriteAllTextAsync(mbox,
            "From a@example.test Fri Jan 02 03:04:05 2026\r\n" +
            "From: A <a@example.test>\r\nSubject: first\r\nDate: Fri, 02 Jan 2026 03:04:05 +0000\r\nX-Mozilla-Status: 0001\r\n\r\nfirst body\r\n" +
            "From b@example.test Fri Jan 02 04:04:05 2026\r\n" +
            "From: B <b@example.test>\r\nSubject: second\r\nDate: Fri, 02 Jan 2026 04:04:05 +0000\r\nX-Mozilla-Status: 0008\r\n\r\nsecond body\r\n", Encoding.UTF8);

        var service = new LocalMailTransferService(db.Cs, db.RawStore);
        var imported = await service.ImportMboxAsync("acct", "INBOX", mbox);
        Assert.Equal(2, imported.Imported);
        var rows = (await db.Emails.GetForAccountAsync("acct")).OrderBy(e => e.Subject).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.True(r.IsLocal));
        Assert.True(rows.Single(r => r.Subject == "first").IsRead);
        Assert.True(rows.Single(r => r.Subject == "second").IsStarred);

        var exportDir = Path.Combine(db.Root, "folder-export");
        var exported = await service.ExportMailboxAsync("acct", "INBOX", exportDir);
        Assert.Equal(2, exported.Exported);
        Assert.Equal(0, exported.MissingRawFiles);
        Assert.Equal(2, Directory.GetFiles(exportDir, "*.eml").Length);
    }
}
