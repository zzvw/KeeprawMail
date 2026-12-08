using Microsoft.Data.Sqlite;
using MimeKit;

namespace KeeprawMail.Core.Storage;

public sealed partial class EmailStore
{
    /// <summary>从本机已同步邮件的往来地址生成写信补全候选；只读本地索引，不联网。</summary>
    public async Task<IReadOnlyList<string>> GetAddressSuggestionsAsync(string accountId, int limit = 200, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT IFNULL(SenderName,''), IFNULL(SenderAddress,''), IFNULL(Recipients,''), IFNULL(Cc,'')
            FROM Emails WHERE AccountId = $AccountId ORDER BY Date DESC LIMIT 2000";
        cmd.Parameters.AddWithValue("$AccountId", accountId);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            Add(result, seen, r.GetString(0), r.GetString(1), limit);
            foreach (var flat in new[] { r.GetString(2), r.GetString(3) })
            {
                if (!InternetAddressList.TryParse(flat, out var parsed)) continue;
                foreach (var mailbox in parsed.Mailboxes)
                    Add(result, seen, mailbox.Name ?? "", mailbox.Address, limit);
            }
            if (result.Count >= limit) break;
        }
        return result;
    }

    private static void Add(List<string> result, HashSet<string> seen, string name, string address, int limit)
    {
        if (string.IsNullOrWhiteSpace(address) || result.Count >= limit) return;
        var key = address.Trim();
        if (!seen.Add(key)) return;
        result.Add(new MailboxAddress(name ?? "", key).ToString());
    }
}
