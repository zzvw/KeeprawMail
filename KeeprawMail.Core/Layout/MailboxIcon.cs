using KeeprawMail.Core.Imap;

namespace KeeprawMail.Core.Layout;

/// <summary>按文件夹的用途选导航栏里的图标（Segoe Fluent Icons / MDL2 码位）。没有特殊用途的文件夹用普通文件夹图标。</summary>
public static class MailboxIcon
{
    public const string Inbox = "\uE715";
    public const string Sent = "\uE724";
    public const string Drafts = "\uE70B";
    public const string Trash = "\uE74D";
    public const string Junk = "\uE7BA";
    public const string Archive = "\uE7B8";
    public const string Folder = "\uE8B7";

    public static string GlyphFor(RemoteMailboxRole role) => role switch
    {
        RemoteMailboxRole.Inbox => Inbox,
        RemoteMailboxRole.Sent => Sent,
        RemoteMailboxRole.Drafts => Drafts,
        RemoteMailboxRole.Trash => Trash,
        RemoteMailboxRole.Junk => Junk,
        RemoteMailboxRole.Archive => Archive,
        _ => Folder,
    };
}
