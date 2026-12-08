using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using KeeprawMail.Core.Imap;
using MimeKit;
using MimeKit.Utils;

namespace KeeprawMail.Core.Compose;

public enum ComposeKind
{
    New = 0,
    Reply = 1,
    ReplyAll = 2,
    Forward = 3,
}

public sealed record ComposeAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>
/// 组信输入。地址字段可包含多个地址，支持 “名字 &lt;地址&gt;” 与逗号 / 分号分隔；
/// Original 只在回复 / 转发时提供。正文是 HTML；纯文本部分由同一个 HTML 生成。
/// </summary>
public sealed record ComposeRequest(
    string FromAddress,
    string? FromDisplayName,
    string? Signature,
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string HtmlBody,
    IReadOnlyList<ComposeAttachment> Attachments,
    MimeMessage? Original,
    ComposeKind Kind,
    bool RequireRecipient = true);

public sealed class ComposeException(string message) : Exception(message);

/// <summary>把写信输入转换成标准 MimeMessage。只组信，不连接网络。</summary>
public static class MailComposer
{
    public static MimeMessage Build(ComposeRequest request)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(request.FromDisplayName ?? "", request.FromAddress));
        AddAddresses(message.To, request.To, "收件人", required: request.RequireRecipient);
        AddAddresses(message.Cc, request.Cc, "抄送", required: false);
        AddAddresses(message.Bcc, request.Bcc, "密送", required: false);
        message.Subject = request.Subject ?? "";
        message.Date = DateTimeOffset.Now;
        message.MessageId = MimeUtils.GenerateMessageId();

        if (request.Original != null && request.Kind is ComposeKind.Reply or ComposeKind.ReplyAll)
            AddReplyHeaders(message, request.Original);

        var html = AppendSignature(request.HtmlBody ?? "", request.Signature);
        var builder = new BodyBuilder
        {
            HtmlBody = html,
            TextBody = HtmlToPlainText(html),
        };
        foreach (var attachment in request.Attachments)
        {
            var stream = new MemoryStream(attachment.Content, writable: false);
            builder.Attachments.Add(attachment.FileName, stream, MimeKit.ContentType.Parse(attachment.ContentType));
        }
        if (request.Kind == ComposeKind.Forward && request.Original != null)
            CopyOriginalAttachments(request.Original, builder);
        message.Body = builder.ToMessageBody();
        return message;
    }

    /// <summary>计算回复 / 回复全部的收件人。优先 Reply-To；回复全部把原 To/Cc 中除自己以外的地址放进抄送。</summary>
    public static (string To, string Cc) ReplyRecipients(MimeMessage original, string ownAddress, bool replyAll)
    {
        var replyTarget = original.ReplyTo.Count > 0 ? original.ReplyTo : original.From;
        var to = new InternetAddressList();
        foreach (var address in replyTarget) to.Add(address);

        var cc = new InternetAddressList();
        if (replyAll)
        {
            foreach (var source in new[] { original.To, original.Cc })
            foreach (var address in source)
            {
                if (address is MailboxAddress mailbox)
                {
                    if (mailbox.Address.Equals(ownAddress, StringComparison.OrdinalIgnoreCase)) continue;
                    if (to.Mailboxes.Any(x => x.Address.Equals(mailbox.Address, StringComparison.OrdinalIgnoreCase))) continue;
                }
                cc.Add(address);
            }
        }
        return (to.ToString(), cc.ToString());
    }

    private static void AddAddresses(InternetAddressList target, string input, string fieldName, bool required)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            if (required) throw new ComposeException($"请输入{fieldName}。");
            return;
        }
        if (!InternetAddressList.TryParse(input, out var parsed) || parsed.Count == 0 || parsed.Any(a => a is not MailboxAddress))
            throw new ComposeException($"{fieldName}地址格式不正确。");
        target.AddRange(parsed);
    }

    private static void AddReplyHeaders(MimeMessage message, MimeMessage original)
    {
        if (!string.IsNullOrEmpty(original.MessageId))
            message.InReplyTo = original.MessageId;
        foreach (var reference in original.References)
            if (!string.IsNullOrWhiteSpace(reference)) message.References.Add(reference);
        if (!string.IsNullOrEmpty(original.MessageId) && !message.References.Contains(original.MessageId))
            message.References.Add(original.MessageId);
    }

    private static void CopyOriginalAttachments(MimeMessage original, BodyBuilder builder)
    {
        foreach (var entity in original.Attachments)
        {
            if (entity is MimePart part && part.Content != null)
            {
                var copy = new MemoryStream();
                part.Content.DecodeTo(copy);
                copy.Position = 0;
                builder.Attachments.Add(part.FileName ?? "attachment", copy, part.ContentType);
            }
            else if (entity is MessagePart messagePart && messagePart.Message != null)
            {
                var copy = new MemoryStream();
                messagePart.Message.WriteTo(copy);
                copy.Position = 0;
                builder.Attachments.Add("forwarded-message.eml", copy, messagePart.ContentType);
            }
        }
    }

    private static string AppendSignature(string htmlBody, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return htmlBody;
        var encoded = WebUtility.HtmlEncode(signature.Trim()).Replace("\r\n", "\n").Replace("\n", "<br/>");
        return htmlBody + "<br/><br/><div class=\"keepraw-signature\">" + encoded + "</div>";
    }

    /// <summary>纯文本部分来自同一份 HTML；不再使用固定英文占位句。</summary>
    public static string HtmlToPlainText(string html)
    {
        var stripped = WebUtility.HtmlDecode(HtmlTextStripper.Strip(html));
        var normalized = stripped.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n').Select(line => CollapseSpaces(line)).ToList();
        var sb = new StringBuilder(normalized.Length);
        var blank = false;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                if (!blank && sb.Length > 0) sb.Append('\n');
                blank = true;
                continue;
            }
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
            sb.Append(line);
            blank = false;
        }
        return RemoveSpacesInsideCjk(sb.ToString().Trim());
    }

    private static string RemoveSpacesInsideCjk(string text)
    {
        const string cjk = "\u4e00-\u9fff\u3400-\u4dbf\u3040-\u30ff\uac00-\ud7af";
        return Regex.Replace(text, $"(?<=[{cjk}])\\s+(?=[{cjk}，。！？；：、])", "");
    }

    private static string CollapseSpaces(string line)
    {
        var sb = new StringBuilder(line.Length);
        var space = false;
        foreach (var ch in line)
        {
            if (char.IsWhiteSpace(ch) && ch != '\n')
            {
                space = true;
                continue;
            }
            if (space && sb.Length > 0) sb.Append(' ');
            sb.Append(ch);
            space = false;
        }
        return sb.ToString();
    }
}
