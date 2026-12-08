using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using MimeKit;

namespace KeeprawMail.Core.Tests.Sync;

public class ConversationStorageTests
{
    [Fact]
    public async Task CompleteLocalMessage_BackfillsThreadHeadersAndAttachmentFlagWithoutNetwork()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var id = EmailIdentity.Build("acc", "INBOX", 1);
        await db.Emails.SaveAsync(new[]
        {
            new StoredEmail
            {
                Id = id,
                AccountId = "acc",
                Mailbox = "INBOX",
                ImapUid = 1,
                Subject = "thread",
                SenderAddress = "sender@example.test",
                Date = DateTimeOffset.UnixEpoch,
            }
        });

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Sender", "sender@example.test"));
        message.To.Add(new MailboxAddress("Me", "me@example.test"));
        message.Subject = "thread";
        message.MessageId = "child@example.test";
        message.InReplyTo = "parent@example.test";
        message.References.Add("root@example.test");
        message.References.Add("parent@example.test");
        var builder = new BodyBuilder { TextBody = "plain body" };
        builder.Attachments.Add("季度报告.txt", new byte[] { 1, 2, 3 }, new ContentType("text", "plain"));
        message.Body = builder.ToMessageBody();
        using var memory = new MemoryStream();
        await message.WriteToAsync(memory);
        var path = await db.RawStore.WriteMessageAsync("acc", "INBOX", 1, memory.ToArray());

        await db.Emails.UpdateRawMessageAsync(id, path, new FileInfo(path).Length, "plain body");
        var downloader = new RawMessageDownloader(db.Emails, db.RawStore,
            (account, ct) => throw new InvalidOperationException("不应联网"));
        var service = new FullDownloadService(db.Emails, db.RawStore, downloader,
            (account, ct) => throw new InvalidOperationException("不应联网"));
        var result = await service.RunOnceAsync("acc", RawDownloadPolicy.Default);

        Assert.Equal(1, result.Total);
        Assert.Equal(1, result.Completed);
        Assert.Equal(0, result.Failed);
        var row = await db.Emails.GetByIdAsync(id);
        Assert.NotNull(row);
        Assert.True(row!.HasAttachment);
        Assert.Equal("child@example.test", row.MessageId);
        Assert.Equal("parent@example.test", row.InReplyTo);
        Assert.Equal("root@example.test parent@example.test", row.References);
        Assert.Equal(1, row.LocalParseVersion);
    }

    [Fact]
    public async Task MetadataBatch_StoresEnvelopeThreadIds_WithoutClobberingReferences()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var state = new MailboxSyncState { AccountId = "acc", MailboxName = "INBOX", UidValidity = 1, LastProcessedUid = 1 };
        var message = new RemoteMessage(1, "subject", "Sender", "sender@example.test", DateTimeOffset.UnixEpoch, false, false)
        {
            MessageId = "child@example.test",
            InReplyTo = "parent@example.test",
        };
        await db.Emails.ApplyMetadataBatchAsync("acc", "INBOX", new[] { message }, state);
        var id = EmailIdentity.Build("acc", "INBOX", 1);
        await db.Emails.UpdateRawMessageAsync(id, "missing.eml", 10, "snippet", false, "child@example.test", "parent@example.test", "root@example.test parent@example.test");

        await db.Emails.ApplyMetadataBatchAsync("acc", "INBOX", new[] { message }, state);
        var row = await db.Emails.GetByIdAsync(id);

        Assert.NotNull(row);
        Assert.Equal("child@example.test", row!.MessageId);
        Assert.Equal("parent@example.test", row.InReplyTo);
        Assert.Equal("root@example.test parent@example.test", row.References);
    }
}
