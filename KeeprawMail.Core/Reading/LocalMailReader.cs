using KeeprawMail.Core.Imap;
using MimeKit;

namespace KeeprawMail.Core.Reading;

public sealed record LocalMailAttachment(int Index, string FileName, string ContentType, long EncodedSize);
public sealed record LocalMailInlineImage(string ContentId, string ContentType, byte[] Data);
public sealed record LocalMailContent(string Body, bool IsHtml, string Snippet, IReadOnlyList<LocalMailAttachment> Attachments)
{
    /// <summary>HTML 中 cid: 引用的内嵌图片。内容已经从本地 .eml 解码，阅读页不联网。</summary>
    public IReadOnlyList<LocalMailInlineImage> InlineImages { get; init; } = Array.Empty<LocalMailInlineImage>();

    /// <summary>RFC 5322 Message-ID，不含尖括号。</summary>
    public string MessageId { get; init; } = "";

    /// <summary>In-Reply-To 中的第一个 Message-ID，不含尖括号。</summary>
    public string InReplyTo { get; init; } = "";

    /// <summary>References 中的 Message-ID，空格分隔且不含尖括号。</summary>
    public string References { get; init; } = "";
}

/// <summary>
/// 从本地标准 .eml 文件解析阅读正文、列表摘要与附件。解析只读文件，不访问网络；
/// 附件内容不预先解码到内存，保存附件时重新打开 .eml 并按索引流式写出。
/// </summary>
public static class LocalMailReader
{
    public static async Task<LocalMailContent> LoadAsync(string path, CancellationToken ct = default)
    {
        var message = await MimeMessage.LoadAsync(path, ct).ConfigureAwait(false);
        return Extract(message);
    }

    public static LocalMailContent Extract(MimeMessage message)
    {
        var html = FindText(message.Body, wantHtml: true);
        var plain = html == null ? FindText(message.Body, wantHtml: false) : null;
        var selected = html ?? plain;
        var body = "";
        var isHtml = html != null;
        if (selected != null)
            body = BodyTextDecoder.Decode(selected).Text;
        var attachments = new List<LocalMailAttachment>();
        CollectAttachments(message.Body, selected, attachments);
        var inlineImages = new List<LocalMailInlineImage>();
        CollectInlineImages(message.Body, inlineImages);
        return new LocalMailContent(body, isHtml, SnippetBuilder.FromBody(body, isHtml), attachments)
        {
            InlineImages = inlineImages,
            MessageId = NormalizeContentId(message.MessageId),
            InReplyTo = NormalizeContentId(message.InReplyTo),
            References = string.Join(" ", message.References.Select(NormalizeContentId).Where(x => x.Length > 0)),
        };
    }

    /// <summary>把邮件里不可信的附件名变成可用的本机文件名（不保留路径分隔符、Windows 保留名、末尾空格或点）。</summary>
    public static string SafeAttachmentFileName(string? fileName, int index)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string((string.IsNullOrWhiteSpace(fileName) ? $"attachment-{index + 1}" : fileName)
            .Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        if (name.Length == 0) name = $"attachment-{index + 1}";
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
            name = "_" + name;
        const int maxChars = 100;
        if (name.Length > maxChars)
        {
            var ext = Path.GetExtension(name);
            var keep = Math.Max(1, maxChars - ext.Length);
            name = name[..keep] + ext;
        }
        return name;
    }

    /// <summary>把第 <paramref name="index"/> 个附件按原始内容解码保存到目标文件。</summary>
    public static async Task SaveAttachmentAsync(string emlPath, int index, string targetPath, CancellationToken ct = default)
    {
        var message = await MimeMessage.LoadAsync(emlPath, ct).ConfigureAwait(false);
        var html = FindText(message.Body, wantHtml: true);
        var selectedBody = html ?? FindText(message.Body, wantHtml: false);
        var attachments = new List<MimeEntity>();
        CollectAttachmentEntities(message.Body, selectedBody, attachments);
        if (index < 0 || index >= attachments.Count)
            throw new ArgumentOutOfRangeException(nameof(index), "附件序号不存在。");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
        switch (attachments[index])
        {
            case MimePart part when part.Content != null:
                await part.Content.DecodeToAsync(output, ct).ConfigureAwait(false);
                break;
            case MessagePart messagePart when messagePart.Message != null:
                await messagePart.Message.WriteToAsync(output, ct).ConfigureAwait(false);
                break;
            default:
                throw new InvalidDataException("这个 MIME 部分没有可保存的内容。");
        }
    }

    private static TextPart? FindText(MimeEntity? entity, bool wantHtml)
    {
        switch (entity)
        {
            case TextPart text when !IsAttachment(text):
                return wantHtml ? (text.IsHtml ? text : null) : (text.IsPlain ? text : null);
            case Multipart multipart:
                if (multipart.ContentType.IsMimeType("multipart", "alternative"))
                {
                    for (var i = multipart.Count - 1; i >= 0; i--)
                    {
                        var found = FindText(multipart[i], wantHtml);
                        if (found != null) return found;
                    }
                    return null;
                }
                foreach (var child in multipart)
                {
                    var found = FindText(child, wantHtml);
                    if (found != null) return found;
                }
                return null;
            default:
                return null;
        }
    }

    private static void CollectAttachments(MimeEntity? entity, TextPart? selectedBody, List<LocalMailAttachment> output)
    {
        var entities = new List<MimeEntity>();
        CollectAttachmentEntities(entity, selectedBody, entities);
        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            var fileName = e is MimePart part ? part.FileName : null;
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = e is MessagePart ? "forwarded-message.eml" : "attachment";
            long size = 0;
            if (e is MimePart p && p.Content?.Stream is { CanSeek: true } stream)
                size = stream.Length;
            output.Add(new LocalMailAttachment(i, fileName, e.ContentType?.MimeType ?? "application/octet-stream", size));
        }
    }

    private static void CollectAttachmentEntities(MimeEntity? entity, TextPart? selectedBody, List<MimeEntity> output)
    {
        switch (entity)
        {
            case null:
                return;
            case Multipart multipart:
                foreach (var child in multipart) CollectAttachmentEntities(child, selectedBody, output);
                return;
            case TextPart text when ReferenceEquals(text, selectedBody):
                return;
            case TextPart text when !IsAttachment(text) && selectedBody == null:
                // 保存附件时没有正文上下文；非附件文本不是附件
                return;
            case MessagePart messagePart:
                output.Add(messagePart);
                return;
            case MimePart part:
                if (IsInlineImage(part)) return;
                if (part is not TextPart || IsAttachment(part) || !string.IsNullOrEmpty(part.FileName))
                    output.Add(part);
                return;
        }
    }

    private static void CollectInlineImages(MimeEntity? entity, List<LocalMailInlineImage> output)
    {
        switch (entity)
        {
            case null:
                return;
            case Multipart multipart:
                foreach (var child in multipart) CollectInlineImages(child, output);
                return;
            case MimePart part when IsInlineImage(part) && part.Content != null:
            {
                var contentId = NormalizeContentId(part.ContentId);
                if (contentId.Length == 0 || output.Any(x => x.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase))) return;
                using var memory = new MemoryStream();
                part.Content.DecodeTo(memory);
                output.Add(new LocalMailInlineImage(contentId, part.ContentType?.MimeType ?? "application/octet-stream", memory.ToArray()));
                return;
            }
        }
    }

    private static bool IsInlineImage(MimePart part) =>
        !string.IsNullOrWhiteSpace(part.ContentId)
        && !IsAttachment(part)
        && part.ContentType != null
        && part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeContentId(string? contentId) =>
        (contentId ?? "").Trim().Trim('<', '>').Trim();

    private static bool IsAttachment(MimePart part) =>
        part.ContentDisposition != null && part.ContentDisposition.Disposition.Equals("attachment", StringComparison.OrdinalIgnoreCase);
}
