using System.Net;
using System.Text.RegularExpressions;
using KeeprawMail.Core.Storage;

namespace KeeprawMail.Core.Reading;

/// <summary>读取本地正文缓存的结果。</summary>
public sealed record BodyLoadResult(bool Success, string Content, string? Error)
{
    public bool IsHtml { get; init; }
    public IReadOnlyList<LocalMailAttachment> Attachments { get; init; } = Array.Empty<LocalMailAttachment>();
    public IReadOnlyList<LocalMailInlineImage> InlineImages { get; init; } = Array.Empty<LocalMailInlineImage>();

    public static BodyLoadResult Ok(string content, bool isHtml, IReadOnlyList<LocalMailAttachment> attachments, IReadOnlyList<LocalMailInlineImage>? inlineImages = null) =>
        new(true, content, null) { IsHtml = isHtml, Attachments = attachments, InlineImages = inlineImages ?? Array.Empty<LocalMailInlineImage>() };
    public static BodyLoadResult Fail(string error) => new(false, string.Empty, error);
}

/// <summary>阅读页内部链接代表的命令。</summary>
public enum ReaderAction { None, ShowImages, ShowImagesAlways, OpenAttachment, SaveAttachment }

/// <summary>
/// 邮件阅读页面的生成（与 WebView2 无关，可在 CI 中测试）：
///  * 主题 / 发件人 / 日期等文本一律 HTML 编码；
///  * HTML 正文保留排版，但通过 CSP 禁止一切脚本、表单提交、插件与内嵌框架；
///    同时去掉 &lt;script&gt;、&lt;base&gt;、meta refresh 等元素作为纵深防御（完整净化留给 PR4）；
///  * 纯文本正文编码后放进 pre-wrap 容器，不会被当作 HTML 解析。
/// WebView2 侧另外关闭脚本执行并拦截一切导航（见 MailPage）。
/// </summary>
public static partial class ReaderDocument
{
    /// <summary>
    /// 内容安全策略：禁止脚本、对象、框架、表单提交与基址改写；默认只允许 data: 图片，远程图片地址在生成 HTML 前移除。
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'none'; object-src 'none'; frame-src 'none'; child-src 'none'; " +
        "form-action 'none'; base-uri 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; media-src 'none'";

    /// <summary>用户明确点击“显示图片”后才使用的策略：只有这一次生成的页面允许远程图片。</summary>
    private const string ContentSecurityPolicyWithRemoteImages =
        "default-src 'none'; script-src 'none'; object-src 'none'; frame-src 'none'; child-src 'none'; " +
        "form-action 'none'; base-uri 'none'; style-src 'unsafe-inline'; img-src data: https: http:; font-src data:; media-src 'none'";

    public static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    /// <summary>粗略判断正文是 HTML 还是纯文本。</summary>
    public static bool LooksLikeHtml(string? body) =>
        !string.IsNullOrEmpty(body) && HtmlTagRegex().IsMatch(body);

    /// <summary>把邮件 HTML 处理成可以嵌入阅读页面的片段；默认移除可加载的远程图片地址，并把 cid: 图片换成本地 .eml 中解码出的 data: 内容。</summary>
    public static string PrepareHtmlBody(string html, IReadOnlyList<LocalMailInlineImage>? inlineImages = null, bool allowRemoteImages = false)
    {
        var s = ScriptRegex().Replace(html, string.Empty);
        s = SvgRegex().Replace(s, string.Empty);
        s = DangerousTagRegex().Replace(s, string.Empty);
        s = MetaRegex().Replace(s, string.Empty);
        s = DocumentTagRegex().Replace(s, string.Empty);
        s = ReplaceInlineImages(s, inlineImages);
        if (!allowRemoteImages)
        {
            s = RemoteSourceRegex().Replace(s, string.Empty);
            s = SourceSetRegex().Replace(s, string.Empty);
            s = CssUrlRegex().Replace(s, "url()");
        }
        return s;
    }

    /// <summary>正文里是否有会被默认阻止的远程图片地址（用于决定是否显示“显示图片”按钮）。</summary>
    public static bool HasRemoteImageReferences(string html) => RemoteImageProbeRegex().IsMatch(html);

    private static string ReplaceInlineImages(string html, IReadOnlyList<LocalMailInlineImage>? inlineImages)
    {
        if (inlineImages == null || inlineImages.Count == 0) return html;
        return CidSourceRegex().Replace(html, m =>
        {
            var cid = LocalMailReader.NormalizeContentId(Uri.UnescapeDataString(m.Groups["cid"].Value));
            var image = inlineImages.FirstOrDefault(x => x.ContentId.Equals(cid, StringComparison.OrdinalIgnoreCase));
            if (image == null) return m.Value;
            return m.Groups["lead"].Value + m.Groups["q"].Value + "data:" + image.ContentType + ";base64," + Convert.ToBase64String(image.Data) + m.Groups["q"].Value;
        });
    }

    /// <summary>生成完整阅读页面。</summary>
    /// <param name="actionToken">
    /// 本次页面的随机口令（见 <see cref="NewActionToken"/>）。阅读页自己的“显示图片”“打开附件”链接都带着它；
    /// 邮件正文猜不到这个口令，因此正文里伪造的同名链接不会被当成程序内部命令。为空时不生成这些链接。
    /// </param>
    public static string Build(string? subject, string? senderName, string? senderAddress, string? dateText, string body, bool? isHtml = null, IReadOnlyList<LocalMailAttachment>? attachments = null, IReadOnlyList<LocalMailInlineImage>? inlineImages = null, bool allowRemoteImages = false, string? actionToken = null)
    {
        var hasToken = !string.IsNullOrEmpty(actionToken);
        var htmlBody = isHtml ?? LooksLikeHtml(body);
        var content = htmlBody
            ? PrepareHtmlBody(body, inlineImages, allowRemoteImages)
            : $"<pre class='plain'>{Encode(body)}</pre>";
        var remoteBlocked = htmlBody && !allowRemoteImages && HasRemoteImageReferences(body);
        var remoteLinks = hasToken
            ? $"<a href='{ShowImagesPrefix}{actionToken}'>显示图片</a> <a href='{ShowImagesAlwaysPrefix}{actionToken}'>总是显示此发件人的图片</a>"
            : string.Empty;
        var remoteNote = remoteBlocked
            ? $"    <div class='remote-images'><b>已阻止远程图片。</b> 发件人不能靠这封邮件的图片知道你打开了它。{remoteLinks}</div>\n"
            : string.Empty;

        return Page($@"
    <h2>{Encode(subject)}</h2>
    <div class='header'>
        <p><b>From:</b> {Encode(senderName)} &lt;{Encode(senderAddress)}&gt;</p>
        <p><b>Date:</b> {Encode(dateText)}</p>
    </div>
{remoteNote}    <div class='email-content'>
{content}
    </div>
{AttachmentList(attachments, hasToken ? actionToken : null)}", allowRemoteImages ? ContentSecurityPolicyWithRemoteImages : ContentSecurityPolicy);
    }


    private const string ShowImagesPrefix = "keepraw-show-images:";
    private const string ShowImagesAlwaysPrefix = "keepraw-show-images-always:";
    private const string AttachmentOpenPrefix = "keepraw-attachment-open:";
    private const string AttachmentSavePrefix = "keepraw-attachment-save:";

    /// <summary>每次生成阅读页面时取一个新的随机口令。</summary>
    public static string NewActionToken() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    /// <summary>
    /// 判断一个链接是不是本次页面自己生成的内部命令：必须带着生成页面时的口令。
    /// 邮件正文里写的 keepraw-* 链接没有口令，一律返回 None。
    /// </summary>
    public static ReaderAction ParseAction(string? uri, string? actionToken, out int attachmentIndex)
    {
        attachmentIndex = -1;
        if (string.IsNullOrEmpty(uri) || string.IsNullOrEmpty(actionToken)) return ReaderAction.None;
        if (uri == ShowImagesPrefix + actionToken) return ReaderAction.ShowImages;
        if (uri == ShowImagesAlwaysPrefix + actionToken) return ReaderAction.ShowImagesAlways;
        if (TryParseAttachment(uri, AttachmentOpenPrefix + actionToken + "-", out attachmentIndex)) return ReaderAction.OpenAttachment;
        if (TryParseAttachment(uri, AttachmentSavePrefix + actionToken + "-", out attachmentIndex)) return ReaderAction.SaveAttachment;
        return ReaderAction.None;
    }

    private static bool TryParseAttachment(string uri, string prefix, out int index)
    {
        index = -1;
        if (!uri.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (int.TryParse(uri.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out index)) return true;
        index = -1;
        return false;
    }

    private static string AttachmentList(IReadOnlyList<LocalMailAttachment>? attachments, string? actionToken)
    {
        if (attachments == null || attachments.Count == 0) return string.Empty;
        var items = string.Join("", attachments.Select(a =>
        {
            var size = a.EncodedSize > 0 ? $" ({Math.Max(1, a.EncodedSize / 1024)} KB)" : "";
            var links = actionToken == null
                ? string.Empty
                : $" <a href='{AttachmentOpenPrefix}{actionToken}-{a.Index}'>打开</a> <a href='{AttachmentSavePrefix}{actionToken}-{a.Index}'>另存为</a>";
            return $"<li>{Encode(a.FileName)}{Encode(size)}{links}</li>";
        }));
        return $"    <div class='attachments'><p><b>Attachments</b></p><ul>{items}</ul></div>";
    }

    /// <summary>生成错误 / 可重试页面（正文缺失、读取失败、加载失败）。</summary>
    public static string BuildError(string? subject, string title, string detail) =>
        Page($@"
    <h2>{Encode(subject)}</h2>
    <div class='error'>
        <p><b>{Encode(title)}</b></p>
        <p>{Encode(detail)}</p>
        <p class='hint'>点击“重试”会重新从服务器下载正文。</p>
    </div>");

    private static string Page(string inner, string contentSecurityPolicy = ContentSecurityPolicy) => $@"<!DOCTYPE html>
<html>
<head>
    <meta http-equiv='Content-Security-Policy' content=""{contentSecurityPolicy}"" />
    <meta charset='utf-8' />
    <meta name='viewport' content='width=device-width, initial-scale=1.0' />
    <meta name='referrer' content='no-referrer' />
    <style>
        body {{ font-family: 'Segoe UI', sans-serif; padding: 20px; color: #333; overflow-wrap: break-word; }}
        h2 {{ margin-bottom: 5px; }}
        .header {{ color: #666; font-size: 14px; margin-bottom: 20px; border-bottom: 1px solid #eee; padding-bottom: 10px; }}
        img {{ max-width: 100%; height: auto; }}
        table {{ max-width: 100%; }}
        pre.plain {{ white-space: pre-wrap; font-family: inherit; }}
        .error {{ border: 1px solid #e0b4b4; background: #fff6f6; color: #9f3a38; padding: 12px 16px; border-radius: 4px; }}
        .error .hint {{ color: #666; font-size: 13px; }}
        .attachments {{ border-top: 1px solid #eee; margin-top: 20px; padding-top: 10px; color: #666; font-size: 14px; }}
        .attachments a {{ margin-left: 8px; }}
        .remote-images {{ border: 1px solid #e5c46b; background: #fff8df; color: #5f4b00; padding: 10px 12px; margin-bottom: 16px; border-radius: 4px; }}
        .remote-images a {{ margin-left: 10px; }}
    </style>
</head>
<body>
{inner}
</body>
</html>";

    /// <summary>
    /// 读取本地完整 .eml 并解析出正文。只读取应用邮件目录内的文件；不存在 / 为空路径 / 读取或解析失败都返回明确错误。
    /// </summary>
    public static async Task<BodyLoadResult> LoadBodyAsync(string? path, AppFileCache bodyCache, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BodyLoadResult.Fail("这封邮件的完整 .eml 尚未下载（打开邮件时优先下载）。");
        if (!bodyCache.IsInside(path))
            return BodyLoadResult.Fail("邮件文件路径不在应用邮件目录内，已拒绝读取。");
        if (!File.Exists(path))
            return BodyLoadResult.Fail("本地 .eml 文件不存在（可能已被删除或移动）。");
        try
        {
            var content = await LocalMailReader.LoadAsync(path, ct).ConfigureAwait(false);
            return BodyLoadResult.Ok(content.Body, content.IsHtml, content.Attachments, content.InlineImages);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MimeKit.ParseException)
        {
            return BodyLoadResult.Fail($"读取或解析本地 .eml 失败：{ex.Message}");
        }
    }

    [GeneratedRegex(@"<(html|head|body|div|p|br|table|span|a|img|b|i|strong|font|center|h[1-6]|ul|ol|li)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"<script\b[^>]*>.*?</script\s*>|<script\b[^>]*/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptRegex();

    [GeneratedRegex(@"</?(base|iframe|frame|frameset|object|embed|applet|form|link)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DangerousTagRegex();

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaRegex();

    [GeneratedRegex(@"</?(html|head|body)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DocumentTagRegex();

    [GeneratedRegex(@"(?<lead>\s(?:src|poster)\s*=\s*)(?<q>[\x22'])cid:(?<cid>[^\x22']+)\k<q>", RegexOptions.IgnoreCase)]
    private static partial Regex CidSourceRegex();

    [GeneratedRegex(@"(?<lead>\s(?:src|poster)\s*=\s*)(?:[\x22'](?:https?:)?//[^\x22']*[\x22']|(?:https?:)?//[^\s>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteSourceRegex();

    [GeneratedRegex(@"\ssrcset\s*=\s*(?:[\x22'][^\x22']*[\x22']|[^\s>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SourceSetRegex();

    [GeneratedRegex(@"url\(\s*[\x22']?(?:https?:)?//[^\x22')\s]+[\x22']?\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrlRegex();

    [GeneratedRegex(@"(?:<(?:img|input|source)\b[^>]*\s(?:src|srcset)\s*=\s*[\x22']?(?:https?:)?//)|(?:url\(\s*[\x22']?(?:https?:)?//)", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteImageProbeRegex();

    [GeneratedRegex(@"<svg\b[^>]*>.*?</svg\s*>|<svg\b[^>]*/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SvgRegex();
}
