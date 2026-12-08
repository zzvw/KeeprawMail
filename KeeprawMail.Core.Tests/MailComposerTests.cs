using System.Text;
using KeeprawMail.Core.Compose;
using MimeKit;

namespace KeeprawMail.Core.Tests;

public class MailComposerTests
{
    [Fact]
    public void Build_MultipleRecipientsChineseNamesAndAttachment()
    {
        var message = MailComposer.Build(new ComposeRequest(
            FromAddress: "me@example.test",
            FromDisplayName: "张三",
            Signature: "张三\n移动办公",
            To: "李四 <li@example.test>, wang@example.test",
            Cc: "王五 <cc@example.test>",
            Bcc: "hidden@example.test",
            Subject: "季度发票 附件",
            HtmlBody: "<p>您好，<b>发票</b>已开。</p>",
            Attachments: new[] { new ComposeAttachment("发票.pdf", "application/pdf", new byte[] { 1, 2, 3 }) },
            Original: null,
            Kind: ComposeKind.New));

        Assert.Equal("张三", ((MailboxAddress)message.From[0]).Name);
        Assert.Equal(2, message.To.Mailboxes.Count());
        Assert.Equal("李四", message.To.Mailboxes.First().Name);
        Assert.Single(message.Cc.Mailboxes);
        Assert.Single(message.Bcc.Mailboxes);
        Assert.Equal("季度发票 附件", message.Subject);
        Assert.Contains(message.BodyParts, p => p.ContentDisposition?.FileName == "发票.pdf");

        var multipart = Assert.IsAssignableFrom<MimeKit.Multipart>(message.Body);
        Assert.Equal("mixed", multipart.ContentType.MediaSubtype);
        var alternative = Assert.IsAssignableFrom<MimeKit.Multipart>(multipart[0]);
        var text = Assert.IsType<TextPart>(alternative[0]);
        Assert.Contains("您好", text.Text);
        Assert.Contains("发票已开", text.Text);
        Assert.DoesNotContain("Please use an HTML-capable", text.Text);
        Assert.Contains("张三", text.Text);
    }

    [Fact]
    public void Reply_SetsInReplyToAndMergedReferences()
    {
        var original = new MimeMessage();
        original.From.Add(new MailboxAddress("发件人", "sender@example.test"));
        original.MessageId = "m1@example.test";
        original.References.Add("root@example.test");
        original.Subject = "原主题";

        var message = MailComposer.Build(new ComposeRequest(
            "me@example.test", null, null, "发件人 <sender@example.test>", "", "", "Re: 原主题", "<p>收到</p>",
            Array.Empty<ComposeAttachment>(), original, ComposeKind.Reply));

        Assert.Equal("m1@example.test", message.InReplyTo);
        Assert.Equal(new[] { "root@example.test", "m1@example.test" }, message.References.ToArray());
    }

    [Fact]
    public void ReplyRecipients_ReplyAll_UsesReplyToAndExcludesOwnAddress()
    {
        var original = new MimeMessage();
        original.From.Add(new MailboxAddress("销售", "sales@example.test"));
        original.ReplyTo.Add(new MailboxAddress("客服", "support@example.test"));
        original.To.Add(new MailboxAddress("我", "me@example.test"));
        original.To.Add(new MailboxAddress("同事", "coworker@example.test"));
        original.Cc.Add(new MailboxAddress("经理", "manager@example.test"));

        var reply = MailComposer.ReplyRecipients(original, "me@example.test", replyAll: false);
        var all = MailComposer.ReplyRecipients(original, "me@example.test", replyAll: true);

        Assert.Contains("support@example.test", reply.To);
        Assert.DoesNotContain("sales@example.test", reply.To);
        Assert.Contains("coworker@example.test", all.Cc);
        Assert.Contains("manager@example.test", all.Cc);
        Assert.DoesNotContain("me@example.test", all.Cc);
    }

    [Fact]
    public void Forward_IncludesOriginalAttachment()
    {
        var builder = new BodyBuilder { TextBody = "原正文" };
        builder.Attachments.Add("报告.xlsx", new MemoryStream(Encoding.UTF8.GetBytes("sheet")), new MimeKit.ContentType("application", "vnd.ms-excel"));
        var original = new MimeMessage { Body = builder.ToMessageBody() };

        var forwarded = MailComposer.Build(new ComposeRequest(
            "me@example.test", null, null, "other@example.test", "", "", "Fwd: 报告", "<p>转发给你</p>",
            Array.Empty<ComposeAttachment>(), original, ComposeKind.Forward));

        var attachment = Assert.Single(forwarded.BodyParts, p => p.ContentDisposition?.FileName == "报告.xlsx");
        var part = Assert.IsType<MimePart>(attachment);
        using var ms = new MemoryStream();
        part.Content!.DecodeTo(ms);
        Assert.Equal("sheet", Encoding.UTF8.GetString(ms.ToArray()));
    }

    [Fact]
    public void EmptyRecipient_ThrowsReadableError()
    {
        var ex = Assert.Throws<ComposeException>(() => MailComposer.Build(new ComposeRequest(
            "me@example.test", null, null, "", "", "", "x", "x", Array.Empty<ComposeAttachment>(), null, ComposeKind.New)));
        Assert.Contains("收件人", ex.Message);
    }

    [Fact]
    public async System.Threading.Tasks.Task AddressSuggestions_ComeFromLocalMailHistory()
    {
        using var db = await new Sync.SyncTestDb().WithAccountsAsync("acc");
        await db.Emails.SaveAsync(new[]
        {
            new KeeprawMail.Core.Storage.StoredEmail
            {
                Id = "acc:INBOX:1", AccountId = "acc", Mailbox = "INBOX", ImapUid = 1,
                SenderName = "张三", SenderAddress = "zhang@example.test",
                Recipients = "me@example.test", Cc = "李四 <li@example.test>", Date = DateTimeOffset.UtcNow,
            }
        });

        var suggestions = await db.Emails.GetAddressSuggestionsAsync("acc");

        Assert.Contains(suggestions, x => x.Contains("zhang@example.test") && x.Contains("张三"));
        Assert.Contains(suggestions, x => x.Contains("li@example.test") && x.Contains("李四"));
    }
}
