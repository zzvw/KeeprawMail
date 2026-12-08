using KeeprawMail.Core.Compose;
using KeeprawMail.Core.Tests.Fakes;
using KeeprawMail.Core.Tests.Sync;
using MimeKit;

namespace KeeprawMail.Core.Tests;

public class ServerDraftTests
{
    [Fact]
    public async Task SaveTwice_ReplacesServerDraftAndKeepsSingleCopy()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer();
        server.Mailbox("Drafts");
        var service = new ServerDraftService(new ComposeDraftStore(db.Cs), Path.Combine(db.Root, "data"));

        var first = await service.SaveAsync(null, "acc", DraftMessage("第一版"), ct => Task.FromResult<Core.Imap.IImapMailSession>(server.CreateSession()));
        var second = await service.SaveAsync(first.Id, "acc", DraftMessage("第二版"), ct => Task.FromResult<Core.Imap.IImapMailSession>(server.CreateSession()));

        Assert.Equal(first.Id, second.Id);
        var drafts = server.Mailbox("Drafts").Messages.Values.ToList();
        Assert.Single(drafts);
        Assert.Equal("第二版", drafts[0].Subject);
        Assert.Equal(second.ServerUid, drafts[0].Uid);
        Assert.True(File.Exists(second.MimePath));
        var local = await service.LoadAsync(first.Id);
        Assert.Equal("第二版", local!.Subject);
    }

    [Fact]
    public async Task AppendFailure_ThrowsButLocalDraftFileRemains()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer();
        server.Mailbox("Drafts");
        server.AppendFailure = () => new IOException("offline");
        var service = new ServerDraftService(new ComposeDraftStore(db.Cs), Path.Combine(db.Root, "data"));

        await Assert.ThrowsAsync<IOException>(() => service.SaveAsync(null, "acc", DraftMessage("离线草稿"), ct => Task.FromResult<Core.Imap.IImapMailSession>(server.CreateSession())));

        var dir = Path.Combine(db.Root, "data", "ComposeDrafts", "acc");
        var file = Assert.Single(Directory.GetFiles(dir, "*.eml"));
        var loaded = await MimeMessage.LoadAsync(file);
        Assert.Equal("离线草稿", loaded.Subject);
    }


    [Fact]
    public async Task DraftsFolderWithoutSpecialUse_UsesCommonNameFallback()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer { InferRoles = false };
        server.Mailbox("Drafts");
        var service = new ServerDraftService(new ComposeDraftStore(db.Cs), Path.Combine(db.Root, "data"));

        await service.SaveAsync("draft", "acc", DraftMessage("无特殊标记草稿"), ct => Task.FromResult<Core.Imap.IImapMailSession>(server.CreateSession()));

        Assert.Single(server.Mailbox("Drafts").Messages.Values);
    }

    private static MimeMessage DraftMessage(string subject)
    {
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse("me@example.test"));
        m.To.Add(MailboxAddress.Parse("to@example.test"));
        m.Subject = subject;
        m.Body = new TextPart("html") { Text = "<p>draft</p>" };
        return m;
    }
}
