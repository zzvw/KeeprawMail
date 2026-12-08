using KeeprawMail.Core.Compose;
using Xunit;

namespace KeeprawMail.Core.Tests;

public class ComposeFormTests
{
    private static ComposeAttachment File(string name, int size) => new(name, "application/octet-stream", new byte[size]);

    [Fact]
    public void SendBlocker_NeedsARecipientThenASubject()
    {
        Assert.Equal("请输入收件人、抄送或密送。", ComposeForm.Empty.SendBlocker);
        Assert.Equal("请输入收件人、抄送或密送。", (ComposeForm.Empty with { To = "  ", Subject = "s" }).SendBlocker);
        Assert.Equal("请输入主题。", (ComposeForm.Empty with { Bcc = "a@example.test", Subject = " " }).SendBlocker);
        Assert.Null((ComposeForm.Empty with { Cc = "a@example.test", Subject = "s" }).SendBlocker);
    }

    [Fact]
    public void IsBlank_IgnoresEmptyMarkup_ButNotTextOrAttachments()
    {
        Assert.True(ComposeForm.Empty.IsBlank);
        Assert.True((ComposeForm.Empty with { BodyHtml = "<div><br></div>" }).IsBlank);
        Assert.False((ComposeForm.Empty with { BodyHtml = "<div>你好</div>" }).IsBlank);
        Assert.False((ComposeForm.Empty with { Subject = "s" }).IsBlank);
        Assert.False((ComposeForm.Empty with { Attachments = new[] { File("a.txt", 1) } }).IsBlank);
    }

    [Fact]
    public void ToRequest_BuildsASendableMessage()
    {
        var form = new ComposeForm(" Bob <bob@example.test> ", "", "", " 主题 ", "<p>正文</p>", new[] { File("a.txt", 3) });
        var message = MailComposer.Build(form.ToRequest("me@example.test", "Me", null, null, ComposeKind.New, requireRecipient: true));

        Assert.Equal("bob@example.test", Assert.Single(message.To.Mailboxes).Address);
        Assert.Equal("主题", message.Subject);
        Assert.Contains("正文", message.HtmlBody);
        Assert.Equal("a.txt", Assert.Single(message.Attachments.OfType<MimeKit.MimePart>()).FileName);
    }

    [Fact]
    public void AddAttachment_SkipsSameNameAndSize()
    {
        var list = ComposeForm.AddAttachment(Array.Empty<ComposeAttachment>(), File("a.txt", 10));
        list = ComposeForm.AddAttachment(list, File("a.txt", 10));
        Assert.Single(list);
        list = ComposeForm.AddAttachment(list, File("a.txt", 11));
        list = ComposeForm.AddAttachment(list, File("b.txt", 10));
        Assert.Equal(3, list.Count);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1025, "2 KB")]
    [InlineData(1572864, "1.5 MB")]
    public void FormatSize_UsesReadableUnits(long bytes, string expected)
    {
        Assert.Equal(expected, ComposeForm.FormatSize(bytes));
    }

    [Fact]
    public void AddressSuggestions_MatchOnlyTheAddressBeingTyped()
    {
        var known = new[] { "Alice <alice@example.test>", "Bob <bob@example.test>", "alina@example.test" };

        Assert.Empty(ComposeForm.SuggestAddresses(known, ""));
        Assert.Empty(ComposeForm.SuggestAddresses(known, "bob@example.test, "));
        Assert.Equal(new[] { "Alice <alice@example.test>", "alina@example.test" }, ComposeForm.SuggestAddresses(known, "bob@example.test; ALI"));
        Assert.Single(ComposeForm.SuggestAddresses(known, "example", max: 1));
    }

    [Fact]
    public void ApplyAddressSuggestion_KeepsEarlierAddresses()
    {
        Assert.Equal("Bob <bob@example.test>, ", ComposeForm.ApplyAddressSuggestion("bo", "Bob <bob@example.test>"));
        Assert.Equal("a@example.test, Bob <bob@example.test>, ", ComposeForm.ApplyAddressSuggestion("a@example.test,bo", "Bob <bob@example.test>"));
        Assert.Equal("a@example.test; Bob <bob@example.test>, ", ComposeForm.ApplyAddressSuggestion("a@example.test;  bo", "Bob <bob@example.test>"));
    }
}
