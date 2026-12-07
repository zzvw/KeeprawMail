using MimeKit;

namespace KeeprawMail.Core.Imap;

/// <summary>把 MIME 地址列表平铺成可搜索文本：同时包含显示名和邮箱地址，不写回 RFC 编码字。</summary>
public static class AddressListFormatter
{
    public static string Flatten(InternetAddressList? list)
    {
        if (list == null || list.Count == 0) return "";
        var parts = new List<string>();
        foreach (var address in list) FlattenOne(address, parts);
        return string.Join(", ", parts.Where(p => p.Length > 0));
    }

    private static void FlattenOne(InternetAddress address, List<string> parts)
    {
        if (address is MailboxAddress mailbox)
        {
            var name = mailbox.Name ?? "";
            var email = mailbox.Address ?? "";
            if (name.Length > 0 && email.Length > 0) parts.Add(name + " <" + email + ">");
            else parts.Add(name.Length > 0 ? name : email);
            return;
        }
        if (address is GroupAddress group)
        {
            foreach (var member in group.Members) FlattenOne(member, parts);
        }
    }
}
