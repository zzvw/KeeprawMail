using KeeprawMail.Core.Imap;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Storage;

/// <summary>数据库中保存的一个可选中的邮件文件夹。</summary>
public sealed record StoredMailbox(string AccountId, string Name, RemoteMailboxRole Role, bool Selectable);

/// <summary>一次服务器文件夹列表核对的结果。</summary>
public sealed record MailboxCatalogSyncResult(int Added, int Updated, IReadOnlyList<string> Removed, IReadOnlyList<string> RemovedBodyPaths);

public sealed partial class EmailStore
{
    internal const string BackfillMailboxesFromEmailsSql = @"INSERT OR IGNORE INTO Mailboxes(AccountId, Name, Role, Selectable)
        SELECT AccountId, Mailbox,
            CASE
                WHEN Mailbox = 'INBOX' COLLATE NOCASE THEN 1
                WHEN Mailbox IN ('Trash','Deleted Items','Deleted Messages','[Gmail]/Trash') THEN 2
                WHEN Mailbox IN ('Archive','[Gmail]/All Mail','All Mail') THEN 3
                WHEN Mailbox IN ('Sent','Sent Items','Sent Messages','[Gmail]/Sent Mail') THEN 4
                WHEN Mailbox IN ('Drafts','[Gmail]/Drafts') THEN 5
                WHEN Mailbox IN ('Junk','Spam','Junk Email','[Gmail]/Spam') THEN 6
                ELSE 0 END,
            1
        FROM Emails WHERE IFNULL(Mailbox,'') <> '' GROUP BY AccountId, Mailbox";

    /// <summary>读取某账号已保存的文件夹；INBOX 永远排在最前，其余按名称排序。</summary>
    public async Task<List<StoredMailbox>> GetMailboxesAsync(string accountId, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT AccountId, Name, Role, Selectable FROM Mailboxes
            WHERE AccountId = $A
            ORDER BY CASE WHEN Name = 'INBOX' COLLATE NOCASE THEN 0 ELSE 1 END, Name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$A", accountId);
        var rows = new List<StoredMailbox>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(new StoredMailbox(r.GetString(0), r.GetString(1), (RemoteMailboxRole)r.GetInt64(2), r.GetInt64(3) != 0));
        return rows;
    }

    /// <summary>读取所有账号的文件夹。</summary>
    public async Task<List<StoredMailbox>> GetAllMailboxesAsync(CancellationToken ct = default)
    {
        using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT AccountId, Name, Role, Selectable FROM Mailboxes
            ORDER BY AccountId, CASE WHEN Name = 'INBOX' COLLATE NOCASE THEN 0 ELSE 1 END, Name COLLATE NOCASE";
        var rows = new List<StoredMailbox>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(new StoredMailbox(r.GetString(0), r.GetString(1), (RemoteMailboxRole)r.GetInt64(2), r.GetInt64(3) != 0));
        return rows;
    }

    /// <summary>
    /// 服务器文件夹列表成功后核对本地目录。新增 / 改名后出现的新文件夹只插入目录；
    /// 消失的文件夹删除其服务器邮件与同步状态。IsLocal 的导入邮件不属于服务器，不会被删除；
    /// 如果文件夹里只剩这些本地邮件，文件夹条目也保留给本地导入使用。
    /// </summary>
    public async Task<MailboxCatalogSyncResult> SyncMailboxCatalogAsync(string accountId, IReadOnlyList<RemoteMailboxInfo> remote, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        try
        {
            var existing = new Dictionary<string, RemoteMailboxRole>(StringComparer.Ordinal);
            using (var q = c.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT Name, Role FROM Mailboxes WHERE AccountId = $A";
                q.Parameters.AddWithValue("$A", accountId);
                using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false)) existing[r.GetString(0)] = (RemoteMailboxRole)r.GetInt64(1);
            }

            var added = 0;
            var updated = 0;
            var remoteNames = new HashSet<string>(StringComparer.Ordinal);
            using (var upsert = c.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = @"INSERT INTO Mailboxes(AccountId, Name, Role, Selectable) VALUES($A, $N, $R, 1)
                    ON CONFLICT(AccountId, Name) DO UPDATE SET Role = excluded.Role, Selectable = 1";
                var pa = upsert.Parameters.Add("$A", SqliteType.Text);
                var pn = upsert.Parameters.Add("$N", SqliteType.Text);
                var pr = upsert.Parameters.Add("$R", SqliteType.Integer);
                pa.Value = accountId;
                foreach (var folder in remote)
                {
                    if (!remoteNames.Add(folder.Name)) continue;
                    pn.Value = folder.Name;
                    pr.Value = (long)folder.Role;
                    await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    if (!existing.ContainsKey(folder.Name)) added++;
                    else if (existing[folder.Name] != folder.Role) updated++;
                }
            }

            var removed = new List<string>();
            var bodyPaths = new List<string>();
            foreach (var name in existing.Keys.Where(n => !remoteNames.Contains(n)).OrderBy(n => n, StringComparer.Ordinal))
            {
                using (var q = c.CreateCommand())
                {
                    q.Transaction = tx;
                    q.CommandText = "SELECT BodyLocalPath FROM Emails WHERE AccountId = $A AND Mailbox = $M AND IFNULL(IsLocal,0)=0 AND IFNULL(BodyLocalPath,'') <> ''";
                    q.Parameters.AddWithValue("$A", accountId);
                    q.Parameters.AddWithValue("$M", name);
                    using var r = await q.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false)) bodyPaths.Add(r.GetString(0));
                }
                using (var d = c.CreateCommand())
                {
                    d.Transaction = tx;
                    d.CommandText = "DELETE FROM Emails WHERE AccountId = $A AND Mailbox = $M AND IFNULL(IsLocal,0)=0";
                    d.Parameters.AddWithValue("$A", accountId);
                    d.Parameters.AddWithValue("$M", name);
                    await d.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                await MailboxSyncStateStore.DeleteAsync(c, tx, accountId, name, ct).ConfigureAwait(false);

                long localRemaining;
                using (var count = c.CreateCommand())
                {
                    count.Transaction = tx;
                    count.CommandText = "SELECT COUNT(*) FROM Emails WHERE AccountId = $A AND Mailbox = $M";
                    count.Parameters.AddWithValue("$A", accountId);
                    count.Parameters.AddWithValue("$M", name);
                    localRemaining = Convert.ToInt64(await count.ExecuteScalarAsync(ct).ConfigureAwait(false));
                }
                if (localRemaining == 0)
                {
                    using var del = c.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM Mailboxes WHERE AccountId = $A AND Name = $M";
                    del.Parameters.AddWithValue("$A", accountId);
                    del.Parameters.AddWithValue("$M", name);
                    await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    removed.Add(name);
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new MailboxCatalogSyncResult(added, updated, removed, bodyPaths);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>返回每个账号 / 文件夹的未读数；键是 AccountId + "\n" + Mailbox。</summary>
    public async Task<Dictionary<string, int>> GetUnreadCountsAsync(CancellationToken ct = default)
    {
        using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT AccountId, Mailbox, COUNT(*) FROM Emails WHERE IsRead = 0 GROUP BY AccountId, Mailbox";
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            result[r.GetString(0) + "\n" + r.GetString(1)] = Convert.ToInt32(r.GetInt64(2));
        return result;
    }
}
