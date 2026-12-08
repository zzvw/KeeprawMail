using KeeprawMail.Core.Imap;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace KeeprawMail.Core.Compose;

public sealed record ComposeDraftRecord(string Id, string AccountId, string? ServerMailbox, uint? ServerUid, string MimePath, DateTimeOffset UpdatedAt);

/// <summary>写信草稿映射表读写；草稿正文本身保存为标准 .eml。</summary>
public sealed class ComposeDraftStore
{
    private readonly string _connectionString;
    public ComposeDraftStore(string connectionString) => _connectionString = connectionString;

    public async Task<ComposeDraftRecord?> GetAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, AccountId, ServerMailbox, ServerUid, MimePath, UpdatedAt FROM ComposeDrafts WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? Read(r) : null;
    }

    public async Task UpsertAsync(ComposeDraftRecord draft, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO ComposeDrafts (Id, AccountId, ServerMailbox, ServerUid, MimePath, UpdatedAt)
            VALUES ($Id,$AccountId,$ServerMailbox,$ServerUid,$MimePath,$UpdatedAt)
            ON CONFLICT(Id) DO UPDATE SET AccountId=excluded.AccountId, ServerMailbox=excluded.ServerMailbox,
                ServerUid=excluded.ServerUid, MimePath=excluded.MimePath, UpdatedAt=excluded.UpdatedAt";
        cmd.Parameters.AddWithValue("$Id", draft.Id);
        cmd.Parameters.AddWithValue("$AccountId", draft.AccountId);
        cmd.Parameters.AddWithValue("$ServerMailbox", (object?)draft.ServerMailbox ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ServerUid", draft.ServerUid.HasValue ? draft.ServerUid.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$MimePath", draft.MimePath);
        cmd.Parameters.AddWithValue("$UpdatedAt", draft.UpdatedAt.ToString("o"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM ComposeDrafts WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static ComposeDraftRecord Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : (uint)r.GetInt64(3),
        r.GetString(4), DateTimeOffset.Parse(r.GetString(5)));

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        return c;
    }
}

/// <summary>
/// 把写信草稿先保存成本机 .eml，再同步到服务器 Drafts 文件夹。
/// 更新时先 APPEND 新版本，再永久删除旧 UID；网络失败不会丢掉本机刚写的草稿。
/// </summary>
public sealed class ServerDraftService
{
    private readonly ComposeDraftStore _store;
    private readonly string _draftDirectory;

    public ServerDraftService(ComposeDraftStore store, string dataRoot)
    {
        _store = store;
        _draftDirectory = Path.Combine(dataRoot, "ComposeDrafts");
    }

    public async Task<ComposeDraftRecord> SaveAsync(
        string? draftId,
        string accountId,
        MimeMessage message,
        Func<CancellationToken, Task<IImapMailSession>> imapFactory,
        CancellationToken ct = default,
        string? replaceServerMailbox = null,
        uint? replaceServerUid = null)
    {
        var id = string.IsNullOrEmpty(draftId) ? Guid.NewGuid().ToString("N") : draftId!;
        var previous = await _store.GetAsync(id, ct).ConfigureAwait(false);
        var path = Path.Combine(_draftDirectory, KeeprawMail.Core.Storage.RawMailStore.EncodeSegment(accountId), id + ".eml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await message.WriteToAsync(file, ct).ConfigureAwait(false);

        await using var session = await imapFactory(ct).ConfigureAwait(false);
        var boxes = await session.ListMailboxesAsync(ct).ConfigureAwait(false);
        var draftsMailbox = boxes.FirstOrDefault(IsDraftsMailbox)?.Name
            ?? throw new InvalidOperationException("服务器上没有找到“草稿”文件夹。");
        var uid = await session.AppendMessageAsync(draftsMailbox, message, seen: true, ct).ConfigureAwait(false);
        var oldUid = previous?.ServerUid is uint mappedUid && previous.ServerMailbox == draftsMailbox ? mappedUid
            : replaceServerMailbox == draftsMailbox ? replaceServerUid : null;
        if (oldUid is uint deleteUid)
            await session.PermanentlyDeleteMessagesAsync(draftsMailbox, new[] { deleteUid }, ct).ConfigureAwait(false);

        var record = new ComposeDraftRecord(id, accountId, draftsMailbox, uid, path, DateTimeOffset.UtcNow);
        await _store.UpsertAsync(record, ct).ConfigureAwait(false);
        return record;
    }

    public async Task<MimeMessage?> LoadAsync(string id, CancellationToken ct = default)
    {
        var record = await _store.GetAsync(id, ct).ConfigureAwait(false);
        if (record == null || !File.Exists(record.MimePath)) return null;
        return await MimeMessage.LoadAsync(record.MimePath, ct).ConfigureAwait(false);
    }

    public async Task DeleteLocalAsync(string id, CancellationToken ct = default)
    {
        var record = await _store.GetAsync(id, ct).ConfigureAwait(false);
        await _store.DeleteAsync(id, ct).ConfigureAwait(false);
        if (record != null && File.Exists(record.MimePath)) File.Delete(record.MimePath);
    }

    private static bool IsDraftsMailbox(RemoteMailboxInfo mailbox)
    {
        if (mailbox.Role == RemoteMailboxRole.Drafts) return true;
        var leaf = mailbox.Name.Split('/').LastOrDefault() ?? mailbox.Name;
        return leaf.Equals("Drafts", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("草稿", StringComparison.OrdinalIgnoreCase);
    }
}
