using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Storage;

/// <summary>
/// 邮件列表范围。默认是“全部收件箱”（所有账号的 INBOX）；选择某个文件夹后限定 AccountId + Mailbox。
/// 列表查询与界面搜索的“仅当前文件夹”都用这同一个对象生成筛选，不在界面拼另一套条件。
/// </summary>
public sealed record MailListScope(string? AccountId, string? Mailbox)
{
    public static MailListScope AllInboxes { get; } = new(null, null);

    public bool IsAllInboxes => AccountId == null && Mailbox == null;

    public string Describe() => IsAllInboxes ? "全部收件箱" : $"{AccountId} / {Mailbox}";

    internal string BuildCondition(SqliteCommand command, string tableAlias, string parameterPrefix)
    {
        if (IsAllInboxes)
            return $"{tableAlias}.Mailbox = 'INBOX' COLLATE NOCASE";

        var account = parameterPrefix + "Account";
        var mailbox = parameterPrefix + "Mailbox";
        command.Parameters.AddWithValue(account, AccountId);
        command.Parameters.AddWithValue(mailbox, Mailbox);
        return $"{tableAlias}.AccountId = {account} AND ({tableAlias}.Mailbox = {mailbox} OR ({tableAlias}.Mailbox = 'INBOX' COLLATE NOCASE AND {mailbox} = 'INBOX' COLLATE NOCASE))";
    }

    internal string BuildCondition(SqliteCommand a, SqliteCommand b, string tableAlias, string parameterPrefix)
    {
        if (IsAllInboxes)
            return $"{tableAlias}.Mailbox = 'INBOX' COLLATE NOCASE";

        var account = parameterPrefix + "Account";
        var mailbox = parameterPrefix + "Mailbox";
        a.Parameters.AddWithValue(account, AccountId);
        b.Parameters.AddWithValue(account, AccountId);
        a.Parameters.AddWithValue(mailbox, Mailbox);
        b.Parameters.AddWithValue(mailbox, Mailbox);
        return $"{tableAlias}.AccountId = {account} AND ({tableAlias}.Mailbox = {mailbox} OR ({tableAlias}.Mailbox = 'INBOX' COLLATE NOCASE AND {mailbox} = 'INBOX' COLLATE NOCASE))";
    }
}
