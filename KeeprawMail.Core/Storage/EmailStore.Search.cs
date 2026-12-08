using System.Globalization;
using KeeprawMail.Core.Search;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Storage;

/// <summary>一页搜索结果。<see cref="TotalCount"/> 是全部匹配数，界面据此提示“共 N 封，已显示 M 封”，不会无提示截断。</summary>
public sealed record MailSearchPage(IReadOnlyList<StoredEmail> Items, int TotalCount, int Offset, int Limit, bool IsIndexBuilding)
{
    public bool HasMore => Offset + Items.Count < TotalCount;
}

public sealed partial class EmailStore
{
    /// <summary>每页默认结果数。</summary>
    public const int DefaultSearchPageSize = 200;

    /// <summary>单次查询最多返回的结果数（防止一次加载过多邮件导致界面卡顿）。</summary>
    public const int MaxSearchPageSize = 1000;

    /// <summary>
    /// 本地邮件搜索：默认所有账号、所有已同步文件夹；传入 scope 时只搜当前列表范围。只读本地 SQLite，不访问网络。
    /// 可搜内容是主题、发件人、收件人、抄送、完整正文纯文本和附件文件名；正文不再用 LIKE 逐行扫描。
    /// 只有已进入 EmailSearchDocuments 的邮件能被搜到；后台重建时 <see cref="MailSearchPage.IsIndexBuilding"/> 为 true，界面必须提示结果可能不全。
    /// </summary>
    /// <exception cref="MailSearchException">SQLite 拒绝查询时（消息可直接显示，不含原始错误）。</exception>
    public async Task<MailSearchPage> SearchAsync(MailSearchQuery query, int limit = DefaultSearchPageSize, int offset = 0, CancellationToken ct = default, MailListScope? scope = null, IReadOnlyList<string>? accountIds = null, string? mailbox = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        limit = Math.Clamp(limit, 1, MaxSearchPageSize);
        offset = Math.Max(0, offset);

        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);

        using var count = c.CreateCommand();
        using var select = c.CreateCommand();
        var where = BuildSearchWhere(query, count, select);
        if (scope != null)
        {
            var scopeCondition = scope.BuildCondition(count, select, "e", "$S");
            where = where.Length == 0 ? scopeCondition : scopeCondition + " AND (" + where + ")";
        }
        if (accountIds != null)
        {
            var accountCondition = accountIds.Count == 0
                ? "1 = 0"
                : BuildAccountIdsCondition(accountIds, count, select, "e", "$A");
            where = where.Length == 0 ? accountCondition : accountCondition + " AND (" + where + ")";
        }
        if (mailbox != null)
        {
            var name = "$MMailbox";
            count.Parameters.AddWithValue(name, mailbox);
            select.Parameters.AddWithValue(name, mailbox);
            var mailboxCondition = $"(e.Mailbox = {name} OR (e.Mailbox = 'INBOX' COLLATE NOCASE AND {name} = 'INBOX' COLLATE NOCASE))";
            where = where.Length == 0 ? mailboxCondition : mailboxCondition + " AND (" + where + ")";
        }
        const string from = "Emails e JOIN EmailSearchDocuments d ON d.EmailId = e.Id";
        const string columns = "e.Id, e.Subject, e.SenderName, e.SenderAddress, e.Date, e.Snippet, e.BodyLocalPath, e.IsRead, e.Mailbox, e.AccountId, e.IsStarred, e.ImapUid, e.PreviewState, e.BodySize, e.BodyState, e.BodyError, e.Recipients, e.Cc, e.IsLocal, e.HasAttachment, e.MessageId, e.InReplyTo, e.ReferencesText, e.LocalParseVersion";
        count.CommandText = $"SELECT COUNT(*) FROM {from} WHERE {where}";
        select.CommandText = $"SELECT {columns} FROM {from} WHERE {where} ORDER BY {ListOrderSql} LIMIT $Limit OFFSET $Offset";
        select.Parameters.AddWithValue("$Limit", limit);
        select.Parameters.AddWithValue("$Offset", offset);

        SQLitePCL.raw.sqlite3_progress_handler(c.Handle, 1000,
            _ => ct.IsCancellationRequested ? 1 : 0, null);
        try
        {
            var total = Convert.ToInt32(await count.ExecuteScalarAsync(ct).ConfigureAwait(false));
            var items = total == 0 ? new List<StoredEmail>() : await ReadAsync(select, ct).ConfigureAwait(false);
            if (items.Count > 0) items = await ApplySearchContextsAsync(c, query, items, ct).ConfigureAwait(false);
            var pending = await GetSearchIndexPendingCountAsync(c, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new MailSearchPage(items, total, offset, limit, pending > 0);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("Local search cancelled.", ex, ct);
        }
        catch (SqliteException ex)
        {
            throw new MailSearchException("搜索条件无法执行，请修改搜索内容后重试。", ex);
        }
        finally
        {
            SQLitePCL.raw.sqlite3_progress_handler(c.Handle, 0, null, null);
        }
    }

    /// <summary>还没有进入完整正文索引的邮件数。</summary>
    public async Task<int> GetSearchIndexPendingCountAsync(CancellationToken ct = default)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        return await GetSearchIndexPendingCountAsync(c, ct).ConfigureAwait(false);
    }

    internal static async Task<int> GetSearchIndexPendingCountAsync(SqliteConnection c, CancellationToken ct)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM EmailSearchIndexQueue";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
    }

    private static async Task<List<StoredEmail>> ApplySearchContextsAsync(SqliteConnection c, MailSearchQuery query, List<StoredEmail> items, CancellationToken ct)
    {
        using var cmd = c.CreateCommand();
        var names = new List<string>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var name = "$Id" + i;
            names.Add(name);
            cmd.Parameters.AddWithValue(name, items[i].Id);
        }
        cmd.CommandText = $"SELECT EmailId, BodyText, AttachmentNames, RecipientText, CcText FROM EmailSearchDocuments WHERE EmailId IN ({string.Join(",", names)})";
        var docs = new Dictionary<string, (string Body, string Attachments, string Recipients, string Cc)>(StringComparer.Ordinal);
        using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                docs[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
        }

        return items.Select(item =>
        {
            docs.TryGetValue(item.Id, out var doc);
            var subject = item.Subject ?? "";
            var sender = item.SenderName + " " + item.SenderAddress;
            var recipients = doc.Recipients ?? item.Recipients ?? "";
            var cc = doc.Cc ?? item.Cc ?? "";
            var body = doc.Body ?? "";
            var attachments = doc.Attachments ?? "";
            var context = SearchContextBuilder.Build(query, subject, sender, recipients, cc, body, attachments);
            return item with
            {
                SearchContext = context.Text,
                SearchHighlights = context.Highlights,
                SearchHitFields = HitFields(query, subject, sender, recipients, cc, body, attachments),
            };
        }).ToList();
    }

    private static IReadOnlyList<string> HitFields(MailSearchQuery query, string subject, string sender, string recipients, string cc, string body, string attachmentNames)
    {
        var fields = new (MailSearchField Field, string Name, string Text)[]
        {
            (MailSearchField.Subject, "subject", subject),
            (MailSearchField.From, "from", sender),
            (MailSearchField.To, "to", recipients),
            (MailSearchField.Cc, "cc", cc),
            (MailSearchField.All, "body", body),
            (MailSearchField.Filename, "filename", attachmentNames),
        };
        var hits = new List<string>();
        foreach (var term in query.Terms)
        foreach (var (field, name, text) in fields)
        {
            if (term.Field != MailSearchField.All && term.Field != field) continue;
            if (SearchContextBuilder.FindMatch(text, term.Text, out _) < 0) continue;
            if (!hits.Contains(name)) hits.Add(name);
        }
        return hits;
    }

    /// <summary>生成 WHERE 子句并在两个命令上绑定相同参数。SQL 中只出现固定文本、白名单列名与参数名。</summary>
    private static string BuildSearchWhere(MailSearchQuery query, SqliteCommand a, SqliteCommand b)
    {
        var conditions = new List<string>();
        var match = query.BuildFtsMatchExpression();
        if (!string.IsNullOrEmpty(match))
        {
            conditions.Add("d.rowid IN (SELECT rowid FROM EmailSearchDocuments_FTS WHERE EmailSearchDocuments_FTS MATCH $F0)");
            a.Parameters.AddWithValue("$F0", match);
            b.Parameters.AddWithValue("$F0", match);
        }

        var n = 0;
        foreach (var filter in query.Filters)
        {
            var name = "$Q" + n++;
            switch (filter.Kind)
            {
                case MailSearchFilterKind.HasAttachment:
                    conditions.Add("d.HasAttachment = 1");
                    break;
                case MailSearchFilterKind.Before:
                    conditions.Add($"julianday(e.Date) < julianday({name})");
                    AddDateBoundary(a, b, name, filter.Value);
                    break;
                case MailSearchFilterKind.After:
                    conditions.Add($"julianday(e.Date) >= julianday({name})");
                    AddDateBoundary(a, b, name, filter.Value);
                    break;
                case MailSearchFilterKind.InMailbox:
                    // INBOX 按 IMAP 规则不区分大小写；其它文件夹名保持精确匹配。
                    conditions.Add($"(e.Mailbox = {name} OR (e.Mailbox = 'INBOX' COLLATE NOCASE AND {name} = 'INBOX' COLLATE NOCASE))");
                    a.Parameters.AddWithValue(name, filter.Value);
                    b.Parameters.AddWithValue(name, filter.Value);
                    break;
            }
        }

        return string.Join(" AND ", conditions);
    }

    private static void AddDateBoundary(SqliteCommand a, SqliteCommand b, string name, string value)
    {
        // before:/after: 按用户本机日期理解，再换算成 UTC 绝对时刻比较。before 是“该日零点之前”，after 是“该日零点及以后”。
        var date = DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var local = date.ToDateTime(TimeOnly.MinValue);
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        var utc = new DateTimeOffset(local, offset).UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
        a.Parameters.AddWithValue(name, utc);
        b.Parameters.AddWithValue(name, utc);
    }
}
