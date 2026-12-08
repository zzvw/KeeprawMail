using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Sending;
using KeeprawMail.Core.Tests.Fakes;
using KeeprawMail.Core.Tests.Sync;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace KeeprawMail.Core.Tests;

public class OutboxTests
{
    [Fact]
    public async Task Enqueue_PersistsAcrossServiceRestart_AndInterruptedSendingRecovers()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var root = Path.Combine(db.Root, "data");
        var service = new OutboxService(new OutboxStore(db.Cs), root);
        var message = SimpleMessage("重启恢复");
        var item = await service.EnqueueAsync("acc", message);

        Assert.True(File.Exists(item.MimePath));
        var restarted = new OutboxService(new OutboxStore(db.Cs), root);
        var queued = await restarted.ListAsync("acc");
        Assert.Single(queued);
        Assert.Equal("重启恢复", queued[0].Subject);

        await new OutboxStore(db.Cs).MarkSendingAsync(item.Id);
        Assert.Equal(1, await restarted.RecoverInterruptedAsync());
        Assert.Equal(OutboxState.Pending, (await restarted.ListAsync("acc"))[0].State);
    }

    [Fact]
    public async Task SmtpFailure_KeepsMessageAndRetrySendsToSentFolder()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer();
        server.Mailbox("Sent");
        var sender = new FlakySender(failuresBeforeSuccess: 1);
        var service = new OutboxService(new OutboxStore(db.Cs), Path.Combine(db.Root, "data"));
        await service.EnqueueAsync("acc", SimpleMessage("第一次失败"));

        var first = await Process(service, server, sender);
        Assert.Equal(0, first.Sent);
        Assert.Equal(1, first.Failed);
        var retained = Assert.Single(await service.ListAsync("acc"));
        Assert.Equal(OutboxState.Failed, retained.State);
        Assert.Contains("injected smtp failure", retained.Error);

        await service.RetryAsync(retained.Id);
        var second = await Process(service, server, sender);
        Assert.Equal(1, second.Sent);
        Assert.Empty(await service.ListAsync("acc"));
        var sent = Assert.Single(server.Mailbox("Sent").Messages.Values);
        Assert.Equal("第一次失败", sent.Subject);
        Assert.True(sent.Seen);
    }

    [Fact]
    public async Task AppendFailureAfterSmtpSuccess_RetryOnlyAppendsAndDoesNotResend()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer();
        server.Mailbox("Sent");
        var sender = new FlakySender(failuresBeforeSuccess: 0);
        var service = new OutboxService(new OutboxStore(db.Cs), Path.Combine(db.Root, "data"));
        await service.EnqueueAsync("acc", SimpleMessage("只补已发送副本"));

        server.AppendFailure = () => new IOException("append refused");
        var first = await Process(service, server, sender);
        Assert.Equal(1, first.Failed);
        Assert.Equal(1, sender.SentCount);
        var retained = Assert.Single(await service.ListAsync("acc"));
        Assert.True(retained.SmtpDone);

        server.AppendFailure = null;
        await service.RetryAsync(retained.Id);
        var second = await Process(service, server, sender);
        Assert.Equal(1, second.Sent);
        Assert.Equal(1, sender.SentCount);
        Assert.Single(server.Mailbox("Sent").Messages.Values);
    }

    [Fact]
    public async Task ServerSavesSentCopy_SkipsImapAppend()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer();
        var sender = new FlakySender(0);
        var service = new OutboxService(new OutboxStore(db.Cs), Path.Combine(db.Root, "data"));
        await service.EnqueueAsync("acc", SimpleMessage("Gmail 自动保存"));

        var result = await Process(service, server, sender, serverSavesSentCopy: true);
        Assert.Equal(1, result.Sent);
        Assert.Equal(0, server.MailboxLists);
    }


    [Fact]
    public async Task SentFolderWithoutSpecialUse_UsesCommonNameFallback()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer { InferRoles = false };
        server.Mailbox("Sent Items");
        var sender = new FlakySender(0);
        var service = new OutboxService(new OutboxStore(db.Cs), Path.Combine(db.Root, "data"));
        await service.EnqueueAsync("acc", SimpleMessage("无特殊标记已发送"));

        var result = await Process(service, server, sender);

        Assert.Equal(1, result.Sent);
        Assert.Single(server.Mailbox("Sent Items").Messages.Values);
    }

    [Fact]
    public async Task ComposedMessage_SmtpEndToEnd_ThroughTlsMailServer()
    {
        using var pki = new TestPki();
        using var cert = pki.IssueServer(["localhost"]);
        await using var server = new TlsMailServer(MailProtocol.Smtp, TlsMode.Implicit, cert, "token-1");
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var service = new OutboxService(new OutboxStore(db.Cs), Path.Combine(db.Root, "data"));
        var composed = KeeprawMail.Core.Compose.MailComposer.Build(new KeeprawMail.Core.Compose.ComposeRequest(
            "me@example.test", "张三", null, "李四 <li@example.test>", "", "", "端到端 中文主题",
            "<p>正文中文</p>", new[] { new KeeprawMail.Core.Compose.ComposeAttachment("附件.txt", "text/plain", System.Text.Encoding.UTF8.GetBytes("附件内容")) },
            null, KeeprawMail.Core.Compose.ComposeKind.New));
        await service.EnqueueAsync("acc", composed);

        var result = await service.ProcessAsync("acc",
            async ct =>
            {
                var smtp = new SmtpClient { Timeout = 15000, LocalDomain = "client.test" };
                NetworkClientFactory.ConfigureMailClient(smtp, ProxyEndpoint.Direct,
                    new TlsValidationOptions { CustomRoots = pki.Roots, RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck });
                await smtp.ConnectAsync("localhost", server.Port, SecureSocketOptions.SslOnConnect, ct);
                var oauth2 = new MailKit.Security.SaslMechanismOAuth2("me@example.test", "token-1");
                await smtp.AuthenticateAsync(oauth2, ct);
                return new SmtpSender(smtp);
            },
            _ => throw new NotSupportedException(),
            serverSavesSentCopy: true);

        Assert.Equal(1, result.Sent);
        Assert.Equal(1, server.MessagesReceived);
        var raw = Assert.Single(server.MessageTexts);
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw));
        var received = await MimeMessage.LoadAsync(input);
        Assert.Equal("端到端 中文主题", received.Subject);
        Assert.Equal("张三", received.From.Mailboxes.First().Name);
        Assert.Equal("li@example.test", received.To.Mailboxes.First().Address);
        Assert.Contains(received.BodyParts, p => p.ContentDisposition?.FileName == "附件.txt");
    }

    [Fact]
    public async Task ExitWhileHandingToSmtp_IsNotResentAutomatically_UserCanResend()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer();
        server.Mailbox("Sent");
        var store = new OutboxStore(db.Cs);
        var service = new OutboxService(store, Path.Combine(db.Root, "data"));
        var item = await service.EnqueueAsync("acc", SimpleMessage("中途退出"));

        // 模拟：邮件已交给 SMTP 服务器，程序在记下“已发出”之前退出。
        var crashing = new CrashingSender(store, item.Id);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Process(service, server, crashing));
        Assert.Equal(OutboxState.SmtpInFlight, crashing.StateSeenWhileSending);

        Assert.Equal(1, await service.RecoverInterruptedAsync());
        var recovered = Assert.Single(await service.ListAsync("acc"));
        Assert.Equal(OutboxState.Unconfirmed, recovered.State);
        Assert.Equal(OutboxService.UnconfirmedMessage, recovered.Error);
        Assert.Equal("发件箱：1 封未完成，1 封需要你确认是否已发出", OutboxService.DescribeStatus(await service.ListAsync("acc")));

        // 重启后自动处理不会重发。
        var sender = new FlakySender(0);
        var result = await Process(service, server, sender);
        Assert.Equal(0, sender.SentCount);
        Assert.Equal(new OutboxProcessResult(0, 0, 1), result);

        // 用户选择重新发送后才发。
        await service.RetryAsync(item.Id);
        result = await Process(service, server, sender);
        Assert.Equal(1, sender.SentCount);
        Assert.Equal(new OutboxProcessResult(1, 0, 0), result);
        Assert.Single(server.Mailbox("Sent").Messages);
    }

    [Fact]
    public async Task UnconfirmedMessage_ConfirmedAsSent_OnlySavesSentCopy()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var server = new FakeImapServer();
        server.Mailbox("Sent");
        var store = new OutboxStore(db.Cs);
        var service = new OutboxService(store, Path.Combine(db.Root, "data"));
        var item = await service.EnqueueAsync("acc", SimpleMessage("已发出"));
        await store.MarkSmtpInFlightAsync(item.Id);
        await service.RecoverInterruptedAsync();

        await service.ConfirmSentAsync(item.Id);
        var sender = new FlakySender(0);
        var result = await Process(service, server, sender);

        Assert.Equal(0, sender.SentCount);
        Assert.Equal(new OutboxProcessResult(1, 0, 0), result);
        Assert.Single(server.Mailbox("Sent").Messages);
        Assert.False(File.Exists(item.MimePath));
    }

    [Fact]
    public async Task ExitBeforeHandingToSmtp_GoesBackToPending()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acc");
        var store = new OutboxStore(db.Cs);
        var service = new OutboxService(store, Path.Combine(db.Root, "data"));
        var item = await service.EnqueueAsync("acc", SimpleMessage("还没开始发"));
        await store.MarkSendingAsync(item.Id);

        Assert.Equal(1, await service.RecoverInterruptedAsync());
        Assert.Equal(OutboxState.Pending, Assert.Single(await service.ListAsync("acc")).State);
        Assert.Equal("发件箱：1 封待发送", OutboxService.DescribeStatus(await service.ListAsync("acc")));
    }

    private sealed class CrashingSender(OutboxStore store, string id) : IMimeMailSender
    {
        public OutboxState StateSeenWhileSending { get; private set; }
        public async Task SendAsync(MimeMessage message, CancellationToken ct)
        {
            StateSeenWhileSending = (await store.GetAsync(id, ct))!.State;
            throw new OperationCanceledException("simulated process exit");
        }
    }

    private static MimeMessage SimpleMessage(string subject)
    {
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse("me@example.test"));
        m.To.Add(MailboxAddress.Parse("to@example.test"));
        m.Subject = subject;
        m.Body = new TextPart("plain") { Text = "hello" };
        return m;
    }

    private static Task<OutboxProcessResult> Process(OutboxService service, FakeImapServer server, IMimeMailSender sender, bool serverSavesSentCopy = false) =>
        service.ProcessAsync("acc", _ => Task.FromResult(sender), _ => Task.FromResult<Core.Imap.IImapMailSession>(server.CreateSession()), serverSavesSentCopy);

    private sealed class FlakySender(int failuresBeforeSuccess) : IMimeMailSender
    {
        private int _failures = failuresBeforeSuccess;
        public int SentCount { get; private set; }
        public Task SendAsync(MimeMessage message, CancellationToken ct)
        {
            if (_failures-- > 0) throw new IOException("injected smtp failure");
            SentCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class SmtpSender(SmtpClient client) : IMimeMailSender
    {
        public async Task SendAsync(MimeMessage message, CancellationToken ct)
        {
            await client.SendAsync(message, ct);
            await client.DisconnectAsync(true, ct);
        }
    }
}
