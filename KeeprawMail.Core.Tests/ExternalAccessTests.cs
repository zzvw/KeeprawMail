using System.Text;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Search;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using KeeprawMail.Core.Tests.Fakes;
using KeeprawMail.Core.Tests.Sync;
using MimeKit;

namespace KeeprawMail.Core.Tests;

/// <summary>插件 / MCP 共用权限层和受控邮件访问的真实 SQLite 测试。</summary>
public class ExternalAccessTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private uint _uid;

    public async Task InitializeAsync() => await _db.WithAccountsAsync("a", "b");
    public Task DisposeAsync() { _db.Dispose(); return Task.CompletedTask; }

    [Fact]
    public async Task SchemaV12_CreatesExternalPermissionTables_Idempotently()
    {
        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ExternalPrincipals'"));
        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ExternalPermissionGrants'"));
        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ExternalNetworkGrants'"));
        Assert.Equal(14, await _db.ScalarAsync("PRAGMA user_version"));

        await _db.Repo.EnsureSchemaAsync();
        Assert.Equal(14, await _db.ScalarAsync("PRAGMA user_version"));
    }

    [Fact]
    public async Task Principal_DefaultDisabled_AccountAndWildcardGrantsCanBeRevoked()
    {
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "Claude Desktop");
        Assert.False(p.Enabled);

        await store.SetEnabledAsync(p.Type, p.Id, true);
        Assert.False(await store.IsGrantedAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a"));

        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a", true);
        Assert.True(await store.IsGrantedAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a"));
        Assert.False(await store.IsGrantedAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "b"));

        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, null, true);
        Assert.True(await store.IsGrantedAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "b"));
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a", false);
        Assert.True(await store.IsGrantedAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a")); // wildcard 仍有效

        await store.SetEnabledAsync(p.Type, p.Id, false);
        Assert.False(await store.IsGrantedAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a"));
    }

    [Fact]
    public async Task AccountDeletion_RemovesAccountScopedExternalGrants_ButKeepsWildcard()
    {
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "Claude Desktop");
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailSearch, "a", true);
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailSearch, null, true);

        await _db.Repo.DeleteAsync("a");

        Assert.Equal(0, await _db.ScalarAsync($"SELECT COUNT(*) FROM ExternalPermissionGrants WHERE PrincipalId='{p.Id}' AND AccountId='a'"));
        Assert.Equal(1, await _db.ScalarAsync($"SELECT COUNT(*) FROM ExternalPermissionGrants WHERE PrincipalId='{p.Id}' AND AccountId IS NULL"));
    }

    [Fact]
    public async Task UnpermissionedCalls_AreDenied_BeforeAnyImapConnection()
    {
        var server = new FakeImapServer();
        server.Mailbox("Drafts");
        var imapCalls = 0;
        var service = Service(server, () => imapCalls++);
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "Cursor");
        await store.SetEnabledAsync(p.Type, p.Id, true);

        var list = await Assert.ThrowsAsync<ExternalAccessException>(() => service.ListAccountsAsync(p.Type, p.Id));
        Assert.Equal("permission_denied", list.Code);
        var read = await Assert.ThrowsAsync<ExternalAccessException>(() => service.ReadMessageAsync(p.Type, p.Id, "missing", "text"));
        Assert.Equal("not_found", read.Code); // 不存在时不泄露账号授权边界
        var draft = await Assert.ThrowsAsync<ExternalAccessException>(() => service.CreateDraftAsync(p.Type, p.Id, new ExternalDraftInput("a", "x@example.test", "", "", "", "正文")));
        Assert.Equal("permission_denied", draft.Code);
        Assert.Equal(0, imapCalls);
    }

    [Fact]
    public async Task DisabledProfile_IsDenied_EvenWhenGrantRowsExist()
    {
        await SaveRawAsync("a", "INBOX", "正文", "这封邮件有发票");
        var service = Service(null, static () => { });
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "Cursor");
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a", true);

        var ex = await Assert.ThrowsAsync<ExternalAccessException>(() => service.ListAccountsAsync(p.Type, p.Id));
        Assert.Equal("principal_disabled", ex.Code);
    }

    [Fact]
    public async Task AccountScopedListAndSearch_ReturnOnlyAuthorizedAccounts()
    {
        var wanted = await SaveRawAsync("a", "INBOX", "目标", "这里有电子发票");
        await SaveRawAsync("b", "INBOX", "目标", "这里有电子发票");
        await new MailSearchIndexer(_db.Cs).ProcessPendingAsync();

        var service = Service(null, static () => { });
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await EnabledPrincipal(store, "Cursor");
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailListRead, "a", true);
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailSearch, "a", true);

        Assert.Equal(new[] { "a" }, (await service.ListAccountsAsync(p.Type, p.Id)).Select(x => x.AccountId));
        Assert.Equal(new[] { wanted.Id }, (await service.ListMessagesAsync(p.Type, p.Id, null, null, 50, null)).Items.Select(x => x.Id));
        var searchItem = Assert.Single((await service.SearchMessagesAsync(p.Type, p.Id, "发票", null, null, 50, null)).Items);
        Assert.Equal(wanted.Id, searchItem.Id);
        Assert.Contains("body", searchItem.HitFields);

        var denied = await Assert.ThrowsAsync<ExternalAccessException>(() => service.SearchMessagesAsync(p.Type, p.Id, "发票", "b", null, 50, null));
        Assert.Equal("permission_denied", denied.Code);
    }

    [Fact]
    public async Task ReadMessage_UsesLocalFile_ConvertsHtml_DoesNotDownloadMissingBody()
    {
        var htmlMail = await SaveRawAsync("a", "INBOX", "HTML", "<p>你好 <b>世界</b></p>", html: true);
        var missing = await SaveRawAsync("a", "INBOX", "缺正文", "摘要", writeFile: false);
        var service = Service(null, static () => { });
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await EnabledPrincipal(store, "Cursor");
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a", true);

        var body = await service.ReadMessageAsync(p.Type, p.Id, htmlMail.Id, "text");
        Assert.False(body.IsHtml);
        Assert.Contains("你好", body.Body);
        Assert.Contains("世界", body.Body);
        Assert.DoesNotContain("<b>", body.Body);

        var ex = await Assert.ThrowsAsync<ExternalAccessException>(() => service.ReadMessageAsync(p.Type, p.Id, missing.Id, "text"));
        Assert.Equal("body_not_downloaded", ex.Code);
        Assert.Equal(nameof(MailDownloadState.Pending), ex.BodyState);
    }

    [Fact]
    public async Task ReadMessage_BodyPermissionIsCheckedAgainstRealMailAccount()
    {
        var mail = await SaveRawAsync("b", "INBOX", "秘密", "正文");
        var service = Service(null, static () => { });
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await EnabledPrincipal(store, "Cursor");
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailBodyRead, "a", true);

        var ex = await Assert.ThrowsAsync<ExternalAccessException>(() => service.ReadMessageAsync(p.Type, p.Id, mail.Id, "text"));
        Assert.Equal("permission_denied", ex.Code);
    }

    [Fact]
    public async Task CreateDraft_RequiresPermission_AndAppendsPlainTextServerDraft()
    {
        var server = new FakeImapServer();
        server.Mailbox("Drafts");
        var imapCalls = 0;
        var service = Service(server, () => imapCalls++);
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await EnabledPrincipal(store, "Cursor");

        var denied = await Assert.ThrowsAsync<ExternalAccessException>(() => service.CreateDraftAsync(p.Type, p.Id, Input("你好 <b>世界</b>")));
        Assert.Equal("permission_denied", denied.Code);
        Assert.Equal(0, imapCalls);
        Assert.Empty(server.Mailbox("Drafts").Messages);

        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailDraftCreate, "a", true);
        var result = await service.CreateDraftAsync(p.Type, p.Id, Input("你好 <b>世界</b>\n第二行"));
        Assert.Equal(1, imapCalls);
        var sent = Assert.Single(server.Mailbox("Drafts").Messages.Values);
        Assert.Equal(result.ServerUid, sent.Uid);
        Assert.Equal("主题", sent.Subject);
        using var rawStream = new MemoryStream(Encoding.UTF8.GetBytes(sent.Raw!));
        var stored = MimeMessage.Load(rawStream);
        var htmlBody = stored.HtmlBody ?? "";
        Assert.Contains("你好 &lt;b&gt;世界&lt;/b&gt;<br/>", htmlBody);
        Assert.Contains("第二行", htmlBody);
    }

    private static ExternalDraftInput Input(string body) => new("a", "to@example.test", "", "", "主题", body);

    private ExternalMailAccessService Service(FakeImapServer? server, Action beforeImapCall)
    {
        return new ExternalMailAccessService(_db.Cs, Path.Combine(_db.Root, "data"), new ExternalPermissionStore(_db.Cs), (_, _) =>
        {
            beforeImapCall();
            if (server == null) throw new InvalidOperationException("这个测试不应联网。");
            return Task.FromResult<Core.Imap.IImapMailSession>(server.CreateSession());
        });
    }

    private static async Task<Core.ExternalAccess.ExternalPrincipal> EnabledPrincipal(ExternalPermissionStore store, string name)
    {
        var p = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, name);
        await store.SetEnabledAsync(p.Type, p.Id, true);
        return p with { Enabled = true };
    }

    private async Task<StoredEmail> SaveRawAsync(string account, string mailbox, string subject, string body, bool html = false, bool writeFile = true)
    {
        var uid = ++_uid;
        var id = EmailIdentity.Build(account, mailbox, uid);
        var path = _db.RawStore.GetMessagePath(account, mailbox, uid);
        if (writeFile)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var raw = BuildRaw(subject, body, html);
            await File.WriteAllTextAsync(path, raw.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
        }
        var mail = new StoredEmail
        {
            Id = id,
            AccountId = account,
            Mailbox = mailbox,
            ImapUid = uid,
            Subject = subject,
            SenderName = "Sender",
            SenderAddress = "sender@example.test",
            Recipients = "to@example.test",
            Date = new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero).AddMinutes(uid),
            Snippet = body.Length > 100 ? body[..100] : body,
            BodyLocalPath = path,
            BodySize = writeFile ? new FileInfo(path).Length : 0,
            BodyState = writeFile ? MailDownloadState.Complete : MailDownloadState.Pending,
        };
        await _db.Emails.SaveAsync(new[] { mail });
        return mail;
    }

    private static string BuildRaw(string subject, string body, bool html)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("Sender <sender@example.test>"));
        message.To.Add(MailboxAddress.Parse("to@example.test"));
        message.Subject = subject;
        message.Date = new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero);
        message.Body = html ? new TextPart("html") { Text = body } : new TextPart("plain") { Text = body };
        using var output = new MemoryStream();
        message.WriteTo(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }
}
