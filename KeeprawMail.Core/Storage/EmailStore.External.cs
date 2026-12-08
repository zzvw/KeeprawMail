using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Storage;

public sealed partial class EmailStore
{
    /// <summary>
    /// 外部访问（MCP / 插件）专用分页：账号集合已经由权限层收窄，这里只执行查询。
    /// mailbox 为 null 时表示各授权账号的 INBOX；指定文件夹时精确匹配（INBOX 按 IMAP 规则不区分大小写）。
    /// </summary>
    public async Task<(List<StoredEmail> Items, int Total)> GetPageForAccountsAsync(
        IReadOnlyList<string> accountIds,
        string? mailbox,
        int limit,
        int offset,
        CancellationToken ct = default)
    {
        if (accountIds.Count == 0) return (new List<StoredEmail>(), 0);
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);

        using var count = c.CreateCommand();
        using var select = c.CreateCommand();
        var where = BuildAccountScopeCondition(accountIds, mailbox, count, select, "Emails", "$E");
        count.CommandText = $"SELECT COUNT(*) FROM Emails WHERE {where}";
        select.CommandText = $@"
            SELECT {Columns} FROM Emails WHERE {where}
            ORDER BY {ListOrderSql}
            LIMIT $Limit OFFSET $Offset";
        select.Parameters.AddWithValue("$Limit", limit);
        select.Parameters.AddWithValue("$Offset", offset);

        var total = Convert.ToInt32(await count.ExecuteScalarAsync(ct).ConfigureAwait(false));
        var items = total == 0 ? new List<StoredEmail>() : await ReadAsync(select, ct).ConfigureAwait(false);
        return (items, total);
    }

    internal static string BuildAccountIdsCondition(
        IReadOnlyList<string> accountIds,
        SqliteCommand a,
        SqliteCommand b,
        string tableAlias,
        string parameterPrefix)
    {
        var names = new List<string>(accountIds.Count);
        for (var i = 0; i < accountIds.Count; i++)
        {
            var name = parameterPrefix + "Account" + i;
            names.Add(name);
            a.Parameters.AddWithValue(name, accountIds[i]);
            b.Parameters.AddWithValue(name, accountIds[i]);
        }
        return $"{tableAlias}.AccountId IN ({string.Join(",", names)})";
    }

    internal static string BuildAccountScopeCondition(
        IReadOnlyList<string> accountIds,
        string? mailbox,
        SqliteCommand a,
        SqliteCommand b,
        string tableAlias,
        string parameterPrefix)
    {
        var names = new List<string>(accountIds.Count);
        for (var i = 0; i < accountIds.Count; i++)
        {
            var name = parameterPrefix + "Account" + i;
            names.Add(name);
            a.Parameters.AddWithValue(name, accountIds[i]);
            b.Parameters.AddWithValue(name, accountIds[i]);
        }
        var condition = $"{tableAlias}.AccountId IN ({string.Join(",", names)})";
        if (mailbox == null)
            return condition + $" AND {tableAlias}.Mailbox = 'INBOX' COLLATE NOCASE";

        var mailboxName = parameterPrefix + "Mailbox";
        a.Parameters.AddWithValue(mailboxName, mailbox);
        b.Parameters.AddWithValue(mailboxName, mailbox);
        return condition + $" AND ({tableAlias}.Mailbox = {mailboxName} OR ({tableAlias}.Mailbox = 'INBOX' COLLATE NOCASE AND {mailboxName} = 'INBOX' COLLATE NOCASE))";
    }
}
