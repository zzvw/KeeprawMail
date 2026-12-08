using System.Globalization;
using KeeprawMail.Core.Auth;
using KeeprawMail.Core.Formatting;
using KeeprawMail.Core.Layout;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace KeeprawMail.Core.Tests.Layout;

/// <summary>邮件列表的筛选（未读 / 星标 / 有附件）、日期分组标题、发件人头像。</summary>
public class MailListTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "krm-list-" + Guid.NewGuid().ToString("N"));

    public MailListTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Cs => $"Data Source={Path.Combine(_root, "keepraw.db")};Pooling=False";

    private sealed class NoRefresh : ITokenRefresher
    {
        public Task<TokenRefreshResult> RefreshAsync(string refreshToken, ProxyEndpoint proxy, CancellationToken ct) => throw new NotSupportedException();
    }

    private async Task<EmailStore> SeedAsync()
    {
        var repo = new AccountRepository(Cs, new AccountSecretsService(new InMemoryCredentialStore(), new NoRefresh()));
        await repo.EnsureSchemaAsync();
        await repo.SaveAsync(new AccountRecord { Id = "a", Email = "a@example.test", Password = "x" });
        var now = DateTimeOffset.UtcNow;
        var store = new EmailStore(Cs);
        await store.SaveAsync(new[]
        {
            new StoredEmail { Id = "a|INBOX|1", AccountId = "a", Mailbox = "INBOX", Date = now.AddMinutes(-1), IsRead = false },
            new StoredEmail { Id = "a|INBOX|2", AccountId = "a", Mailbox = "INBOX", Date = now.AddMinutes(-2), IsRead = true, IsStarred = true },
            new StoredEmail { Id = "a|INBOX|3", AccountId = "a", Mailbox = "INBOX", Date = now.AddMinutes(-3), IsRead = true, HasAttachment = true },
            new StoredEmail { Id = "a|INBOX|4", AccountId = "a", Mailbox = "INBOX", Date = now.AddMinutes(-4), IsRead = false, IsStarred = true, HasAttachment = true },
            new StoredEmail { Id = "a|Sent|1", AccountId = "a", Mailbox = "Sent", Date = now, IsRead = false, IsStarred = true, HasAttachment = true },
        });
        return store;
    }

    [Theory]
    [InlineData(MailListFilter.All, "1,2,3,4")]
    [InlineData(MailListFilter.Unread, "1,4")]
    [InlineData(MailListFilter.Starred, "2,4")]
    [InlineData(MailListFilter.HasAttachment, "3,4")]
    public async Task Filter_NarrowsWithinScope_AndTotalMatches(MailListFilter filter, string expectedUids)
    {
        var store = await SeedAsync();

        var page = await store.GetPageAsync(MailListScope.AllInboxes, 100, 0, default, filter);

        Assert.Equal(expectedUids, string.Join(',', page.Items.Select(e => e.Id.Split('|')[2])));
        Assert.Equal(page.Items.Count, page.Total);
    }

    [Fact]
    public async Task Filter_AppliesToSingleFolderScope_AndPaging()
    {
        var store = await SeedAsync();

        var sent = await store.GetPageAsync(new MailListScope("a", "Sent"), 100, 0, default, MailListFilter.Starred);
        var secondPage = await store.GetPageAsync(MailListScope.AllInboxes, 1, 1, default, MailListFilter.Unread);

        Assert.Equal("a|Sent|1", Assert.Single(sent.Items).Id);
        Assert.Equal("a|INBOX|4", Assert.Single(secondPage.Items).Id);
        Assert.Equal(2, secondPage.Total);
    }

    [Fact]
    public void GroupTitle_UsesLocalCalendarDay()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("t+8", TimeSpan.FromHours(8), "t+8", "t+8");
        // 本地时间 2026-12-08 00:30
        var f = new MailDateFormatter(zone, new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero)), CultureInfo.InvariantCulture);

        Assert.Equal("今天", f.FormatGroup(new DateTimeOffset(2026, 12, 7, 16, 10, 0, TimeSpan.Zero)));   // 本地 12-08 00:10
        Assert.Equal("昨天", f.FormatGroup(new DateTimeOffset(2026, 12, 7, 15, 50, 0, TimeSpan.Zero)));   // 本地 12-07 23:50
        Assert.Equal("过去 7 天", f.FormatGroup(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero)));
        Assert.Equal("12月", f.FormatGroup(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero)));
        Assert.Equal("3月", f.FormatGroup(new DateTimeOffset(2026, 3, 9, 3, 0, 0, TimeSpan.Zero)));
        Assert.Equal("2025年", f.FormatGroup(new DateTimeOffset(2025, 12, 30, 3, 0, 0, TimeSpan.Zero)));
        Assert.Equal("今天", f.FormatGroup(new DateTimeOffset(2026, 12, 9, 3, 0, 0, TimeSpan.Zero)));     // 发件方时钟偏快
        Assert.Equal(string.Empty, f.FormatGroup(DateTimeOffset.MinValue));
    }

    [Theory]
    [InlineData("张三", "zs@example.test", "张")]
    [InlineData("\"alice\"", "x@example.test", "A")]
    [InlineData("", "bob@example.test", "B")]
    [InlineData("<>", "", "?")]
    [InlineData(null, null, "?")]
    public void AvatarInitial(string? name, string? address, string expected) =>
        Assert.Equal(expected, SenderAvatar.Initial(name, address));

    [Fact]
    public void AvatarColor_StablePerAddress_AndInRange()
    {
        Assert.Equal(SenderAvatar.ColorIndex("A", "Bob@Example.test"), SenderAvatar.ColorIndex("B", " bob@example.test "));
        Assert.Equal(SenderAvatar.ColorIndex("Carol", ""), SenderAvatar.ColorIndex("carol", null));
        var seen = Enumerable.Range(0, 200).Select(i => SenderAvatar.ColorIndex(null, $"user{i}@example.test")).ToList();
        Assert.All(seen, i => Assert.InRange(i, 0, SenderAvatar.ColorCount - 1));
        Assert.True(seen.Distinct().Count() > 1);
    }
}
