using System.Text;
using KeeprawMail.Core.Search;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Tests.Sync;
using MimeKit;

namespace KeeprawMail.Core.Tests.Search;

/// <summary>任务 2：完整正文、中文分词、扩展语法、命中上下文的真实 SQLite 测试。</summary>
public class FullTextSearchTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private uint _uid;

    public async Task InitializeAsync() => await _db.WithAccountsAsync("a", "b");
    public Task DisposeAsync() { _db.Dispose(); return Task.CompletedTask; }

    [Theory]
    [InlineData("电子发票", "电子 子发 发票 票")]
    [InlineData("电子，发票", "电子 子发 发票 票")]
    [InlineData("您好，世界", "您好 好世 世界 界")]
    [InlineData("ミーティング", "ミー ーテ ティ ィン ング グ")]
    public void Normalizer_CjkRuns_BecomeBigramsAndFinalUnigram(string input, string expected) =>
        Assert.Equal(expected, SearchTextNormalizer.ToIndexText(input));

    [Fact]
    public async Task TwoCharacterWord_SingleCharacter_MixedLanguage_AreFoundInFullBody()
    {
        await SaveRawAsync("plain", "开头有很多字。这里有一张电子发票，invoice number 1234。结尾还有很多字。");

        Assert.Equal(new[] { "plain" }, await SubjectsAsync("发票"));
        Assert.Equal(new[] { "plain" }, await SubjectsAsync("票"));
        Assert.Equal(new[] { "plain" }, await SubjectsAsync("发票 invoice"));
        Assert.Empty(await SubjectsAsync("票 invoice number 12345")); // 1234 不能匹配 12345
    }

    [Fact]
    public async Task TraditionalChinese_AndJapaneseKana_AreIndexedAsCjk()
    {
        await SaveRawAsync("traditional", "這裡是電子發票內容");
        await SaveRawAsync("japanese", "明日のミーティングは十時です");

        Assert.Equal(new[] { "traditional" }, await SubjectsAsync("電子發票"));
        Assert.Equal(new[] { "traditional" }, await SubjectsAsync("票"));
        Assert.Equal(new[] { "japanese" }, await SubjectsAsync("ミーティング"));
        Assert.Equal(new[] { "japanese" }, await SubjectsAsync("ング"));
    }

    [Fact]
    public async Task QuotedChinesePhrase_PunctuationDifference_StillMatches()
    {
        await SaveRawAsync("punctuation", "您好！张经理，合同已经盖章。");
        var page = await SearchAsync("\"您好，张经理\"");
        var item = Assert.Single(page.Items);
        Assert.Equal("punctuation", item.Subject);
        Assert.Contains("您好！张经理", item.SearchContext);
        Assert.Contains(item.SearchHighlights, h => item.SearchContext.Substring(h.Start, h.Length).Contains("您好"));
    }

    [Fact]
    public async Task BodyBeyondFirst280Characters_IsSearchable()
    {
        var body = new string('很', 500) + "仓库尾箱钥匙" + new string('忙', 500);
        await SaveRawAsync("longbody", body);
        Assert.Equal(new[] { "longbody" }, await SubjectsAsync("尾箱钥匙"));
    }

    [Fact]
    public async Task ToCcFilenameAndHasAttachment_FiltersWork()
    {
        await SaveRawAsync("target", "正文没有特殊词", recipients: "张三 <zhangsan@example.test>", cc: "李四 <lisi@example.test>", attachment: true);
        await SaveRawAsync("other", "正文没有特殊词", recipients: "王五 <wangwu@example.test>");

        Assert.Equal(new[] { "target" }, await SubjectsAsync("to:zhangsan"));
        Assert.Equal(new[] { "target" }, await SubjectsAsync("to:张三"));
        Assert.Equal(new[] { "target" }, await SubjectsAsync("cc:lisi"));
        Assert.Equal(new[] { "target" }, await SubjectsAsync("filename:季度报告.pdf"));
        Assert.Equal(new[] { "target" }, await SubjectsAsync("has:attachment"));
        Assert.Empty(await SubjectsAsync("filename:季度报告.pdf has:attachment to:wangwu"));
    }


    [Fact]
    public async Task RecipientHit_KeepsReadableContext_WhenMetadataDidNotHaveAddresses()
    {
        // 模拟 v6 升级来的邮件：Emails 里还没有 Recipients/Cc，但本地 .eml 本身有收件人。
        await SaveRawAsync("recipient-context", "正文里没有收件人姓名", recipients: "张三 <zhangsan@example.test>", metadataHasAddresses: false);

        var item = Assert.Single((await SearchAsync("to:张三")).Items);
        Assert.Equal("recipient-context", item.Subject);
        Assert.Contains("张三", item.SearchContext);
        Assert.Contains(item.SearchHighlights, h => item.SearchContext.Substring(h.Start, h.Length).Contains("张三"));
    }

    [Fact]
    public async Task DateAndMailboxFilters_WorkWithTextTerms()
    {
        await SaveRawAsync("old-inbox", "报销材料已经收到", mailbox: "INBOX", date: new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero));
        await SaveRawAsync("new-inbox", "报销材料已经收到", mailbox: "INBOX", date: new DateTimeOffset(2026, 2, 10, 12, 0, 0, TimeSpan.Zero));
        await SaveRawAsync("new-archive", "报销材料已经收到", mailbox: "Archive", date: new DateTimeOffset(2026, 2, 10, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(new[] { "new-inbox", "new-archive" }, await SubjectsAsync("报销 after:2026-02-01"));
        Assert.Equal(new[] { "old-inbox" }, await SubjectsAsync("报销 before:2026-02-01"));
        Assert.Equal(new[] { "new-archive" }, await SubjectsAsync("报销 in:Archive"));
        Assert.Empty(await SubjectsAsync("报销 in:archive")); // INBOX 以外的文件夹名不做大小写折叠
        Assert.Equal(new[] { "new-inbox" }, await SubjectsAsync("报销 in:inbox after:2026-02-01"));
    }

    [Fact]
    public async Task RebuildInProgress_SearchWorksAndReportsIncomplete()
    {
        var mail = await SaveRawAsync("queued", "重建队列测试正文", indexNow: false);
        Assert.True((await _db.Emails.GetSearchIndexPendingCountAsync()) > 0);

        // 还没入索引时搜索可用（不抛错），只是没有这封结果并明确报告索引未建完。
        var before = await SearchAsync("队列测试", indexNow: false);
        Assert.Empty(before.Items);
        Assert.True(before.IsIndexBuilding);

        var after = await SearchAsync("队列测试");
        Assert.Equal(mail.Id, Assert.Single(after.Items).Id);
        Assert.False(after.IsIndexBuilding);
    }

    [Fact]
    public async Task QueueVersion_RequeueDuringIndexing_IsNotDeletedByStaleIndexerVersion()
    {
        var mail = await SaveRawAsync("versioned", "版本竞争测试正文", indexNow: false);
        var firstVersion = await _db.ScalarAsync($"SELECT QueueVersion FROM EmailSearchIndexQueue WHERE EmailId = '{mail.Id}'");

        await _db.Emails.SaveAsync(new[] { mail with { Subject = "versioned-changed" } });
        var secondVersion = await _db.ScalarAsync($"SELECT QueueVersion FROM EmailSearchIndexQueue WHERE EmailId = '{mail.Id}'");
        Assert.True(secondVersion > firstVersion);

        // 索引器只删除自己开始处理时的版本；这里直接用同一条件模拟“处理期间邮件又被更新”。
        await _db.ExecAsync($"DELETE FROM EmailSearchIndexQueue WHERE EmailId = '{mail.Id}' AND QueueVersion = {firstVersion}");
        Assert.Equal(1, await _db.ScalarAsync($"SELECT COUNT(*) FROM EmailSearchIndexQueue WHERE EmailId = '{mail.Id}'"));

        await new MailSearchIndexer(_db.Cs).ProcessPendingAsync();
        Assert.Equal(0, await _db.ScalarAsync($"SELECT COUNT(*) FROM EmailSearchIndexQueue WHERE EmailId = '{mail.Id}'"));
        Assert.Equal("versioned-changed", Assert.Single((await SearchAsync("版本竞争", indexNow: false)).Items).Subject);
    }

    [Fact]
    public async Task MissingRawFile_IndexesSnippetButStaysIncomplete_UntilBodyIsWrittenAgain()
    {
        var uid = ++_uid;
        var id = EmailIdentity.Build("a", "INBOX", uid);
        var path = _db.RawStore.GetMessagePath("a", "INBOX", uid);
        await _db.Emails.SaveAsync(new[]
        {
            new StoredEmail
            {
                Id = id,
                AccountId = "a",
                Mailbox = "INBOX",
                ImapUid = uid,
                Subject = "broken-body",
                SenderName = "Sender",
                SenderAddress = "sender@example.test",
                Date = new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero),
                Snippet = "缺失文件时的缓存摘要",
                BodyLocalPath = path,
                BodySize = 100,
                BodyState = MailDownloadState.Complete,
            },
        });

        // 目录存在、文件不存在，异常类型在各平台上稳定是 FileNotFoundException。
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var indexer = new MailSearchIndexer(_db.Cs);
        var first = await indexer.ProcessPendingAsync();
        Assert.Equal(1, first.Failed);
        Assert.Contains("FileNotFoundException", first.ErrorSummary);
        Assert.True(first.Remaining > 0);

        var snippetPage = await SearchAsync("缓存摘要", indexNow: false);
        Assert.Equal(id, Assert.Single(snippetPage.Items).Id);
        Assert.True(snippetPage.IsIndexBuilding);

        // 已记录错误的同一封不会在每次后台循环里重复解析；邮件行再次变化时才重新入队。
        var second = await indexer.ProcessPendingAsync();
        Assert.Equal(0, second.Indexed);
        Assert.Equal(1, second.Failed); // Failed 表示队列里仍失败的邮件数，因此后台下一轮仍能持续提示原因。
        Assert.True(second.Remaining > 0);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var raw = BuildRaw("broken-body", "修复后的完整正文包含仓库尾箱", "test@example.test", "", false);
        await File.WriteAllTextAsync(path, raw.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
        await _db.Emails.UpdateRawMessageAsync(id, path, new FileInfo(path).Length, "修复后的完整正文");
        var third = await indexer.ProcessPendingAsync();
        Assert.Equal(0, third.Remaining);
        Assert.Equal(id, Assert.Single((await SearchAsync("仓库尾箱", indexNow: false)).Items).Id);
    }

    [Fact]
    public async Task SearchContext_ComesFromHitLocation_AndHasUtf16Range()
    {
        var body = new string('前', 120) + "命中词仓库尾箱" + new string('后', 120);
        await SaveRawAsync("context", body);
        var item = Assert.Single((await SearchAsync("仓库尾箱")).Items);
        Assert.Contains("仓库尾箱", item.SearchContext);
        Assert.True(item.SearchContext.Length < body.Length);
        var h = Assert.Single(item.SearchHighlights);
        Assert.Equal("仓库尾箱", item.SearchContext.Substring(h.Start, h.Length));
    }

    private async Task<string[]> SubjectsAsync(string query) => (await SearchAsync(query)).Items.Select(x => x.Subject).ToArray();

    private async Task<MailSearchPage> SearchAsync(string text, bool indexNow = true)
    {
        Assert.True(MailSearchQuery.TryParse(text, out var query, out var error), error);
        if (indexNow) await new MailSearchIndexer(_db.Cs).ProcessPendingAsync();
        return await _db.Emails.SearchAsync(query!);
    }

    private async Task<StoredEmail> SaveRawAsync(
        string subject,
        string body,
        string account = "a",
        string mailbox = "INBOX",
        DateTimeOffset? date = null,
        string recipients = "test@example.test",
        string cc = "",
        bool attachment = false,
        bool indexNow = true,
        bool metadataHasAddresses = true)
    {
        var uid = ++_uid;
        var id = EmailIdentity.Build(account, mailbox, uid);
        var path = _db.RawStore.GetMessagePath(account, mailbox, uid);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var raw = BuildRaw(subject, body, recipients, cc, attachment);
        await File.WriteAllTextAsync(path, raw.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
        var mail = new StoredEmail
        {
            Id = id,
            AccountId = account,
            Mailbox = mailbox,
            ImapUid = uid,
            Subject = subject,
            SenderName = "Sender",
            SenderAddress = "sender@example.test",
            Recipients = metadataHasAddresses ? recipients : "",
            Cc = metadataHasAddresses ? cc : "",
            Date = date ?? new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero),
            Snippet = body.Length > 100 ? body[..100] : body,
            BodyLocalPath = path,
            BodySize = new FileInfo(path).Length,
            BodyState = MailDownloadState.Complete,
            PreviewState = PreviewState.Ready,
        };
        await _db.Emails.SaveAsync(new[] { mail });
        if (indexNow) await new MailSearchIndexer(_db.Cs).ProcessPendingAsync();
        return mail;
    }

    private static string BuildRaw(string subject, string body, string recipients, string cc, bool attachment)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("Sender <sender@example.test>"));
        message.To.Add(MailboxAddress.Parse(recipients));
        if (cc.Length > 0) message.Cc.Add(MailboxAddress.Parse(cc));
        message.Subject = subject;
        message.Date = new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero);
        if (!attachment)
        {
            message.Body = new TextPart("plain") { Text = body };
        }
        else
        {
            var builder = new BodyBuilder { TextBody = body };
            builder.Attachments.Add("季度报告.pdf", new byte[] { 65, 66, 67 });
            message.Body = builder.ToMessageBody();
        }
        using var output = new MemoryStream();
        message.WriteTo(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }
}
