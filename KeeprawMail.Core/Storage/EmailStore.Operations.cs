using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Storage;

/// <summary>一封已经在服务器上移动成功的邮件的本地落库信息。</summary>
public sealed record LocalEmailMove(StoredEmail Source, string DestinationMailbox, uint DestinationUid, string DestinationBodyPath)
{
    public string DestinationId => EmailIdentity.Build(Source.AccountId, DestinationMailbox, DestinationUid);
}

public sealed partial class EmailStore
{
    /// <summary>
    /// 服务器 Flags 已经成功改变后，在同一事务中更新本地已读 / 星标。
    /// 搜索索引不包含 Flags，因此不需要重建搜索文档；删除与移动仍会经触发器维护索引。
    /// </summary>
    public async Task<int> ApplyOperationFlagsAsync(IReadOnlyList<string> emailIds, bool? isRead, bool? isStarred, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        try
        {
            var changed = 0;
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"UPDATE Emails SET
                IsRead = CASE WHEN $Read IS NULL THEN IsRead ELSE $Read END,
                IsStarred = CASE WHEN $Star IS NULL THEN IsStarred ELSE $Star END
                WHERE Id = $Id";
            var pId = cmd.Parameters.Add("$Id", SqliteType.Text);
            var pRead = cmd.Parameters.Add("$Read", SqliteType.Integer);
            var pStar = cmd.Parameters.Add("$Star", SqliteType.Integer);
            pRead.Value = isRead.HasValue ? (isRead.Value ? 1 : 0) : DBNull.Value;
            pStar.Value = isStarred.HasValue ? (isStarred.Value ? 1 : 0) : DBNull.Value;
            foreach (var id in emailIds)
            {
                pId.Value = id;
                changed += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return changed;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>服务器永久删除成功后，在同一事务中删除本地邮件行；触发器同事务删除搜索文档。返回事务提交后要删除的 .eml 路径。</summary>
    public async Task<IReadOnlyList<string>> DeleteMessagesAfterServerSuccessAsync(IReadOnlyList<string> emailIds, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        try
        {
            var paths = new List<string>();
            using (var q = c.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT BodyLocalPath FROM Emails WHERE Id = $Id AND IFNULL(BodyLocalPath, '') <> ''";
                var p = q.Parameters.Add("$Id", SqliteType.Text);
                foreach (var id in emailIds)
                {
                    p.Value = id;
                    if (await q.ExecuteScalarAsync(ct).ConfigureAwait(false) is string path && path.Length > 0) paths.Add(path);
                }
            }
            using (var d = c.CreateCommand())
            {
                d.Transaction = tx;
                d.CommandText = "DELETE FROM Emails WHERE Id = $Id";
                var p = d.Parameters.Add("$Id", SqliteType.Text);
                foreach (var id in emailIds)
                {
                    p.Value = id;
                    await d.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return paths;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 服务器移动成功后，在同一事务中删除源行并写入目标行；触发器同事务删除旧搜索文档并把目标邮件放入重建队列。
    /// 目标文件夹已有同一封邮件（例如 Gmail 的 All Mail）时不重复建行，而是按本地完整程度保留最有用的正文索引。
    /// </summary>
    public async Task MoveMessagesAfterServerSuccessAsync(IReadOnlyList<LocalEmailMove> moves, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        try
        {
            foreach (var move in moves)
            {
                var target = await ReadOneAsync(c, tx, move.DestinationId, ct).ConfigureAwait(false);
                var source = move.Source;
                var targetComplete = target is { BodyState: MailDownloadState.Complete } && target.BodyLocalPath.Length > 0;
                var bodyPath = targetComplete
                    ? target!.BodyLocalPath
                    : source.BodyState == MailDownloadState.Complete
                        ? move.DestinationBodyPath
                        : source.BodyLocalPath;
                var bodyState = targetComplete ? target!.BodyState : source.BodyState;
                var bodySize = targetComplete ? target!.BodySize : source.BodySize;
                var bodyError = targetComplete ? target!.BodyError : source.BodyError;
                var snippet = targetComplete && !string.IsNullOrEmpty(target!.Snippet) ? target.Snippet : source.Snippet;
                var previewState = targetComplete && !string.IsNullOrEmpty(target!.Snippet) ? target.PreviewState : source.PreviewState;

                using var ins = c.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = $@"
                    INSERT INTO Emails ({Columns})
                    VALUES ($Id, $Subject, $SenderName, $SenderAddress, $Date, $Snippet, $BodyLocalPath, $IsRead, $Mailbox, $AccountId, $IsStarred, $ImapUid, $PreviewState, $BodySize, $BodyState, $BodyError, $Recipients, $Cc, $IsLocal, $HasAttachment, $MessageId, $InReplyTo, $ReferenceIds, $LocalParseVersion)
                    ON CONFLICT(Id) DO UPDATE SET
                        Subject = excluded.Subject, SenderName = excluded.SenderName, SenderAddress = excluded.SenderAddress,
                        Date = excluded.Date, Snippet = excluded.Snippet, BodyLocalPath = excluded.BodyLocalPath,
                        IsRead = excluded.IsRead, Mailbox = excluded.Mailbox, AccountId = excluded.AccountId,
                        IsStarred = excluded.IsStarred, ImapUid = excluded.ImapUid, PreviewState = excluded.PreviewState,
                        BodySize = excluded.BodySize, BodyState = excluded.BodyState, BodyError = excluded.BodyError,
                        Recipients = excluded.Recipients, Cc = excluded.Cc, IsLocal = excluded.IsLocal,
                        HasAttachment = excluded.HasAttachment, MessageId = excluded.MessageId,
                        InReplyTo = excluded.InReplyTo, ReferencesText = excluded.ReferencesText,
                        LocalParseVersion = excluded.LocalParseVersion";
                ins.Parameters.AddWithValue("$Id", move.DestinationId);
                ins.Parameters.AddWithValue("$Subject", source.Subject ?? "");
                ins.Parameters.AddWithValue("$SenderName", source.SenderName ?? "");
                ins.Parameters.AddWithValue("$SenderAddress", source.SenderAddress ?? "");
                ins.Parameters.AddWithValue("$Date", source.Date.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
                ins.Parameters.AddWithValue("$Snippet", snippet ?? "");
                ins.Parameters.AddWithValue("$BodyLocalPath", bodyPath ?? "");
                ins.Parameters.AddWithValue("$IsRead", source.IsRead ? 1 : 0);
                ins.Parameters.AddWithValue("$Mailbox", move.DestinationMailbox);
                ins.Parameters.AddWithValue("$AccountId", source.AccountId);
                ins.Parameters.AddWithValue("$IsStarred", source.IsStarred ? 1 : 0);
                ins.Parameters.AddWithValue("$ImapUid", (long)move.DestinationUid);
                ins.Parameters.AddWithValue("$PreviewState", (long)previewState);
                ins.Parameters.AddWithValue("$BodySize", bodySize);
                ins.Parameters.AddWithValue("$BodyState", (long)bodyState);
                ins.Parameters.AddWithValue("$BodyError", string.IsNullOrEmpty(bodyError) ? DBNull.Value : bodyError);
                ins.Parameters.AddWithValue("$Recipients", source.Recipients ?? "");
                ins.Parameters.AddWithValue("$Cc", source.Cc ?? "");
                ins.Parameters.AddWithValue("$IsLocal", source.IsLocal ? 1 : 0);
                ins.Parameters.AddWithValue("$HasAttachment", source.HasAttachment ? 1 : 0);
                ins.Parameters.AddWithValue("$MessageId", source.MessageId ?? "");
                ins.Parameters.AddWithValue("$InReplyTo", source.InReplyTo ?? "");
                ins.Parameters.AddWithValue("$ReferenceIds", source.References ?? "");
                ins.Parameters.AddWithValue("$LocalParseVersion", source.LocalParseVersion);
                await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                // 搜索文档不改变正文内容，只把所属邮件 ID 从源行迁移到目标行；这样移动完成后立刻可搜，
                // 不用等后台索引队列。目标行已有完整邮件索引时保留更完整的文档；否则用源文档替换目标副本。
                var targetHasDocument = await SearchDocumentExistsAsync(c, tx, move.DestinationId, ct).ConfigureAwait(false);
                var sourceHasDocument = await SearchDocumentExistsAsync(c, tx, source.Id, ct).ConfigureAwait(false);
                var moveSourceDocument = sourceHasDocument && !(targetComplete && targetHasDocument);
                if (moveSourceDocument)
                {
                    using var search = c.CreateCommand();
                    search.Transaction = tx;
                    search.CommandText = "DELETE FROM EmailSearchDocuments WHERE EmailId = $Target; UPDATE EmailSearchDocuments SET EmailId = $Target WHERE EmailId = $Source";
                    search.Parameters.AddWithValue("$Target", move.DestinationId);
                    search.Parameters.AddWithValue("$Source", source.Id);
                    await search.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var del = c.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM Emails WHERE Id = $Id";
                    del.Parameters.AddWithValue("$Id", source.Id);
                    await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<bool> SearchDocumentExistsAsync(SqliteConnection c, SqliteTransaction tx, string id, CancellationToken ct)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM EmailSearchDocuments WHERE EmailId = $Id";
        cmd.Parameters.AddWithValue("$Id", id);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0;
    }

    private static async Task<StoredEmail?> ReadOneAsync(SqliteConnection c, SqliteTransaction tx, string id, CancellationToken ct)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {Columns} FROM Emails WHERE Id = $Id";
        cmd.Parameters.AddWithValue("$Id", id);
        var rows = await ReadAsync(cmd, ct).ConfigureAwait(false);
        return rows.FirstOrDefault();
    }
}
