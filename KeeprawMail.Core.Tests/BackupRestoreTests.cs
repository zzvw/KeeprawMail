using System.IO.Compression;
using System.Text;
using KeeprawMail.Core.Backup;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Tests.Fakes;
using KeeprawMail.Core.Tests.Sync;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Tests;

public sealed class BackupRestoreTests
{
    private const string AccountId = "acct-backup";

    [Fact]
    public async Task ExportImport_RoundTrip_PreservesCountContentAndFlags()
    {
        using var source = await new SyncTestDb().WithAccountsAsync(AccountId);
        var backupAccount = Assert.Single(await source.Repo.GetAllAsync());
        backupAccount.DisplayName = "张三";
        backupAccount.Signature = "祝好\n张三";
        await source.Repo.SaveAsync(backupAccount);
        var rawBytes = new[] { RawMessage(11, "发票 123", read: true), RawMessage(12, "Starred notice", read: false) };
        var rows = new List<StoredEmail>();
        for (var i = 0; i < rawBytes.Length; i++)
        {
            var uid = (uint)(11 + i);
            var path = await source.RawStore.WriteMessageAsync(AccountId, "INBOX", uid, rawBytes[i]);
            rows.Add(new StoredEmail
            {
                Id = EmailIdentity.Build(AccountId, "INBOX", uid),
                AccountId = AccountId,
                Mailbox = "INBOX",
                ImapUid = uid,
                Subject = i == 0 ? "发票 123" : "Starred notice",
                SenderName = " sender ",
                SenderAddress = "sender@example.test",
                Date = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
                Snippet = i == 0 ? "正文里的中文内容" : "plain body",
                BodyLocalPath = path,
                BodySize = rawBytes[i].Length,
                BodyState = MailDownloadState.Complete,
                PreviewState = PreviewState.Ready,
                IsRead = i == 0,
                IsStarred = i == 1,
                HasAttachment = i == 0,
                MessageId = $"m{uid}@example.test",
                InReplyTo = i == 1 ? "m11@example.test" : "",
                References = i == 1 ? "root@example.test m11@example.test" : "",
                LocalParseVersion = i == 0 ? 1 : 0,
            });
        }
        await source.Emails.SaveAsync(rows);
        await source.ExecAsync("CREATE TABLE IF NOT EXISTS AppSettings (SettingKey TEXT PRIMARY KEY, SettingValue TEXT)");
        await source.ExecAsync("INSERT INTO AppSettings VALUES ('AppTheme', 'Dark')");
        await new MailboxSyncStateStore(source.Cs).SaveAsync(new MailboxSyncState { AccountId = AccountId, MailboxName = "INBOX", UidValidity = 777, LastProcessedUid = 12, HighestModSeq = 991, LastSuccessfulSyncAt = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero) });

        var zip = Path.Combine(source.Root, "backup.zip");
        var export = await new MailBackupService(source.Cs, source.RawStore).ExportAsync(zip);
        Assert.Equal(2, export.EmailFiles);
        Assert.False(export.CredentialsIncluded);

        using var target = new SyncTestDb();
        await target.Repo.EnsureSchemaAsync();
        var import = await new MailBackupService(target.Cs, target.RawStore, target.RepoSecrets()).ImportAsync(zip);

        Assert.Equal(1, import.Accounts);
        Assert.Equal(2, import.Emails);
        Assert.Equal(0, import.CredentialsRestored);
        Assert.Single(import.AccountsMissingCredentials);

        var restored = (await target.Emails.GetForAccountAsync(AccountId)).OrderBy(e => e.ImapUid).ToList();
        Assert.Equal(2, restored.Count);
        Assert.Equal(rows.Select(r => r.Subject), restored.Select(r => r.Subject));
        Assert.Equal(rows.Select(r => r.IsRead), restored.Select(r => r.IsRead));
        Assert.Equal(rows.Select(r => r.IsStarred), restored.Select(r => r.IsStarred));
        Assert.Equal(rows.Select(r => r.HasAttachment), restored.Select(r => r.HasAttachment));
        Assert.Equal(rows.Select(r => r.MessageId), restored.Select(r => r.MessageId));
        Assert.Equal(rows.Select(r => r.InReplyTo), restored.Select(r => r.InReplyTo));
        Assert.Equal(rows.Select(r => r.References), restored.Select(r => r.References));
        Assert.Equal(rows.Select(r => r.LocalParseVersion), restored.Select(r => r.LocalParseVersion));
        for (var i = 0; i < 2; i++)
        {
            Assert.True(File.Exists(restored[i].BodyLocalPath));
            Assert.Equal(rawBytes[i], await File.ReadAllBytesAsync(restored[i].BodyLocalPath));
        }
        using var c = new SqliteConnection(target.Cs);
        await c.OpenAsync();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT SettingValue FROM AppSettings WHERE SettingKey='AppTheme'";
        Assert.Equal("Dark", await cmd.ExecuteScalarAsync());
        var restoredAccount = Assert.Single(await target.Repo.GetAllAsync());
        Assert.Equal("张三", restoredAccount.DisplayName);
        Assert.Equal("祝好\n张三", restoredAccount.Signature);
        var state = await new MailboxSyncStateStore(target.Cs).GetAsync(AccountId, "INBOX");
        Assert.NotNull(state);
        Assert.Equal((uint)777, state!.UidValidity);
        Assert.Equal((uint)12, state.LastProcessedUid);
        Assert.Equal((ulong)991, state.HighestModSeq);
        Assert.Equal(new[] { "INBOX" }, (await target.Emails.GetMailboxesAsync(AccountId)).Select(m => m.Name));

        var second = await new MailBackupService(target.Cs, target.RawStore, target.RepoSecrets()).ImportAsync(zip);
        Assert.Equal(2, second.Emails);
        Assert.Equal(2, (await target.Emails.GetForAccountAsync(AccountId)).Count);
    }

    [Fact]
    public async Task EncryptedCredentials_WrongPassword_FailsBeforeImportingAnything()
    {
        using var source = await new SyncTestDb().WithAccountsAsync(AccountId);
        var bytes = RawMessage(21, "secret mail", read: true);
        var path = await source.RawStore.WriteMessageAsync(AccountId, "INBOX", 21, bytes);
        await source.Emails.SaveAsync(new[]
        {
            new StoredEmail
            {
                Id = EmailIdentity.Build(AccountId, "INBOX", 21), AccountId = AccountId, Mailbox = "INBOX", ImapUid = 21,
                Subject = "secret mail", Date = DateTimeOffset.UnixEpoch, BodyLocalPath = path, BodySize = bytes.Length,
                BodyState = MailDownloadState.Complete, PreviewState = PreviewState.NoText,
            }
        });
        var secrets = source.RepoSecrets();
        await secrets.Store.SetAsync(CredentialKeys.GlobalProxyAuth, new Core.Networking.ProxyCredentials("global-user", "global-pass").Serialize());
        await secrets.Store.SetAsync(CredentialKeys.AccountProxyAuth(AccountId), new Core.Networking.ProxyCredentials("account-user", "account-pass").Serialize());
        var zip = Path.Combine(source.Root, "with-credentials.zip");
        await new MailBackupService(source.Cs, source.RawStore, secrets).ExportAsync(zip, "correct horse");

        using var target = new SyncTestDb();
        await target.Repo.EnsureSchemaAsync();
        var service = new MailBackupService(target.Cs, target.RawStore, target.RepoSecrets());
        var ex = await Assert.ThrowsAsync<BackupRestoreException>(() => service.ImportAsync(zip, "wrong password"));
        Assert.Contains("备份密码不正确", ex.Message);
        Assert.Equal(0, await target.ScalarAsync("SELECT COUNT(*) FROM Emails"));
        Assert.Equal(0, await target.ScalarAsync("SELECT COUNT(*) FROM Accounts"));

        var ok = await service.ImportAsync(zip, "correct horse");
        Assert.Equal(3, ok.CredentialsRestored);
        Assert.Empty(ok.AccountsMissingCredentials);
        Assert.True(target.Credentials.Data.ContainsKey(CredentialKeys.Password(AccountId)));
        Assert.Equal("global-pass", Core.Networking.ProxyCredentials.Deserialize(target.Credentials.Data[CredentialKeys.GlobalProxyAuth]).Password);
        Assert.Equal("account-pass", Core.Networking.ProxyCredentials.Deserialize(target.Credentials.Data[CredentialKeys.AccountProxyAuth(AccountId)]).Password);
    }

    [Fact]
    public async Task Export_WithoutCredentials_DoesNotWriteCredentialEntryOrPlainPassword()
    {
        using var source = await new SyncTestDb().WithAccountsAsync(AccountId);
        const string plaintext = "UNITTEST_SECRET_8f29c7adbc3942d0b998";
        await source.ExecAsync($"UPDATE Accounts SET Password = '{plaintext}' WHERE Id = '{AccountId}'");
        var zip = Path.Combine(source.Root, "plain.zip");
        await new MailBackupService(source.Cs, source.RawStore, source.RepoSecrets()).ExportAsync(zip);
        using var archive = ZipFile.OpenRead(zip);
        Assert.Null(archive.GetEntry(MailBackupService.CredentialsEntryName));
        var db = archive.GetEntry(MailBackupService.DatabaseEntryName);
        Assert.NotNull(db);
        await using var stream = db!.Open();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        Assert.True(memory.ToArray().AsSpan().IndexOf(Encoding.UTF8.GetBytes(plaintext)) < 0);
    }

    private static byte[] RawMessage(int uid, string subject, bool read)
    {
        var text = "From: Sender <sender@example.test>\r\n" +
                   "To: me@example.test\r\n" +
                   $"Subject: {subject}\r\n" +
                   "Date: Fri, 02 Jan 2026 03:04:05 +0000\r\n" +
                   "Content-Type: text/plain; charset=utf-8\r\n" +
                   "\r\n" +
                   (read ? "正文里的中文内容" : "plain body") + "\r\n";
        return Encoding.UTF8.GetBytes(text);
    }
}

internal static class SyncTestDbBackupExtensions
{
    public static Core.Storage.AccountSecretsService RepoSecrets(this SyncTestDb db) =>
        new(db.Credentials, new NeverRefresh());
}

internal sealed class NeverRefresh : Core.Auth.ITokenRefresher
{
    public Task<Core.Auth.TokenRefreshResult> RefreshAsync(string refreshToken, Core.Networking.ProxyEndpoint proxy, CancellationToken ct) => throw new NotSupportedException();
}
