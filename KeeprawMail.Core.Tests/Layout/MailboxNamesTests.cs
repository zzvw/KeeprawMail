using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Layout;

namespace KeeprawMail.Core.Tests.Layout;

public class MailboxNamesTests
{
    [Theory]
    [InlineData("INBOX", RemoteMailboxRole.Inbox, "收件箱")]
    [InlineData("Sent Messages", RemoteMailboxRole.Sent, "已发送")]
    [InlineData("Deleted Messages", RemoteMailboxRole.Trash, "已删除")]
    [InlineData("Drafts", RemoteMailboxRole.Drafts, "草稿")]
    [InlineData("Junk", RemoteMailboxRole.Junk, "垃圾邮件")]
    [InlineData("Archive", RemoteMailboxRole.Archive, "归档")]
    [InlineData("Whatever The Server Calls It", RemoteMailboxRole.Sent, "已发送")]
    [InlineData("[Gmail]/All Mail", RemoteMailboxRole.Archive, "所有邮件")]
    public void RoleDecidesTheName(string name, RemoteMailboxRole role, string expected) =>
        Assert.Equal(expected, MailboxNames.Display(name, role));

    [Theory]
    [InlineData("inbox", "收件箱")]
    [InlineData("Sent Items", "已发送")]
    [InlineData("[Gmail]/Starred", "已加星标")]
    [InlineData("[Gmail]/Important", "重要")]
    [InlineData("INBOX.Spam", "垃圾邮件")]
    public void KnownNamesAreTranslatedWithoutRole(string name, string expected) =>
        Assert.Equal(expected, MailboxNames.Display(name));

    [Theory]
    [InlineData("Projects", "Projects")]
    [InlineData("其他文件夹/发票", "发票")]
    [InlineData("其他文件夹/Drafts", "Drafts")] // 用户在自己目录下建的同名文件夹不是系统草稿箱
    public void UserFoldersKeepServerName(string name, string expected) =>
        Assert.Equal(expected, MailboxNames.Display(name));

    [Fact]
    public void DisplayPath_ShowsParentsOfUserFolders_ButNotSystemParents()
    {
        Assert.Equal("其他文件夹 / 发票", MailboxNames.DisplayPath("其他文件夹/发票"));
        Assert.Equal("已发送", MailboxNames.DisplayPath("[Gmail]/Sent Mail", RemoteMailboxRole.Sent));
        Assert.Equal("已加星标", MailboxNames.DisplayPath("[Gmail]/Starred"));
        Assert.Equal("收件箱", MailboxNames.DisplayPath("INBOX", RemoteMailboxRole.Inbox));
    }

    [Fact]
    public void Navigation_PutsWellKnownFoldersFirst_ThenNestsUserFolders()
    {
        var rows = MailboxNames.BuildNavigation(new[]
        {
            ("Deleted Messages", RemoteMailboxRole.Trash),
            ("Drafts", RemoteMailboxRole.Drafts),
            ("INBOX", RemoteMailboxRole.Inbox),
            ("Junk", RemoteMailboxRole.Junk),
            ("Sent Messages", RemoteMailboxRole.Sent),
            ("其他文件夹/发票", RemoteMailboxRole.None),
            ("其他文件夹/项目/2026", RemoteMailboxRole.None),
            ("其他文件夹/项目", RemoteMailboxRole.None),
            ("Receipts", RemoteMailboxRole.None),
        });

        Assert.Equal(new (string?, string, int)[]
        {
            ("INBOX", "收件箱", 0),
            ("Drafts", "草稿", 0),
            ("Sent Messages", "已发送", 0),
            ("Junk", "垃圾邮件", 0),
            ("Deleted Messages", "已删除", 0),
            ("Receipts", "Receipts", 0),
            (null, "其他文件夹", 0),
            ("其他文件夹/发票", "发票", 1),
            ("其他文件夹/项目", "项目", 1),
            ("其他文件夹/项目/2026", "2026", 2),
        }, rows.Select(r => (r.Name, r.DisplayName, r.Depth)));
    }

    [Fact]
    public void Navigation_GmailSystemFoldersAreNotNestedUnderGmail()
    {
        var rows = MailboxNames.BuildNavigation(new[]
        {
            ("INBOX", RemoteMailboxRole.Inbox),
            ("[Gmail]/Sent Mail", RemoteMailboxRole.Sent),
            ("[Gmail]/Starred", RemoteMailboxRole.None),
            ("Work", RemoteMailboxRole.None),
        });

        Assert.Equal(new (string?, string, int)[]
        {
            ("INBOX", "收件箱", 0),
            ("[Gmail]/Sent Mail", "已发送", 0),
            ("[Gmail]/Starred", "已加星标", 0),
            ("Work", "Work", 0),
        }, rows.Select(r => (r.Name, r.DisplayName, r.Depth)));
    }
}
