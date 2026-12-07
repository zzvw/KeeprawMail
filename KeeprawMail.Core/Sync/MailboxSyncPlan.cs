using KeeprawMail.Core.Imap;

namespace KeeprawMail.Core.Sync;

/// <summary>决定哪些已发现文件夹进入邮件同步。文件夹目录本身仍保存全部可选中文件夹。</summary>
public static class MailboxSyncPlan
{
    /// <summary>
    /// Gmail 的 All Mail 含同一账号几乎所有邮件；默认不同步，避免本地把每封邮件再存一份。
    /// 用户在设置里明确开启后才同步。其它服务商的 Archive 不受这个例外影响。
    /// </summary>
    public static bool ShouldSync(RemoteMailboxInfo folder, bool includeGmailAllMail)
    {
        return includeGmailAllMail
            || folder.Role != RemoteMailboxRole.Archive
            || !folder.Name.Equals("[Gmail]/All Mail", StringComparison.Ordinal);
    }

    public static IReadOnlyList<string> SelectFolders(IEnumerable<RemoteMailboxInfo> folders, bool includeGmailAllMail)
    {
        return folders.Where(f => ShouldSync(f, includeGmailAllMail)).Select(f => f.Name).ToList();
    }
}
