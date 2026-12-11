using KeeprawMail.Core.Imap;

namespace KeeprawMail.Core.Layout;

/// <summary>导航栏里的一行文件夹。Name 为 null 表示只是一层目录（服务器上不能打开），不能选中。</summary>
public sealed record MailboxNavRow(string? Name, RemoteMailboxRole Role, string DisplayName, int Depth);

/// <summary>
/// 文件夹显示名和导航栏排列。常用文件夹（收件箱、已发送…）显示中文名：先看服务器给的用途（Role），
/// 没有用途时按常见的英文名对应；用户自己建的文件夹显示服务器上的名字。
/// </summary>
public static class MailboxNames
{
    private static readonly Dictionary<string, string> KnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["INBOX"] = "收件箱",
        ["Sent"] = "已发送", ["Sent Messages"] = "已发送", ["Sent Items"] = "已发送", ["Sent Mail"] = "已发送",
        ["Drafts"] = "草稿", ["Draft"] = "草稿",
        ["Trash"] = "已删除", ["Deleted"] = "已删除", ["Deleted Messages"] = "已删除", ["Deleted Items"] = "已删除", ["Bin"] = "已删除",
        ["Junk"] = "垃圾邮件", ["Spam"] = "垃圾邮件", ["Junk Email"] = "垃圾邮件", ["Junk E-mail"] = "垃圾邮件", ["Bulk Mail"] = "垃圾邮件",
        ["Archive"] = "归档", ["Archives"] = "归档",
        ["All Mail"] = "所有邮件",
        ["Starred"] = "已加星标",
        ["Important"] = "重要",
        ["Outbox"] = "发件箱",
        ["Notes"] = "备忘录",
    };

    /// <summary>层级分隔符：绝大多数服务器用 '/'；名字以 "INBOX." 开头的服务器用 '.'。</summary>
    private static char Separator(string name) =>
        !name.Contains('/') && name.StartsWith("INBOX.", StringComparison.OrdinalIgnoreCase) ? '.' : '/';

    /// <summary>文件夹自己这一层的显示名（不含上级）。</summary>
    public static string Display(string? name, RemoteMailboxRole role = RemoteMailboxRole.None)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        var leaf = name[(name.LastIndexOf(Separator(name)) + 1)..];
        // Gmail 的“所有邮件”在服务器上标成归档，但它不是归档文件夹
        if (leaf.Equals("All Mail", StringComparison.OrdinalIgnoreCase)) return "所有邮件";
        return role switch
        {
            RemoteMailboxRole.Inbox => "收件箱",
            RemoteMailboxRole.Sent => "已发送",
            RemoteMailboxRole.Drafts => "草稿",
            RemoteMailboxRole.Trash => "已删除",
            RemoteMailboxRole.Junk => "垃圾邮件",
            RemoteMailboxRole.Archive => "归档",
            _ => IsTopLevelOrSystemChild(name) && KnownNames.TryGetValue(leaf, out var known) ? known : leaf,
        };
    }

    /// <summary>带上级的显示名，用在不显示层级的地方（移动对话框、搜索结果）：其他文件夹 / 项目。</summary>
    public static string DisplayPath(string? name, RemoteMailboxRole role = RemoteMailboxRole.None)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        var leaf = Display(name, role);
        var parents = ParentSegments(name);
        return role != RemoteMailboxRole.None || parents.Count == 0 || IsSystemParent(parents[0])
            ? leaf
            : string.Join(" / ", parents.Append(leaf));
    }

    /// <summary>
    /// 导航栏的排列：先是常用文件夹（收件箱、草稿、已发送、归档、垃圾邮件、已删除），不管它们在服务器上放在哪一层；
    /// 然后是其它文件夹，按服务器上的层级缩进，同一层按名字排序。只是目录的上级也占一行。
    /// </summary>
    public static IReadOnlyList<MailboxNavRow> BuildNavigation(IEnumerable<(string Name, RemoteMailboxRole Role)> mailboxes)
    {
        var all = mailboxes.ToList();
        var rows = new List<MailboxNavRow>();
        foreach (var box in all.Where(b => b.Role != RemoteMailboxRole.None).OrderBy(b => RoleOrder(b.Role)).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase))
            rows.Add(new MailboxNavRow(box.Name, box.Role, Display(box.Name, box.Role), 0));

        var others = all.Where(b => b.Role == RemoteMailboxRole.None).ToList();
        var selectable = others.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var shown = new HashSet<string>(StringComparer.Ordinal);
        // 把分隔符换成最小的字符再排序，这样子文件夹紧跟在上级后面
        foreach (var box in others.OrderBy(SortKey, StringComparer.OrdinalIgnoreCase))
        {
            var separator = Separator(box.Name);
            var segments = box.Name.Split(separator);
            var skip = SystemParentCount(segments);
            for (var i = skip; i < segments.Length - 1; i++)
            {
                var parent = string.Join(separator, segments[..(i + 1)]);
                if (selectable.Contains(parent) || !shown.Add(parent)) continue;
                rows.Add(new MailboxNavRow(null, RemoteMailboxRole.None, segments[i], i - skip));
            }
            rows.Add(new MailboxNavRow(box.Name, RemoteMailboxRole.None, Display(box.Name), segments.Length - 1 - skip));
        }
        return rows;
    }

    private static int SystemParentCount(string[] segments) => segments.Length > 1 && IsSystemParent(segments[0]) ? 1 : 0;

    private static string SortKey((string Name, RemoteMailboxRole Role) box)
    {
        var segments = box.Name.Split(Separator(box.Name));
        return string.Join((char)1, segments[SystemParentCount(segments)..]);
    }

    private static int RoleOrder(RemoteMailboxRole role) => role switch
    {
        RemoteMailboxRole.Inbox => 0,
        RemoteMailboxRole.Drafts => 1,
        RemoteMailboxRole.Sent => 2,
        RemoteMailboxRole.Archive => 3,
        RemoteMailboxRole.Junk => 4,
        _ => 5,
    };

    private static List<string> ParentSegments(string name) => name.Split(Separator(name))[..^1].ToList();

    /// <summary>"[Gmail]"、"[Google Mail]"、"INBOX"（INBOX.Sent 这类服务器）只是服务器放系统文件夹的地方，不显示成一层。</summary>
    private static bool IsSystemParent(string segment) =>
        segment.StartsWith('[') && segment.EndsWith(']') || segment.Equals("INBOX", StringComparison.OrdinalIgnoreCase);

    private static bool IsTopLevelOrSystemChild(string name)
    {
        var parents = ParentSegments(name);
        return parents.Count == 0 || parents.Count == 1 && IsSystemParent(parents[0]);
    }
}
