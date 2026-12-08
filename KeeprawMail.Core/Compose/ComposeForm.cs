using System.Globalization;
using System.Text.RegularExpressions;

namespace KeeprawMail.Core.Compose;

/// <summary>
/// 写信界面上的全部内容。界面只负责把输入框里的字填进来；
/// 能不能发、算不算空草稿、附件怎么去重、地址怎么补全都在这里判断，可以脱离界面测试。
/// </summary>
public sealed record ComposeForm(
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string BodyHtml,
    IReadOnlyList<ComposeAttachment> Attachments)
{
    public static ComposeForm Empty { get; } = new("", "", "", "", "", Array.Empty<ComposeAttachment>());

    /// <summary>点“发送”时不能发的原因；可以发时为 null。</summary>
    public string? SendBlocker =>
        To.Trim().Length == 0 && Cc.Trim().Length == 0 && Bcc.Trim().Length == 0 ? "请输入收件人、抄送或密送。"
        : Subject.Trim().Length == 0 ? "请输入主题。"
        : null;

    /// <summary>什么都没写：这样的草稿不保存。</summary>
    public bool IsBlank =>
        To.Trim().Length == 0 && Cc.Trim().Length == 0 && Bcc.Trim().Length == 0 && Subject.Trim().Length == 0
        && Attachments.Count == 0 && string.IsNullOrWhiteSpace(Regex.Replace(BodyHtml, "<[^>]+>", ""));

    public ComposeRequest ToRequest(string fromAddress, string? fromDisplayName, string? signature, MimeKit.MimeMessage? original, ComposeKind kind, bool requireRecipient) =>
        new(fromAddress, fromDisplayName, signature, To.Trim(), Cc.Trim(), Bcc.Trim(), Subject.Trim(), BodyHtml, Attachments, original, kind, requireRecipient);

    /// <summary>加一个附件；名字和大小都相同的算同一个文件，不重复加。</summary>
    public static IReadOnlyList<ComposeAttachment> AddAttachment(IReadOnlyList<ComposeAttachment> current, ComposeAttachment added) =>
        current.Any(a => a.FileName == added.FileName && a.Content.LongLength == added.Content.LongLength)
            ? current
            : current.Append(added).ToList();

    public static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? (bytes / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
        : bytes >= 1024 ? ((bytes + 1023) / 1024).ToString(CultureInfo.InvariantCulture) + " KB"
        : bytes.ToString(CultureInfo.InvariantCulture) + " B";

    private static readonly char[] AddressSeparators = { ',', ';' };

    /// <summary>地址框里正在输入的那一个地址：最后一个逗号 / 分号之后的部分。</summary>
    public static string CurrentAddressToken(string text)
    {
        var cut = text.LastIndexOfAny(AddressSeparators);
        return text[(cut + 1)..].Trim();
    }

    /// <summary>按正在输入的那一个地址，从本机出现过的地址里挑出包含它的（不分大小写），最多 max 个。</summary>
    public static IReadOnlyList<string> SuggestAddresses(IReadOnlyList<string> known, string text, int max = 12)
    {
        var token = CurrentAddressToken(text);
        if (token.Length == 0) return Array.Empty<string>();
        return known.Where(x => x.Contains(token, StringComparison.OrdinalIgnoreCase)).Take(max).ToList();
    }

    /// <summary>选中一条补全后地址框里应有的内容：前面已经写好的地址不动，只替换正在输入的那一个，末尾加逗号方便接着写。</summary>
    public static string ApplyAddressSuggestion(string text, string suggestion)
    {
        var cut = text.LastIndexOfAny(AddressSeparators);
        var head = cut < 0 ? "" : text[..(cut + 1)].TrimEnd() + " ";
        return head + suggestion + ", ";
    }
}
