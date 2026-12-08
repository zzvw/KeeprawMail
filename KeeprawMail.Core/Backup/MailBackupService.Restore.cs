using KeeprawMail.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Backup;

public sealed partial class MailBackupService
{
    /// <summary>把邮件行和同步游标写回目标库。重复导入是 UPSERT；FTS 仍由原表触发器维护。</summary>
    private async Task UpsertEmailsAndSyncStatesAsync(string sourceDbPath, IReadOnlyList<StoredEmail> emails, IReadOnlyDictionary<string, string> writtenFiles, CancellationToken ct)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        try
        {
            if (emails.Count > 0)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO Emails (Id, Subject, SenderName, SenderAddress, Date, Snippet, BodyLocalPath, IsRead, Mailbox, AccountId, IsStarred, ImapUid,
                        PreviewState, PreviewAttempts, PreviewNextRetryAt, PreviewAlgo, PreviewDiag, BodySize, BodyState, BodyError, Recipients, Cc, IsLocal, HasAttachment, MessageId, InReplyTo, ReferencesText, LocalParseVersion)
                    VALUES ($Id, $Subject, $SenderName, $SenderAddress, $Date, $Snippet, $BodyLocalPath, $IsRead, $Mailbox, $AccountId, $IsStarred, $ImapUid,
                        $PreviewState, $PreviewAttempts, $PreviewNextRetryAt, $PreviewAlgo, $PreviewDiag, $BodySize, $BodyState, $BodyError, $Recipients, $Cc, $IsLocal, $HasAttachment, $MessageId, $InReplyTo, $ReferenceIds, $LocalParseVersion)
                    ON CONFLICT(Id) DO UPDATE SET
                        Subject=excluded.Subject, SenderName=excluded.SenderName, SenderAddress=excluded.SenderAddress, Date=excluded.Date,
                        Snippet=excluded.Snippet, BodyLocalPath=excluded.BodyLocalPath, IsRead=excluded.IsRead, Mailbox=excluded.Mailbox,
                        AccountId=excluded.AccountId, IsStarred=excluded.IsStarred, ImapUid=excluded.ImapUid,
                        PreviewState=excluded.PreviewState, PreviewAttempts=excluded.PreviewAttempts, PreviewNextRetryAt=excluded.PreviewNextRetryAt,
                        PreviewAlgo=excluded.PreviewAlgo, PreviewDiag=excluded.PreviewDiag, BodySize=excluded.BodySize,
                        BodyState=excluded.BodyState, BodyError=excluded.BodyError, Recipients=excluded.Recipients, Cc=excluded.Cc, IsLocal=excluded.IsLocal,
                        HasAttachment=excluded.HasAttachment, MessageId=excluded.MessageId, InReplyTo=excluded.InReplyTo, ReferencesText=excluded.ReferencesText, LocalParseVersion=excluded.LocalParseVersion";
                var p = new Dictionary<string, SqliteParameter>(StringComparer.Ordinal);
                foreach (var name in new[] { "$Id", "$Subject", "$SenderName", "$SenderAddress", "$Date", "$Snippet", "$BodyLocalPath", "$IsRead", "$Mailbox", "$AccountId", "$IsStarred", "$ImapUid", "$PreviewState", "$PreviewAttempts", "$PreviewNextRetryAt", "$PreviewAlgo", "$PreviewDiag", "$BodySize", "$BodyState", "$BodyError", "$Recipients", "$Cc", "$IsLocal", "$HasAttachment", "$MessageId", "$InReplyTo", "$ReferenceIds", "$LocalParseVersion" })
                    p[name] = AddParameter(cmd, name);

                foreach (var e in emails)
                {
                    var path = "";
                    var bodySize = e.BodySize;
                    var bodyState = e.BodyState;
                    string? bodyError = string.IsNullOrEmpty(e.BodyError) ? null : e.BodyError;
                    if (e.ImapUid is uint uid && uid != 0 && writtenFiles.TryGetValue(ZipRelativeFor(e.AccountId, e.Mailbox, uid), out var target))
                    {
                        path = target;
                        bodySize = new FileInfo(target).Length;
                        bodyState = MailDownloadState.Complete;
                        bodyError = null;
                    }
                    else if (bodyState == MailDownloadState.Complete)
                    {
                        bodyState = MailDownloadState.Pending;
                    }

                    p["$Id"].Value = e.Id;
                    p["$Subject"].Value = e.Subject;
                    p["$SenderName"].Value = e.SenderName;
                    p["$SenderAddress"].Value = e.SenderAddress;
                    p["$Date"].Value = e.Date.ToString("o");
                    p["$Snippet"].Value = e.Snippet;
                    p["$BodyLocalPath"].Value = path;
                    p["$IsRead"].Value = e.IsRead ? 1 : 0;
                    p["$Mailbox"].Value = e.Mailbox;
                    p["$AccountId"].Value = e.AccountId;
                    p["$IsStarred"].Value = e.IsStarred ? 1 : 0;
                    p["$ImapUid"].Value = e.ImapUid.HasValue ? (long)e.ImapUid.Value : DBNull.Value;
                    p["$PreviewState"].Value = (long)e.PreviewState;
                    p["$PreviewAttempts"].Value = e.PreviewAttempts;
                    p["$PreviewNextRetryAt"].Value = e.PreviewNextRetryAt ?? (object)DBNull.Value;
                    p["$PreviewAlgo"].Value = e.PreviewAlgo;
                    p["$PreviewDiag"].Value = e.PreviewDiag ?? (object)DBNull.Value;
                    p["$BodySize"].Value = bodySize;
                    p["$BodyState"].Value = (long)bodyState;
                    p["$BodyError"].Value = bodyError ?? (object)DBNull.Value;
                    p["$Recipients"].Value = e.Recipients;
                    p["$Cc"].Value = e.Cc;
                    p["$IsLocal"].Value = e.IsLocal ? 1 : 0;
                    p["$HasAttachment"].Value = e.HasAttachment ? 1 : 0;
                    p["$MessageId"].Value = e.MessageId;
                    p["$InReplyTo"].Value = e.InReplyTo;
                    p["$ReferenceIds"].Value = e.References;
                    p["$LocalParseVersion"].Value = e.LocalParseVersion;
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            foreach (var state in await ReadSyncStatesAsync(sourceDbPath, ct).ConfigureAwait(false))
                await MailboxSyncStateStore.WriteAsync(c, tx, state, ct).ConfigureAwait(false);
            using (var backfill = c.CreateCommand())
            {
                backfill.Transaction = tx;
                backfill.CommandText = EmailStore.BackfillMailboxesFromEmailsSql;
                await backfill.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static SqliteParameter AddParameter(SqliteCommand cmd, string name)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        cmd.Parameters.Add(parameter);
        return parameter;
    }

    private static async Task<List<MailboxSyncState>> ReadSyncStatesAsync(string dbPath, CancellationToken ct)
    {
        var list = new List<MailboxSyncState>();
        using var c = OpenReadOnly(dbPath);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var exists = c.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MailboxSyncState'";
        if (Convert.ToInt32(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false)) == 0) return list;
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT AccountId, MailboxName, UidValidity, LastProcessedUid, HighestModSeq, LastSuccessfulSyncAt, LastFullReconcileAt FROM MailboxSyncState";
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new MailboxSyncState
            {
                AccountId = r.GetString(0),
                MailboxName = r.GetString(1),
                UidValidity = (uint)r.GetInt64(2),
                LastProcessedUid = (uint)r.GetInt64(3),
                HighestModSeq = r.IsDBNull(4) || !ulong.TryParse(r.GetString(4), out var modseq) ? null : modseq,
                LastSuccessfulSyncAt = r.IsDBNull(5) || !DateTimeOffset.TryParse(r.GetString(5), out var success) ? null : success,
                LastFullReconcileAt = r.IsDBNull(6) || !DateTimeOffset.TryParse(r.GetString(6), out var reconcile) ? null : reconcile,
            });
        }
        return list;
    }
}
