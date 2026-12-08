using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Reading;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace KeeprawMail.Core.Storage;

/// <summary>
/// 从标准 .eml 文件夹重建邮件索引。重建只依赖目录中的账号名、文件夹名、UID 文件名和 RFC 822 内容；
/// 邮件正文与摘要恢复为本地解析结果。服务器 Flags 不在 .eml 中，重建后的已读 / 星标要等下一次服务器同步恢复。
/// 为了满足外键，缺失的账号会先创建占位行；服务器地址与凭据不属于索引，仍需用户在账号设置中补齐。
/// </summary>
public sealed class RawMailRebuilder
{
    private readonly string _connectionString;
    private readonly RawMailStore _store;

    public RawMailRebuilder(string connectionString, RawMailStore store)
    {
        _connectionString = connectionString;
        _store = store;
    }

    public async Task<int> RebuildAsync(CancellationToken ct = default)
    {
        var rows = new List<StoredEmail>();
        foreach (var file in _store.EnumerateMessages())
        {
            ct.ThrowIfCancellationRequested();
            var message = await MimeMessage.LoadAsync(file.Path, ct).ConfigureAwait(false);
            var content = LocalMailReader.Extract(message);
            var from = message.From.Mailboxes.FirstOrDefault();
            rows.Add(new StoredEmail
            {
                Id = EmailIdentity.Build(file.AccountId, file.Mailbox, file.Uid),
                AccountId = file.AccountId,
                Mailbox = file.Mailbox,
                ImapUid = file.Uid,
                Subject = message.Subject ?? "(No Subject)",
                SenderName = from?.Name ?? "",
                SenderAddress = from?.Address ?? "",
                Recipients = AddressListFormatter.Flatten(message.To),
                Cc = AddressListFormatter.Flatten(message.Cc),
                Date = message.Date,
                Snippet = content.Snippet,
                BodyLocalPath = file.Path,
                BodySize = file.Size,
                BodyState = MailDownloadState.Complete,
                PreviewState = string.IsNullOrEmpty(content.Snippet) ? PreviewState.NoText : PreviewState.Ready,
                IsLocal = file.Uid >= LocalMailTransferService.FirstLocalUid,
                HasAttachment = content.Attachments.Count > 0,
                MessageId = content.MessageId,
                InReplyTo = content.InReplyTo,
                References = content.References,
                LocalParseVersion = 1,
            });
        }

        using (var c = new SqliteConnection(_connectionString))
        {
            await c.OpenAsync(ct).ConfigureAwait(false);
            using var tx = c.BeginTransaction();
            foreach (var accountId in rows.Select(r => r.AccountId).Distinct(StringComparer.Ordinal))
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO Accounts (Id, Email) VALUES ($Id, '')";
                cmd.Parameters.AddWithValue("$Id", accountId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await new EmailStore(_connectionString).SaveAsync(rows, ct).ConfigureAwait(false);
        return rows.Count;
    }
}
