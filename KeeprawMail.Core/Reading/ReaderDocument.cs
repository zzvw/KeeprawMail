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
public enum ReaderAction { None, ShowImages, ShowImagesAlways, OpenAttachment, SaveAttachment, ShowOriginalColors, ShowDarkColors }

/// <summary>
/// 阅读页配色。Light：浅色。Dark：页面和邮件正文都是深底浅字（HTML 正文整体反色，图片再反回来保持原色）。
/// DarkOriginal：页面是深色，邮件正文按发件人写的样子显示在一张白底卡片上。
/// </summary>
public enum ReaderAppearance { Light, Dark, DarkOriginal }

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
        "form-action 'none'; base-uri 'none'; style-src 'unsafe-inline'; img-src data: https:; font-src data:; media-src 'none'";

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
    public static string Build(string? subject, string? senderName, string? senderAddress, string? dateText, string body, bool? isHtml = null, IReadOnlyList<LocalMailAttachment>? attachments = null, IReadOnlyList<LocalMailInlineImage>? inlineImages = null, bool allowRemoteImages = false, string? actionToken = null, ReaderAppearance appearance = ReaderAppearance.Light)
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
            ? $"    <div class='note'><b>已阻止远程图片。</b> 发件人不能靠这封邮件的图片知道你打开了它。{remoteLinks}</div>\n"
            : string.Empty;

        // 纯文本正文没有自带颜色，直接用页面的颜色；只有 HTML 正文需要反色或白底卡片
        var contentClass = !htmlBody || appearance == ReaderAppearance.Light ? "email-content"
            : appearance == ReaderAppearance.Dark ? "email-content inverted"
            : "email-content original";
        var colorToggle = !htmlBody || !hasToken || appearance == ReaderAppearance.Light ? string.Empty
            : appearance == ReaderAppearance.Dark
                ? $"    <div class='color-toggle'><a href='{OriginalColorsPrefix}{actionToken}'>按原样显示</a></div>\n"
                : $"    <div class='color-toggle'><a href='{DarkColorsPrefix}{actionToken}'>改回深色显示</a></div>\n";

        var avatarColor = Layout.SenderAvatar.Colors[Layout.SenderAvatar.ColorIndex(senderName, senderAddress)];
        return Page($@"
    <h1>{Encode(subject)}</h1>
    <div class='header'>
        <div class='avatar' style='background:{avatarColor}'>{Encode(Layout.SenderAvatar.Initial(senderName, senderAddress))}</div>
        <div class='who'>
            <div class='from'><b>{Encode(senderName)}</b> <span>&lt;{Encode(senderAddress)}&gt;</span></div>
            <div class='date'>{Encode(dateText)}</div>
        </div>
    </div>
{remoteNote}{colorToggle}    <div class='{contentClass}'>
{content}
    </div>
{AttachmentList(attachments, hasToken ? actionToken : null)}", allowRemoteImages ? ContentSecurityPolicyWithRemoteImages : ContentSecurityPolicy, appearance != ReaderAppearance.Light);
    }


    private const string ShowImagesPrefix = "keepraw-show-images:";
    private const string ShowImagesAlwaysPrefix = "keepraw-show-images-always:";
    private const string AttachmentOpenPrefix = "keepraw-attachment-open:";
    private const string AttachmentSavePrefix = "keepraw-attachment-save:";
    private const string OriginalColorsPrefix = "keepraw-colors-original:";
    private const string DarkColorsPrefix = "keepraw-colors-dark:";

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
        if (uri == OriginalColorsPrefix + actionToken) return ReaderAction.ShowOriginalColors;
        if (uri == DarkColorsPrefix + actionToken) return ReaderAction.ShowDarkColors;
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
            var size = a.EncodedSize > 0 ? $"<span class='size'>{Math.Max(1, a.EncodedSize / 1024)} KB</span>" : "";
            var links = actionToken == null
                ? string.Empty
                : $"<a href='{AttachmentOpenPrefix}{actionToken}-{a.Index}'>打开</a><a href='{AttachmentSavePrefix}{actionToken}-{a.Index}'>另存为</a>";
            return $"<div class='attachment'><span class='name'>{Encode(a.FileName)}</span>{size}{links}</div>";
        }));
        return $"    <div class='attachments'><div class='title'>附件（{attachments.Count}）</div>{items}</div>";
    }

    /// <summary>生成错误 / 可重试页面（正文缺失、读取失败、加载失败）。</summary>
    public static string BuildError(string? subject, string title, string detail, bool dark = false) =>
        Page($@"
    <h1>{Encode(subject)}</h1>
    <div class='error'>
        <p><b>{Encode(title)}</b></p>
        <p>{Encode(detail)}</p>
        <p class='hint'>点击“重试”会重新从服务器下载正文。</p>
    </div>", ContentSecurityPolicy, dark);

    private const string LightColors =
        "--bg:#ffffff; --fg:#1b1b1b; --muted:#5f5f5f; --line:#e5e5e5; --card:#f5f5f5; --link:#005fb8; " +
        "--note-bg:#fff4ce; --note-line:#f0d98c; --note-fg:#3d3000; --err-bg:#fde7e9; --err-line:#f1bbbc; --err-fg:#8e1a1f;";

    private const string DarkColors =
        "color-scheme:dark; --bg:#202020; --fg:#ffffff; --muted:#c5c5c5; --line:#3a3a3a; --card:#2d2d2d; --link:#60cdff; " +
        "--note-bg:#433519; --note-line:#5c4a1f; --note-fg:#ffe9a8; --err-bg:#442726; --err-line:#6b3433; --err-fg:#ffb3b0;";

    /// <summary>
    /// 深色下的 HTML 正文：先给正文一块浅色底（反色后正好等于页面底色 #202020），再整体反色并把色相转回来，
    /// 于是白底黑字变成深底浅字、彩色大致保持原来的色相；图片和视频再反一次，保持原色。全部是 CSS，阅读页不需要脚本。
    /// </summary>
    private const string InvertFilter = "invert(1) hue-rotate(180deg)";

    private static string Page(string inner, string contentSecurityPolicy = ContentSecurityPolicy, bool dark = false) => $@"<!DOCTYPE html>
<html>
<head>
    <meta http-equiv='Content-Security-Policy' content=""{contentSecurityPolicy}"" />
    <meta charset='utf-8' />
    <meta name='viewport' content='width=device-width, initial-scale=1.0' />
    <meta name='referrer' content='no-referrer' />
    <style>
        :root {{ {(dark ? DarkColors : LightColors)} }}
        body {{ font-family: 'Segoe UI Variable Text', 'Segoe UI', 'Microsoft YaHei UI', sans-serif; margin: 0; padding: 20px 28px 28px; background: var(--bg); color: var(--fg); overflow-wrap: break-word; }}
        h1 {{ font-size: 22px; font-weight: 600; line-height: 1.3; margin: 0 0 14px; }}
        .header {{ display: flex; align-items: center; gap: 12px; padding-bottom: 14px; margin-bottom: 16px; border-bottom: 1px solid var(--line); }}
        .avatar {{ flex: none; width: 40px; height: 40px; border-radius: 50%; color: #fff; font-size: 17px; font-weight: 600; display: flex; align-items: center; justify-content: center; }}
        .who {{ min-width: 0; font-size: 14px; }}
        .from span, .date {{ color: var(--muted); }}
        .date {{ font-size: 12px; margin-top: 2px; }}
        a {{ color: var(--link); }}
        .email-content img {{ max-width: 100%; height: auto; }}
        .email-content table {{ max-width: 100%; }}
        .email-content.inverted {{ background: #dfdfdf; color: #1b1b1b; filter: {InvertFilter}; }}
        .email-content.inverted img, .email-content.inverted video, .email-content.inverted picture {{ filter: {InvertFilter}; }}
        .email-content.inverted picture img {{ filter: none; }}
        .email-content.original {{ background: #ffffff; color: #1b1b1b; color-scheme: light; padding: 16px; border-radius: 8px; }}
        .email-content.inverted a, .email-content.original a {{ color: #005fb8; }}
        pre.plain {{ white-space: pre-wrap; font-family: inherit; margin: 0; }}
        .color-toggle {{ text-align: right; font-size: 12px; margin: -6px 0 10px; }}
        .note {{ border: 1px solid var(--note-line); background: var(--note-bg); color: var(--note-fg); padding: 10px 12px; margin-bottom: 16px; border-radius: 6px; font-size: 13px; }}
        .note a {{ margin-left: 10px; }}
        .error {{ border: 1px solid var(--err-line); background: var(--err-bg); color: var(--err-fg); padding: 12px 16px; border-radius: 6px; }}
        .error .hint {{ color: var(--muted); font-size: 13px; }}
        .attachments {{ border-top: 1px solid var(--line); margin-top: 24px; padding-top: 14px; display: flex; flex-wrap: wrap; gap: 8px; font-size: 13px; }}
        .attachments .title {{ flex-basis: 100%; color: var(--muted); }}
        .attachment {{ display: flex; align-items: center; gap: 10px; max-width: 100%; padding: 8px 12px; background: var(--card); border: 1px solid var(--line); border-radius: 6px; }}
        .attachment .name {{ font-weight: 600; overflow: hidden; text-overflow: ellipsis; }}
        .attachment .size {{ color: var(--muted); white-space: nowrap; }}
        .attachment a {{ white-space: nowrap; text-decoration: none; }}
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
