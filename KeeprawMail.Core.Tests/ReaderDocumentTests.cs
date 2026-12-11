using KeeprawMail.Core.Reading;
using KeeprawMail.Core.Storage;

namespace KeeprawMail.Core.Tests;

/// <summary>
/// 邮件正文空白问题：邮件 ID 形如 "accountId|folder|uid"，Windows 文件名不允许 "|"，
/// 旧实现直接把它拼进临时文件名，写文件失败又被吞掉，于是正文区域空白。
/// </summary>
public class ReaderDocumentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "krm-reader-" + Guid.NewGuid().ToString("N"));
    private readonly AppFileCache _reader;
    private readonly AppFileCache _bodies;

    public ReaderDocumentTests()
    {
        _reader = new AppFileCache(Path.Combine(_root, "ReaderCache"));
        _bodies = new AppFileCache(Path.Combine(_root, "Emails"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    public static TheoryData<string> HostileIds() => new()
    {
        "acc-1|INBOX|42",
        "acc-1|[Gmail]/Sent Mail|7",
        "acc:1|C:\\Windows\\system32|..\\..\\evil",
        "账号|收件箱/重要|99",
        "acc|" + new string('长', 600) + "|1",
        "acc|<>\"*?|\u0001|3",
    };

    [Theory]
    [MemberData(nameof(HostileIds))]
    public async Task CacheFileName_IsSafe_ForAnyEmailId(string emailId)
    {
        var path = _reader.GetFlatPath(emailId);
        var name = Path.GetFileName(path);

        Assert.Matches("^[0-9a-f]{64}\\.html$", name);
        Assert.True(_reader.IsInside(path));
        Assert.Equal(path, _reader.GetFlatPath(emailId)); // 稳定
        // 真正写入并读回（Windows CI 上验证 | : / 等字符不再导致写文件失败）
        await _reader.WriteTextAsync(path, "<p>x</p>");
        Assert.True(File.Exists(path));

        var body = _bodies.GetBodyPath("账号|1", emailId);
        Assert.True(_bodies.IsInside(body));
        await _bodies.WriteTextAsync(body, "b");
        Assert.True(File.Exists(body));
    }

    [Fact]
    public void DifferentEmails_GetDifferentFiles()
    {
        var ids = Enumerable.Range(0, 50).Select(i => $"acc|INBOX|{i}").ToList();
        Assert.Equal(50, ids.Select(id => _reader.GetFlatPath(id)).Distinct().Count());
    }

    [Fact]
    public void HeaderFields_AreHtmlEncoded()
    {
        var html = ReaderDocument.Build("<script>alert(1)</script> & 测试 | a:b/c", "Eve <img src=x onerror=alert(1)>", "e@x\"><b>", "2026-10-20", "<p>hello</p>");
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; 测试 | a:b/c", html);
        Assert.DoesNotContain("<img src=x onerror", html);
        Assert.DoesNotContain("e@x\"><b>", html);
    }

    [Fact]
    public void HtmlBody_KeepsFormatting_ButScriptsAndDangerousElementsAreRemoved_AndCspBlocksScripts()
    {
        var body = "<html><head><meta http-equiv='refresh' content='0;url=http://evil'><base href='http://evil/'></head>" +
                   "<body><p style='color:red'>Hi <b>there</b></p><table><tr><td>t</td></tr></table>" +
                   "<script>steal()</script><iframe src='http://evil'></iframe><form action='http://evil'><input></form></body></html>";
        var html = ReaderDocument.Build("s", "n", "a", "d", body);

        Assert.Contains("<p style='color:red'>Hi <b>there</b></p>", html);
        Assert.Contains("<table>", html);
        Assert.DoesNotContain("steal()", html);
        Assert.DoesNotContain("<iframe", html);
        Assert.DoesNotContain("<base", html);
        Assert.DoesNotContain("refresh", html);
        Assert.DoesNotContain("<form", html);
        Assert.Contains("Content-Security-Policy", html);
        Assert.Contains("script-src 'none'", html);
        // CSP 必须出现在任何邮件内容之前
        Assert.True(html.IndexOf("Content-Security-Policy", StringComparison.Ordinal) < html.IndexOf("Hi <b>there", StringComparison.Ordinal));
    }

    [Fact]
    public void PlainTextBody_IsEncoded_AndPreservesLineBreaks()
    {
        var html = ReaderDocument.Build("s", "n", "a", "d", "line1\nif a < b && c > d\n<not a tag");
        Assert.Contains("<pre class='plain'>line1\nif a &lt; b &amp;&amp; c &gt; d\n&lt;not a tag</pre>", html);
    }

    [Fact]
    public async Task MissingBody_GivesClearError_NotBlank()
    {
        var r1 = await ReaderDocument.LoadBodyAsync("", _bodies);
        Assert.False(r1.Success);
        Assert.Contains("尚未下载", r1.Error);

        var r2 = await ReaderDocument.LoadBodyAsync(_bodies.GetBodyPath("a", "a|INBOX|1"), _bodies);
        Assert.False(r2.Success);
        Assert.Contains("不存在", r2.Error);

        var r3 = await ReaderDocument.LoadBodyAsync(Path.Combine(_root, "..", "secret.txt"), _bodies);
        Assert.False(r3.Success);
        Assert.Contains("拒绝读取", r3.Error);

        var page = ReaderDocument.BuildError("主题 <x>", "无法显示邮件正文", r2.Error!);
        Assert.Contains("无法显示邮件正文", page);
        Assert.Contains("主题 &lt;x&gt;", page);
        Assert.Contains("重试", page);
    }

    [Fact]
    public async Task ExistingBody_LoadsAndRenders()
    {
        var raw = System.Text.Encoding.UTF8.GetBytes(
            "From: A <a@example.test>\r\n"
            + "Subject: s\r\n"
            + "Content-Type: text/html; charset=utf-8\r\n\r\n"
            + "<div>正文内容</div>");
        var path = await new RawMailStore(_bodies).WriteMessageAsync("a", "INBOX", 1, raw);
        var r = await ReaderDocument.LoadBodyAsync(path, _bodies);
        Assert.True(r.Success);
        Assert.True(r.IsHtml);
        Assert.Contains("<div>正文内容</div>", ReaderDocument.Build("s", "n", "a", "d", r.Content, r.IsHtml));
    }


    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../evil.txt", ".._evil.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("name. ", "name")]
    [InlineData("", "attachment-2")]
    public void AttachmentFileName_IsSafe(string input, string expected)
    {
        Assert.Equal(expected, LocalMailReader.SafeAttachmentFileName(input, 1));
    }


    [Fact]
    public void RemoteImages_AreNotLoadableByDefault_AndCanBeAllowedExplicitly()
    {
        var body = "<html><body><p>hello</p><img src=\"https://tracker.example/pixel.gif\" srcset=\"https://tracker.example/x1.png 1x, https://tracker.example/x2.png 2x\"><img src=https://tracker.example/unquoted.gif><div style=\"background-image:url('https://tracker.example/bg.gif')\">x</div><img src='//tracker.example/protocol.gif'><svg><image href='https://tracker.example/svg.png'></image></svg></body></html>";
        var blocked = ReaderDocument.Build("s", "n", "a", "d", body, true, actionToken: "TOKEN");

        Assert.Contains("已阻止远程图片", blocked);
        Assert.Contains("keepraw-show-images:TOKEN", blocked);
        Assert.Contains("img-src data:", blocked);
        Assert.DoesNotContain("https://tracker.example", blocked);
        Assert.DoesNotContain("srcset=", blocked);
        Assert.DoesNotContain("//tracker.example/protocol.gif", blocked);
        Assert.DoesNotContain("<svg", blocked);

        var allowed = ReaderDocument.Build("s", "n", "a", "d", body, true, allowRemoteImages: true);
        Assert.Contains("src=\"https://tracker.example/pixel.gif\"", allowed);
        Assert.Contains("img-src data: https:;", allowed);
        Assert.DoesNotContain("已阻止远程图片", allowed);
    }

    [Fact]
    public void CidImage_UsesDecodedLocalBytes()
    {
        var image = new LocalMailInlineImage("pixel@local", "image/png", new byte[] { 1, 2, 3, 4 });
        var html = ReaderDocument.Build("s", "n", "a", "d", "<html><body><img src='cid:%3Cpixel%40local%3E'></body></html>", true, inlineImages: new[] { image });

        Assert.Contains("src='data:image/png;base64,AQIDBA=='", html);
        Assert.DoesNotContain("cid:%3Cpixel", html);
    }

    [Fact]
    public async System.Threading.Tasks.Task Attachments_ChineseNamesNestedMultipart_AndInlineImageSeparated()
    {
        var message = new MimeKit.MimeMessage();
        message.From.Add(MimeKit.MailboxAddress.Parse("a@example.test"));
        var html = new MimeKit.TextPart(MimeKit.Text.TextFormat.Html) { Text = "<p>正文 <img src='cid:pixel@local'></p>" };
        var pixel = new MimeKit.MimePart("image", "png")
        {
            ContentId = "pixel@local",
            FileName = "像素.png",
            Content = new MimeKit.MimeContent(new MemoryStream(new byte[] { 9, 8, 7 })),
            ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Inline),
        };
        var related = new MimeKit.MultipartRelated { html, pixel };
        var attachment = new MimeKit.MimePart("application", "pdf")
        {
            FileName = "季度报告 中文.pdf",
            Content = new MimeKit.MimeContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("pdf-data"))),
            ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Attachment),
        };
        var innerMixed = new MimeKit.Multipart("mixed") { related, attachment };
        message.Body = new MimeKit.Multipart("mixed") { innerMixed };

        var extracted = LocalMailReader.Extract(message);

        var a = Assert.Single(extracted.Attachments);
        Assert.Equal("季度报告 中文.pdf", a.FileName);
        Assert.Equal("application/pdf", a.ContentType);
        var inline = Assert.Single(extracted.InlineImages);
        Assert.Equal("pixel@local", inline.ContentId);
        Assert.Equal(new byte[] { 9, 8, 7 }, inline.Data);
        Assert.DoesNotContain(extracted.Attachments, x => x.ContentType == "image/png");

        using var stream = new MemoryStream();
        message.WriteTo(stream);
        var path = Path.Combine(_root, "nested.eml");
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(path, stream.ToArray());
        var target = Path.Combine(_root, "out.pdf");
        await LocalMailReader.SaveAttachmentAsync(path, 0, target);
        Assert.Equal("pdf-data", System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(target)));
    }



    [Fact]
    public void AttachmentImage_WithContentId_RemainsAttachment()
    {
        var message = new MimeKit.MimeMessage();
        var image = new MimeKit.MimePart("image", "png")
        {
            ContentId = "attachment-image@local",
            FileName = "作为附件的图片.png",
            Content = new MimeKit.MimeContent(new MemoryStream(new byte[] { 1 })),
            ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Attachment),
        };
        message.Body = new MimeKit.Multipart("mixed")
        {
            new MimeKit.TextPart(MimeKit.Text.TextFormat.Plain) { Text = "body" },
            image,
        };

        var extracted = LocalMailReader.Extract(message);

        var attachment = Assert.Single(extracted.Attachments);
        Assert.Equal("作为附件的图片.png", attachment.FileName);
        Assert.Empty(extracted.InlineImages);
    }

    [Theory]
    [InlineData("keepraw-show-images:TOKEN", ReaderAction.ShowImages, -1)]
    [InlineData("keepraw-show-images-always:TOKEN", ReaderAction.ShowImagesAlways, -1)]
    [InlineData("keepraw-attachment-open:TOKEN-2", ReaderAction.OpenAttachment, 2)]
    [InlineData("keepraw-attachment-save:TOKEN-3", ReaderAction.SaveAttachment, 3)]
    public void InternalLinks_WithThisPagesToken_AreRecognised(string uri, ReaderAction expected, int expectedIndex)
    {
        Assert.Equal(expected, ReaderDocument.ParseAction(uri, "TOKEN", out var index));
        Assert.Equal(expectedIndex, index);
    }

    [Theory]
    [InlineData("keepraw-show-images:")]
    [InlineData("keepraw-show-images-always:")]
    [InlineData("keepraw-attachment-open:0")]
    [InlineData("keepraw-attachment-save:0")]
    [InlineData("keepraw-attachment:0")]
    [InlineData("keepraw-show-images:OTHER")]
    [InlineData("keepraw-attachment-open:OTHER-0")]
    [InlineData("keepraw-attachment-open:TOKEN-")]
    [InlineData("keepraw-attachment-open:TOKEN--1")]
    [InlineData("https://example.test/keepraw-attachment-open:TOKEN-2")]
    public void InternalLinks_ForgedByMailContent_AreIgnored(string uri)
    {
        Assert.Equal(ReaderAction.None, ReaderDocument.ParseAction(uri, "TOKEN", out var index));
        Assert.Equal(-1, index);
        Assert.Equal(ReaderAction.None, ReaderDocument.ParseAction(uri, "", out _));
        Assert.Equal(ReaderAction.None, ReaderDocument.ParseAction(uri, null, out _));
    }

    [Fact]
    public void Page_OnlyItsOwnLinksCarryTheToken()
    {
        var attachments = new[] { new LocalMailAttachment(0, "a.txt", "text/plain", 10) };
        var token = ReaderDocument.NewActionToken();
        var page = ReaderDocument.Build("s", "n", "a", "d", "<p>x</p><img src='https://tracker.example/p.gif'>", true, attachments, actionToken: token);

        Assert.Equal(32, token.Length);
        Assert.NotEqual(token, ReaderDocument.NewActionToken());
        Assert.Contains($"keepraw-show-images:{token}'", page);
        Assert.Contains($"keepraw-show-images-always:{token}'", page);
        Assert.Contains($"keepraw-attachment-open:{token}-0'", page);
        Assert.Contains($"keepraw-attachment-save:{token}-0'", page);

        var withoutToken = ReaderDocument.Build("s", "n", "a", "d", "<p>x</p><img src='https://tracker.example/p.gif'>", true, attachments);
        Assert.DoesNotContain("keepraw-", withoutToken);
    }

    [Fact]
    public void NavigationFailurePage_IsReadable()
    {
        var page = ReaderDocument.BuildError("s", "加载阅读页面失败", "WebView2 导航失败：ConnectionAborted");
        Assert.Contains("ConnectionAborted", page);
        Assert.Contains("script-src 'none'", page);
    }

    private const string HtmlBody = "<html><body><div style=\"background:#fff;color:#000\">hello</div><img src=\"cid:x\"></body></html>";

    [Fact]
    public void LightAppearance_HasNoInversionAndNoColorToggle()
    {
        var html = ReaderDocument.Build("s", "n", "a@example.test", "d", HtmlBody, true, actionToken: "TOKEN");

        Assert.Contains("--bg:#ffffff", html);
        Assert.DoesNotContain("color-scheme:dark", html);
        Assert.Contains("<div class='email-content'>", html);
        Assert.DoesNotContain("keepraw-colors-", html);
    }

    [Fact]
    public void DarkAppearance_InvertsHtmlBody_KeepsImagesOriginal_AndOffersOriginalColors()
    {
        var html = ReaderDocument.Build("s", "n", "a@example.test", "d", HtmlBody, true, actionToken: "TOKEN", appearance: ReaderAppearance.Dark);

        Assert.Contains("color-scheme:dark", html);
        Assert.Contains("--bg:#20231f", html);
        Assert.Contains("<div class='email-content inverted'>", html);
        Assert.Contains(".email-content.inverted { background: #dbdeda; color: #1a1c19; filter: invert(1) hue-rotate(180deg); }", html);
        Assert.Contains(".email-content.inverted img, .email-content.inverted video, .email-content.inverted picture { filter: invert(1) hue-rotate(180deg); }", html);
        Assert.Contains("<a href='keepraw-colors-original:TOKEN'>按原样显示</a>", html);
        Assert.DoesNotContain("keepraw-colors-dark:", html);
        // 深色只靠样式实现，脚本仍然一律禁止
        Assert.Contains("script-src 'none'", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void DarkOriginalAppearance_ShowsBodyOnWhiteCard_AndOffersDarkColors()
    {
        var html = ReaderDocument.Build("s", "n", "a@example.test", "d", HtmlBody, true, actionToken: "TOKEN", appearance: ReaderAppearance.DarkOriginal);

        Assert.Contains("color-scheme:dark", html);
        Assert.Contains("<div class='email-content original'>", html);
        Assert.DoesNotContain("<div class='email-content inverted'>", html);
        Assert.Contains("<a href='keepraw-colors-dark:TOKEN'>改回深色显示</a>", html);
        Assert.DoesNotContain("keepraw-colors-original:", html);
    }

    [Fact]
    public void DarkAppearance_PlainTextBody_UsesPageColorsWithoutInversion()
    {
        var html = ReaderDocument.Build("s", "n", "a@example.test", "d", "plain text", false, actionToken: "TOKEN", appearance: ReaderAppearance.Dark);

        Assert.Contains("color-scheme:dark", html);
        Assert.Contains("<div class='email-content'>", html);
        Assert.DoesNotContain("keepraw-colors-", html);
    }

    [Fact]
    public void ColorActions_NeedTheReaderToken()
    {
        Assert.Equal(ReaderAction.ShowOriginalColors, ReaderDocument.ParseAction("keepraw-colors-original:TOKEN", "TOKEN", out _));
        Assert.Equal(ReaderAction.ShowDarkColors, ReaderDocument.ParseAction("keepraw-colors-dark:TOKEN", "TOKEN", out _));
        Assert.Equal(ReaderAction.None, ReaderDocument.ParseAction("keepraw-colors-original:", "TOKEN", out _));
        Assert.Equal(ReaderAction.None, ReaderDocument.ParseAction("keepraw-colors-original:WRONG", "TOKEN", out _));

        // 邮件正文里自己写的同名链接拿不到口令，生成的页面里只有程序加的那一个
        var html = ReaderDocument.Build("s", "n", "a", "d", "<html><body><a href='keepraw-colors-original:'>x</a></body></html>", true, actionToken: "TOKEN", appearance: ReaderAppearance.Dark);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "keepraw-colors-original:TOKEN"));
    }

    [Fact]
    public void Header_ShowsSenderAvatar_AndAttachmentsAreCards()
    {
        var attachments = new[] { new LocalMailAttachment(0, "report.pdf", "application/pdf", 4096) };
        var html = ReaderDocument.Build("s", "Alice", "alice@example.test", "d", "<p>x</p>", true, attachments, actionToken: "TOKEN");

        Assert.Contains("<div class='avatar'>A</div>", html);
        Assert.Contains("附件（1）", html);
        Assert.Contains("<span class='name'>report.pdf</span><span class='size'>4 KB</span>", html);
        Assert.Contains("keepraw-attachment-open:TOKEN-0", html);
    }

    [Theory]
    [InlineData(ReaderAppearance.Light)]
    [InlineData(ReaderAppearance.Dark)]
    public void Page_UsesThemeColorsAndFonts_NoFluentBlueOrPerSenderColor(ReaderAppearance appearance)
    {
        var html = ReaderDocument.Build("s", "Alice", "alice@example.test", "d", "<p>x</p>", true, actionToken: "TOKEN", appearance: appearance);

        Assert.Contains("font-family: Inter, MiSans, 'Microsoft YaHei UI', 'Microsoft YaHei', sans-serif", html);
        Assert.Contains("a { color: var(--fg); text-decoration: underline;", html);
        Assert.Contains(".avatar { flex: none; width: 40px; height: 40px; border-radius: 50%; background: var(--chip); color: var(--fg);", html);
        foreach (var old in new[] { "#202020", "#60cdff", "#005fb8", "#1b1b1b", "Segoe UI", "--link" })
            Assert.DoesNotContain(old, html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ErrorPage_FollowsDarkTheme()
    {
        Assert.Contains("color-scheme:dark", ReaderDocument.BuildError("s", "t", "d", dark: true));
        Assert.DoesNotContain("color-scheme:dark", ReaderDocument.BuildError("s", "t", "d"));
    }
}
