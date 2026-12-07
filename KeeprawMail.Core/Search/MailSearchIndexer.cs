using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Reading;
using KeeprawMail.Core.Storage;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace KeeprawMail.Core.Search;

public sealed record MailSearchIndexProgress(int Indexed, int Remaining, int Failed, string ErrorSummary = "")
{
    public bool Active => Remaining > 0;
}

/// <summary>
/// 后台完整正文索引器。每次从队列取一小批邮件：已有本地 .eml 时解析完整正文与附件名，
/// 尚未下载时先索引主题、地址与摘要；.eml 落地后 Emails 触发器会再次把它放入队列。
/// </summary>
public sealed class MailSearchIndexer
{
    private readonly string _connectionString;
    private const int BatchSize = 50;

    public MailSearchIndexer(string connectionString) => _connectionString = connectionString;

    public event EventHandler<MailSearchIndexProgress>? ProgressChanged;

    /// <summary>处理当前队列，返回本次索引数量、队列剩余、当前仍失败的数量。调用方可在后台循环或等待它完成。</summary>
    public async Task<MailSearchIndexProgress> ProcessPendingAsync(CancellationToken ct = default)
    {
        var indexed = 0;
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await LoadBatchAsync(c, ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                var empty = await CreateProgressAsync(c, indexed, ct).ConfigureAwait(false);
                ProgressChanged?.Invoke(this, empty);
                return empty;
            }

            var progressed = false;
            foreach (var item in batch)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var complete = await IndexOneAsync(c, item, ct).ConfigureAwait(false);
                    progressed |= complete;
                    indexed++;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or MimeKit.ParseException)
                {
                    await MarkErrorAsync(c, item.Id, item.QueueVersion, ex.GetType().Name, ct).ConfigureAwait(false);
                }
            }

            var progress = await CreateProgressAsync(c, indexed, ct).ConfigureAwait(false);
            var remaining = progress.Remaining;
            ProgressChanged?.Invoke(this, progress);
            if (remaining == 0) return progress;

            // 解析失败的行保留在队列里，界面持续提示“索引建立中，结果可能不全”；但不能让它们造成同一次进程内死循环。
            if (!progressed) return progress;
        }
    }


    private static async Task<MailSearchIndexProgress> CreateProgressAsync(SqliteConnection c, int indexed, CancellationToken ct)
    {
        var remaining = await PendingCountAsync(c, ct).ConfigureAwait(false);
        var failed = 0;
        using (var count = c.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM EmailSearchIndexQueue WHERE LastError IS NOT NULL";
            failed = System.Convert.ToInt32(await count.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT LastError, COUNT(*) FROM EmailSearchIndexQueue WHERE LastError IS NOT NULL GROUP BY LastError ORDER BY COUNT(*) DESC, LastError LIMIT 3";
        var parts = new List<string>();
        using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                parts.Add(r.GetString(0) + "×" + r.GetInt64(1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return new MailSearchIndexProgress(indexed, remaining, failed, string.Join("，", parts));
    }

    private sealed record QueueItem(
        string Id, long QueueVersion, string Subject, string SenderName, string SenderAddress, string Recipients, string Cc,
        string Snippet, string BodyLocalPath, long BodySize, MailDownloadState BodyState);

    private static async Task<List<QueueItem>> LoadBatchAsync(SqliteConnection c, CancellationToken ct)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT e.Id, q.QueueVersion, IFNULL(e.Subject,''), IFNULL(e.SenderName,''), IFNULL(e.SenderAddress,''), IFNULL(e.Recipients,''), IFNULL(e.Cc,''),
                   IFNULL(e.Snippet,''), IFNULL(e.BodyLocalPath,''), IFNULL(e.BodySize,0), IFNULL(e.BodyState,0)
            FROM EmailSearchIndexQueue q JOIN Emails e ON e.Id = q.EmailId
            WHERE q.LastError IS NULL
            ORDER BY q.QueuedAt, q.EmailId LIMIT $Limit";
        cmd.Parameters.AddWithValue("$Limit", BatchSize);
        var list = new List<QueueItem>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new QueueItem(
                r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
                r.GetString(7), r.GetString(8), r.GetInt64(9), (MailDownloadState)r.GetInt64(10)));
        }
        return list;
    }

    private static async Task<bool> IndexOneAsync(SqliteConnection c, QueueItem item, CancellationToken ct)
    {
        var recipients = item.Recipients;
        var cc = item.Cc;
        var bodyText = "";
        var attachmentNames = "";
        var hasAttachment = false;
        var bodyKey = "";

        string? bodyErrorType = null;
        if (item.BodyState == MailDownloadState.Complete && item.BodyLocalPath.Length > 0)
        {
            try
            {
                var message = await MimeMessage.LoadAsync(item.BodyLocalPath, ct).ConfigureAwait(false);
                var content = LocalMailReader.Extract(message);
                bodyText = SnippetBuilder.ToPlainText(content.Body, content.IsHtml);
                attachmentNames = string.Join('\n', content.Attachments.Select(a => a.FileName));
                hasAttachment = content.Attachments.Count > 0;
                if (recipients.Length == 0) recipients = AddressListFormatter.Flatten(message.To);
                if (cc.Length == 0) cc = AddressListFormatter.Flatten(message.Cc);
                bodyKey = item.BodyLocalPath + "\u001f" + item.BodySize.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or MimeKit.ParseException)
            {
                // 文件缺失或损坏时仍让主题、地址与已有摘要可搜；队列保留并显示“结果可能不全”。
                bodyErrorType = ex.GetType().Name;
                bodyText = item.Snippet;
            }
        }
        else
        {
            // 完整正文还没下载时先让元数据与摘要可搜；正文落地后触发器会重新入队，同一路径不会重复联网。
            bodyText = item.Snippet;
        }

        // 只存内容哈希，不把完整正文再复制一份到 MetadataKey；否则 5 KiB 正文会在正文原文、索引文本之外又占一份数据库空间。
        var metadataSource = string.Join('\u001f', item.Subject, item.SenderName, item.SenderAddress, recipients, cc, bodyText, attachmentNames);
        var metadataKey = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(metadataSource)));
        string? existingKey = null;
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT MetadataKey || char(30) || BodyKey FROM EmailSearchDocuments WHERE EmailId = $Id";
            q.Parameters.AddWithValue("$Id", item.Id);
            existingKey = await q.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }
        var key = metadataKey + "\u001e" + bodyKey;
        using var tx = c.BeginTransaction();
        if (existingKey != key)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO EmailSearchDocuments (
                    EmailId, SubjectIndex, SenderIndex, RecipientIndex, CcIndex, BodyIndex, AttachmentIndex,
                    BodyText, AttachmentNames, RecipientText, CcText, HasAttachment, MetadataKey, BodyKey, IndexedAt)
                VALUES ($Id, $Subject, $Sender, $Recipients, $Cc, $Body, $Attachments,
                    $RawBody, $RawAttachments, $RawRecipients, $RawCc, $HasAttachment, $MetadataKey, $BodyKey, datetime('now'))
                ON CONFLICT(EmailId) DO UPDATE SET
                    SubjectIndex = excluded.SubjectIndex, SenderIndex = excluded.SenderIndex,
                    RecipientIndex = excluded.RecipientIndex, CcIndex = excluded.CcIndex,
                    BodyIndex = excluded.BodyIndex, AttachmentIndex = excluded.AttachmentIndex,
                    BodyText = excluded.BodyText, AttachmentNames = excluded.AttachmentNames,
                    RecipientText = excluded.RecipientText, CcText = excluded.CcText,
                    HasAttachment = excluded.HasAttachment, MetadataKey = excluded.MetadataKey,
                    BodyKey = excluded.BodyKey, IndexedAt = excluded.IndexedAt";
            cmd.Parameters.AddWithValue("$Id", item.Id);
            cmd.Parameters.AddWithValue("$Subject", SearchTextNormalizer.ToIndexText(item.Subject));
            cmd.Parameters.AddWithValue("$Sender", SearchTextNormalizer.ToIndexText(item.SenderName + " " + item.SenderAddress));
            cmd.Parameters.AddWithValue("$Recipients", SearchTextNormalizer.ToIndexText(recipients));
            cmd.Parameters.AddWithValue("$Cc", SearchTextNormalizer.ToIndexText(cc));
            cmd.Parameters.AddWithValue("$Body", SearchTextNormalizer.ToIndexText(bodyText));
            cmd.Parameters.AddWithValue("$Attachments", SearchTextNormalizer.ToIndexText(attachmentNames));
            cmd.Parameters.AddWithValue("$RawBody", bodyText);
            cmd.Parameters.AddWithValue("$RawAttachments", attachmentNames);
            cmd.Parameters.AddWithValue("$RawRecipients", recipients);
            cmd.Parameters.AddWithValue("$RawCc", cc);
            cmd.Parameters.AddWithValue("$HasAttachment", hasAttachment ? 1 : 0);
            cmd.Parameters.AddWithValue("$MetadataKey", metadataKey);
            cmd.Parameters.AddWithValue("$BodyKey", bodyKey);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        using (var finish = c.CreateCommand())
        {
            finish.Transaction = tx;
            if (bodyErrorType == null)
            {
                finish.CommandText = "DELETE FROM EmailSearchIndexQueue WHERE EmailId = $Id AND QueueVersion = $QueueVersion";
            }
            else
            {
                finish.CommandText = "UPDATE EmailSearchIndexQueue SET LastError = $E WHERE EmailId = $Id AND QueueVersion = $QueueVersion";
                finish.Parameters.AddWithValue("$E", "邮件文件无法解析（" + bodyErrorType + "）");
            }
            finish.Parameters.AddWithValue("$Id", item.Id);
            finish.Parameters.AddWithValue("$QueueVersion", item.QueueVersion);
            await finish.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return bodyErrorType == null;
    }

    private static async Task MarkErrorAsync(SqliteConnection c, string emailId, long queueVersion, string errorType, CancellationToken ct)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE EmailSearchIndexQueue SET LastError = $E WHERE EmailId = $Id AND QueueVersion = $QueueVersion";
        cmd.Parameters.AddWithValue("$E", "邮件文件无法解析（" + errorType + "）");
        cmd.Parameters.AddWithValue("$Id", emailId);
        cmd.Parameters.AddWithValue("$QueueVersion", queueVersion);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> PendingCountAsync(SqliteConnection c, CancellationToken ct) =>
        await EmailStore.GetSearchIndexPendingCountAsync(c, ct).ConfigureAwait(false);
}
