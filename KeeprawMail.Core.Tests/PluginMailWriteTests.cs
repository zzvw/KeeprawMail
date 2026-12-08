using KeeprawMail.Core.Compose;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Plugins;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Tests.Fakes;
using KeeprawMail.Core.Tests.Sync;
using MimeKit;

namespace KeeprawMail.Core.Tests;

/// <summary>插件发送 / 修改删除权限和一次性确认测试；全部使用本机假 IMAP。</summary>
public class PluginMailWriteTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private readonly FakeImapServer _imap = new();

    public async Task InitializeAsync()
    {
        await _db.WithAccountsAsync("acc1", "acc2");
        _imap.Mailbox("INBOX");
        _imap.Mailbox("Drafts");
        _imap.Mailbox("Trash");
        _imap.Mailbox("Archive");
    }

    public Task DisposeAsync() { _db.Dispose(); return Task.CompletedTask; }

    [Fact]
    public void ConfirmationToken_IsOneTimeAndParameterBound()
    {
        var center = new PluginConfirmationCenter();
        Assert.Throws<InvalidOperationException>(() => center.Consume("missing", "p", "delete", "fp"));
        var token = center.Issue("p", "delete", "fp1");
        Assert.Throws<InvalidOperationException>(() => center.Consume(token, "p", "delete", "fp2"));
        var token2 = center.Issue("p", "delete", "fp1");
        center.Consume(token2, "p", "delete", "fp1");
        Assert.Throws<InvalidOperationException>(() => center.Consume(token2, "p", "delete", "fp1"));
    }

    [Fact]
    public async Task SendDraft_RequiresPermissionAndUserApproval_ThenQueuesAndDeletesServerDraft()
    {
        var principal = await CreatePrincipalAsync();
        var service = CreateWriteService();
        var draft = await CreateDraftAsync();
        var prompt = new RecordingPrompt(false);

        await Assert.ThrowsAsync<ExternalAccessException>(() => service.SendDraftAsync(ExternalPrincipalTypes.Plugin, principal, draft.Id, prompt));
        Assert.Equal(0, prompt.SendCalls);

        await GrantAsync(principal, ExternalCapabilities.MailSend, "acc1");
        var cancel = await Assert.ThrowsAsync<ExternalAccessException>(() => service.SendDraftAsync(ExternalPrincipalTypes.Plugin, principal, draft.Id, prompt));
        Assert.Contains("取消", cancel.Message);
        Assert.Equal(1, prompt.SendCalls);
        Assert.Equal(0, await _db.ScalarAsync("SELECT COUNT(*) FROM OutgoingMessages"));

        prompt.SendResult = true;
        var result = await service.SendDraftAsync(ExternalPrincipalTypes.Plugin, principal, draft.Id, prompt);

        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM OutgoingMessages WHERE Id='" + result.OutboxId + "'"));
        Assert.Null(await new ComposeDraftStore(_db.Cs).GetAsync(draft.Id));
        Assert.Empty(_imap.Mailbox("Drafts").Messages);
        Assert.Contains("to@example.test", prompt.LastSend!.To);
        Assert.Contains("正文第一行", prompt.LastSend.TextPreview);
    }


    [Fact]
    public async Task SendDraft_PermissionRevokedDuringConfirmation_DoesNotEnqueue()
    {
        var principal = await CreatePrincipalAsync();
        await GrantAsync(principal, ExternalCapabilities.MailSend, "acc1");
        var service = CreateWriteService();
        var draft = await CreateDraftAsync();
        var prompt = new RevokingSendPrompt(principal, _db.Cs);

        var ex = await Assert.ThrowsAsync<ExternalAccessException>(() => service.SendDraftAsync(ExternalPrincipalTypes.Plugin, principal, draft.Id, prompt));

        Assert.Equal("permission_denied", ex.Code);
        Assert.Equal(0, await _db.ScalarAsync("SELECT COUNT(*) FROM OutgoingMessages"));
        Assert.NotNull(await new ComposeDraftStore(_db.Cs).GetAsync(draft.Id));
    }

    [Fact]
    public async Task ModifyMarkRead_DoesNotNeedConfirmation_ButUsesDatabaseUidAndAccountScope()
    {
        var principal = await CreatePrincipalAsync();
        await GrantAsync(principal, ExternalCapabilities.MailModifyDelete, "acc1");
        var remote = _imap.Mailbox("INBOX").Add("未读邮件");
        var row = await SaveMailRowAsync("acc1", remote.Uid, "未读邮件");
        var service = CreateWriteService();
        var prompt = new RecordingPrompt(false);

        var result = await service.ModifyAsync(ExternalPrincipalTypes.Plugin, principal, "markRead", new[] { row.Id }, null, prompt);

        Assert.Equal(1, result.Succeeded);
        Assert.True(_imap.Mailbox("INBOX").Messages[remote.Uid].Seen);
        Assert.True((await _db.Emails.GetByIdAsync(row.Id))!.IsRead);
        Assert.Equal(0, prompt.DeleteCalls);
    }


    [Fact]
    public async Task Move_UsesEmailsRootWhenRelocatingLocalRawFile()
    {
        var principal = await CreatePrincipalAsync();
        await GrantAsync(principal, ExternalCapabilities.MailModifyDelete, "acc1");
        var remote = _imap.Mailbox("INBOX").Add("移动我");
        var rawStore = new RawMailStore(Path.Combine(_db.Root, "Emails"));
        var sourcePath = await rawStore.WriteMessageAsync("acc1", "INBOX", remote.Uid, System.Text.Encoding.UTF8.GetBytes("Subject: 移动我\r\n\r\n正文"));
        var row = await SaveMailRowAsync("acc1", remote.Uid, "移动我");
        await _db.ExecAsync($"UPDATE Emails SET BodyLocalPath='{sourcePath.Replace("'", "''")}', BodyState=1 WHERE Id='{row.Id}'");
        var service = CreateWriteService();

        var result = await service.ModifyAsync(ExternalPrincipalTypes.Plugin, principal, "move", new[] { row.Id }, "Archive", new RecordingPrompt(false));

        Assert.Equal(1, result.Succeeded);
        var moved = Assert.Single(_imap.Mailbox("Archive").Messages.Values, x => x.Subject == "移动我");
        var destinationPath = rawStore.GetMessagePath("acc1", "Archive", moved.Uid);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(destinationPath));
        Assert.Equal("Archive", Assert.Single(await _db.Emails.GetForAccountAsync("acc1"), x => x.Subject == "移动我").Mailbox);
    }

    [Fact]
    public async Task Delete_RequiresApproval_AndGuessingOtherAccountIdIsDeniedBeforeConfirmation()
    {
        var principal = await CreatePrincipalAsync();
        await GrantAsync(principal, ExternalCapabilities.MailModifyDelete, "acc1");
        var remote1 = _imap.Mailbox("INBOX").Add("账号一");
        var remote2 = _imap.Mailbox("INBOX").Add("账号二");
        var row1 = await SaveMailRowAsync("acc1", remote1.Uid, "账号一");
        var row2 = await SaveMailRowAsync("acc2", remote2.Uid, "账号二");
        var service = CreateWriteService();
        var prompt = new RecordingPrompt(true);
        var before = _imap.StoreOperations + _imap.MoveOperations + _imap.ExpungeOperations;

        await Assert.ThrowsAsync<ExternalAccessException>(() => service.ModifyAsync(
            ExternalPrincipalTypes.Plugin, principal, "delete", new[] { row1.Id, row2.Id }, null, prompt));
        Assert.Equal(0, prompt.DeleteCalls);
        Assert.Equal(before, _imap.StoreOperations + _imap.MoveOperations + _imap.ExpungeOperations);

        var result = await service.ModifyAsync(ExternalPrincipalTypes.Plugin, principal, "delete", new[] { row1.Id }, null, prompt);
        Assert.Equal(1, result.Succeeded);
        Assert.Equal(1, prompt.DeleteCalls);
        Assert.Equal("账号一", Assert.Single(prompt.LastDelete!.Subjects));
        Assert.DoesNotContain(_imap.Mailbox("INBOX").Messages, x => x.Value.Subject == "账号一");
        Assert.Single(_imap.Mailbox("Trash").Messages, x => x.Value.Subject == "账号一");
    }

    [Fact]
    public async Task Delete_CancelMeansNoServerOrLocalChange()
    {
        var principal = await CreatePrincipalAsync();
        await GrantAsync(principal, ExternalCapabilities.MailModifyDelete, "acc1");
        var remote = _imap.Mailbox("INBOX").Add("不要删");
        var row = await SaveMailRowAsync("acc1", remote.Uid, "不要删");
        var service = CreateWriteService();
        var prompt = new RecordingPrompt(false);

        var ex = await Assert.ThrowsAsync<ExternalAccessException>(() => service.ModifyAsync(ExternalPrincipalTypes.Plugin, principal, "delete", new[] { row.Id }, null, prompt));

        Assert.Contains("取消", ex.Message);
        Assert.True(_imap.Mailbox("INBOX").Messages.ContainsKey(remote.Uid));
        Assert.NotNull(await _db.Emails.GetByIdAsync(row.Id));
    }

    private async Task<string> CreatePrincipalAsync()
    {
        var permissions = new ExternalPermissionStore(_db.Cs);
        var principal = await permissions.CreatePrincipalAsync(ExternalPrincipalTypes.Plugin, "测试插件", id: "plugin-write-test");
        await permissions.SetEnabledAsync(ExternalPrincipalTypes.Plugin, principal.Id, true);
        return principal.Id;
    }

    private async Task GrantAsync(string principal, string capability, string account) =>
        await new ExternalPermissionStore(_db.Cs).SetGrantAsync(ExternalPrincipalTypes.Plugin, principal, capability, account, true);

    private ExternalMailWriteService CreateWriteService() =>
        new(_db.Cs, _db.Root, new ExternalPermissionStore(_db.Cs), (_, _) => Task.FromResult<KeeprawMail.Core.Imap.IImapMailSession>(_imap.CreateSession()));

    private async Task<ComposeDraftRecord> CreateDraftAsync()
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("自己", "acc1@example.test"));
        message.To.Add(new MailboxAddress("收件人", "to@example.test"));
        message.Subject = "插件发送的草稿";
        message.Body = new TextPart("plain") { Text = "正文第一行\n第二行" };
        var service = new ServerDraftService(new ComposeDraftStore(_db.Cs), _db.Root);
        return await service.SaveAsync(null, "acc1", message, _ => Task.FromResult<KeeprawMail.Core.Imap.IImapMailSession>(_imap.CreateSession()));
    }

    private async Task<StoredEmail> SaveMailRowAsync(string account, uint uid, string subject)
    {
        var row = new StoredEmail
        {
            Id = EmailIdentity.Build(account, "INBOX", uid),
            AccountId = account,
            Mailbox = "INBOX",
            ImapUid = uid,
            Subject = subject,
            SenderAddress = "sender@example.test",
            Date = DateTimeOffset.UtcNow,
        };
        await _db.Emails.SaveAsync(new[] { row });
        return row;
    }


    private sealed class RevokingSendPrompt(string principal, string connectionString) : IPluginConfirmationPrompt
    {
        public async Task<bool> ConfirmSendAsync(PluginSendConfirmation confirmation, CancellationToken ct)
        {
            await new ExternalPermissionStore(connectionString).SetGrantAsync(ExternalPrincipalTypes.Plugin, principal, ExternalCapabilities.MailSend, "acc1", false);
            return true;
        }

        public Task<bool> ConfirmDeleteAsync(PluginDeleteConfirmation confirmation, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class RecordingPrompt(bool result) : IPluginConfirmationPrompt
    {
        public bool SendResult = result;
        public bool DeleteResult = result;
        public int SendCalls;
        public int DeleteCalls;
        public PluginSendConfirmation? LastSend;
        public PluginDeleteConfirmation? LastDelete;

        public Task<bool> ConfirmSendAsync(PluginSendConfirmation confirmation, CancellationToken ct)
        {
            SendCalls++;
            LastSend = confirmation;
            return Task.FromResult(SendResult);
        }

        public Task<bool> ConfirmDeleteAsync(PluginDeleteConfirmation confirmation, CancellationToken ct)
        {
            DeleteCalls++;
            LastDelete = confirmation;
            return Task.FromResult(DeleteResult);
        }
    }
}
