using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Storage;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace KeeprawMail.Core.Sending;

public enum OutboxState
{
    Pending = 0,
    Sending = 1,
    Failed = 2,
    Sent = 3,
    /// <summary>邮件正在交给 SMTP 服务器。只有这一段中途退出，才无法判断对方是否已收到。</summary>
    SmtpInFlight = 4,
    /// <summary>上次交给 SMTP 服务器时程序中途退出，不知道是否已发出。不会自动重发，等用户决定。</summary>
    Unconfirmed = 5,
}

public sealed record OutboxItem(
    string Id,
    string AccountId,
    string MimePath,
    string ToText,
    string CcText,
    string Subject,
    OutboxState State,
    string Error,
    bool SmtpDone,
    bool AppendDone,
    string? SentMailbox,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>SMTP 发送抽象；真实实现使用统一代理 / TLS / TokenManager 组装的 SmtpClient。</summary>
public interface IMimeMailSender
{
    Task SendAsync(MimeMessage message, CancellationToken ct);
}

public sealed record OutboxProcessResult(int Sent, int Failed, int Remaining);

/// <summary>持久化发件箱队列的数据库读写；邮件内容本身在标准 .eml 文件里。</summary>
public sealed class OutboxStore
{
    private readonly string _connectionString;
    public OutboxStore(string connectionString) => _connectionString = connectionString;

    public async Task InsertAsync(OutboxItem item, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO OutgoingMessages
            (Id, AccountId, MimePath, ToText, CcText, Subject, State, Error, SmtpDone, AppendDone, SentMailbox, CreatedAt, UpdatedAt)
            VALUES ($Id,$AccountId,$MimePath,$ToText,$CcText,$Subject,$State,$Error,$SmtpDone,$AppendDone,$SentMailbox,$CreatedAt,$UpdatedAt)";
        Bind(cmd, item);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OutboxItem>> ListAsync(string? accountId = null, bool includeSent = false, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, AccountId, MimePath, ToText, CcText, Subject, State, IFNULL(Error,''), SmtpDone, AppendDone, SentMailbox, CreatedAt, UpdatedAt FROM OutgoingMessages WHERE 1=1";
        if (!includeSent) cmd.CommandText += " AND State <> 3";
        if (accountId != null) { cmd.CommandText += " AND AccountId = $AccountId"; cmd.Parameters.AddWithValue("$AccountId", accountId); }
        cmd.CommandText += " ORDER BY CreatedAt";
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<OutboxItem>();
        while (await r.ReadAsync(ct).ConfigureAwait(false)) result.Add(Read(r));
        return result;
    }

    public async Task<OutboxItem?> GetAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, AccountId, MimePath, ToText, CcText, Subject, State, IFNULL(Error,''), SmtpDone, AppendDone, SentMailbox, CreatedAt, UpdatedAt FROM OutgoingMessages WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? Read(r) : null;
    }

    public async Task MarkSendingAsync(string id, CancellationToken ct = default) =>
        await UpdateAsync(id, "State = 1, Error = NULL", ct).ConfigureAwait(false);

    public async Task MarkSmtpInFlightAsync(string id, CancellationToken ct = default) =>
        await UpdateAsync(id, "State = 4", ct).ConfigureAwait(false);

    public async Task MarkSmtpDoneAsync(string id, string? sentMailbox, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE OutgoingMessages SET State=1, SmtpDone=1, SentMailbox=$SentMailbox, UpdatedAt=$Now WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$SentMailbox", (object?)sentMailbox ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$Now", Now());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkAppendDoneAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE OutgoingMessages SET AppendDone=1, UpdatedAt=$Now WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Now", Now());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkFailedAsync(string id, string error, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE OutgoingMessages SET State=2, Error=$Error, UpdatedAt=$Now WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Error", error);
        cmd.Parameters.AddWithValue("$Now", Now());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM OutgoingMessages WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>失败或未确认的邮件重新进入队列；SMTP 已完成的部分不会重发。</summary>
    public async Task RetryAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE OutgoingMessages SET State=0, Error=NULL, UpdatedAt=$Now WHERE Id=$Id AND State IN (2, 5)";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Now", Now());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>用户确认未确认的邮件其实已经发出：记为 SMTP 已完成并放回队列，之后只补“已发送”副本，不再发信。</summary>
    public async Task ConfirmSentAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE OutgoingMessages SET State=0, SmtpDone=1, Error=NULL, UpdatedAt=$Now WHERE Id=$Id AND State=5";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Now", Now());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 应用退出时停在 Sending 的邮件回到待发送（保留 SmtpDone，已完成 SMTP 的不会重发）。
    /// 停在 SmtpInFlight 的邮件不知道是否已发出，改为 Unconfirmed，不自动重发。返回两类邮件的总数。
    /// </summary>
    public async Task<int> RecoverInterruptedAsync(CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"UPDATE OutgoingMessages SET State=5, Error=$Error, UpdatedAt=$Now WHERE State=4;
                            UPDATE OutgoingMessages SET State=0, UpdatedAt=$Now WHERE State=1";
        cmd.Parameters.AddWithValue("$Error", OutboxService.UnconfirmedMessage);
        cmd.Parameters.AddWithValue("$Now", Now());
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task UpdateAsync(string id, string set, CancellationToken ct)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"UPDATE OutgoingMessages SET {set}, UpdatedAt=$Now WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Now", Now());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void Bind(SqliteCommand cmd, OutboxItem item)
    {
        cmd.Parameters.AddWithValue("$Id", item.Id);
        cmd.Parameters.AddWithValue("$AccountId", item.AccountId);
        cmd.Parameters.AddWithValue("$MimePath", item.MimePath);
        cmd.Parameters.AddWithValue("$ToText", item.ToText);
        cmd.Parameters.AddWithValue("$CcText", item.CcText);
        cmd.Parameters.AddWithValue("$Subject", item.Subject);
        cmd.Parameters.AddWithValue("$State", (int)item.State);
        cmd.Parameters.AddWithValue("$Error", item.Error.Length == 0 ? DBNull.Value : item.Error);
        cmd.Parameters.AddWithValue("$SmtpDone", item.SmtpDone ? 1 : 0);
        cmd.Parameters.AddWithValue("$AppendDone", item.AppendDone ? 1 : 0);
        cmd.Parameters.AddWithValue("$SentMailbox", (object?)item.SentMailbox ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$CreatedAt", item.CreatedAt.ToString("o"));
        cmd.Parameters.AddWithValue("$UpdatedAt", item.UpdatedAt.ToString("o"));
    }

    private static OutboxItem Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
  
        (OutboxState)r.GetInt32(6), r.GetString(7), r.GetInt32(8) != 0, r.GetInt32(9) != 0,
        r.IsDBNull(10) ? null : r.GetString(10), DateTimeOffset.Parse(r.GetString(11)), DateTimeOffset.Parse(r.GetString(12)));

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        return c;
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("o");
}

/// <summary>
/// 发件箱队列处理器。先入队并写好 .eml，再发送；发送失败后队列保留，可手动或自动重试。
/// 非 Gmail 类服务商发送成功后用 IMAP APPEND 存已发送；若 SMTP 已成功但 APPEND 失败，重试只补 APPEND，不重发 SMTP。
/// </summary>
public sealed class OutboxService
{
    private readonly OutboxStore _store;
    private readonly string _outboxDirectory;

    public OutboxService(OutboxStore store, string dataRoot)
    {
        _store = store;
        _outboxDirectory = Path.Combine(dataRoot, "Outbox");
    }

    public async Task<OutboxItem> EnqueueAsync(string accountId, MimeMessage message, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(_outboxDirectory, RawMailStore.EncodeSegment(accountId), id + ".eml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await message.WriteToAsync(file, ct).ConfigureAwait(false);
        var item = new OutboxItem(id, accountId, path, message.To.ToString(), message.Cc.ToString(), message.Subject ?? "", OutboxState.Pending, "", false, false, null, now, now);
        await _store.InsertAsync(item, ct).ConfigureAwait(false);
        return item;
    }

    public Task<IReadOnlyList<OutboxItem>> ListAsync(string? accountId = null, CancellationToken ct = default) => _store.ListAsync(accountId, includeSent: false, ct);

    public const string UnconfirmedMessage = "上次发送这封邮件时程序中途退出，无法确定对方是否已收到。请先到服务器的“已发送”里或向收件人确认，再选择重新发送或标记为已发出。";

    public Task RetryAsync(string id, CancellationToken ct = default) => _store.RetryAsync(id, ct);

    public Task ConfirmSentAsync(string id, CancellationToken ct = default) => _store.ConfirmSentAsync(id, ct);

    /// <summary>状态栏上的发件箱摘要；没有未完成邮件时为空。</summary>
    public static string DescribeStatus(IReadOnlyList<OutboxItem> queued)
    {
        if (queued.Count == 0) return string.Empty;
        var failed = queued.Count(x => x.State == OutboxState.Failed);
        var unconfirmed = queued.Count(x => x.State == OutboxState.Unconfirmed);
        if (failed == 0 && unconfirmed == 0) return $"发件箱：{queued.Count} 封待发送";
        var parts = new List<string>();
        if (failed > 0) parts.Add($"{failed} 封失败");
        if (unconfirmed > 0) parts.Add($"{unconfirmed} 封需要你确认是否已发出");
        return $"发件箱：{queued.Count} 封未完成，{string.Join("，", parts)}";
    }

    public static string DescribeState(OutboxState state) => state switch
    {
        OutboxState.Failed => "失败",
        OutboxState.Unconfirmed => "需要确认是否已发出",
        _ => "待发送",
    };

    public Task<int> RecoverInterruptedAsync(CancellationToken ct = default) => _store.RecoverInterruptedAsync(ct);

    public async Task<OutboxProcessResult> ProcessAsync(
        string accountId,
        Func<CancellationToken, Task<IMimeMailSender>> senderFactory,
        Func<CancellationToken, Task<IImapMailSession>> imapFactory,
        bool serverSavesSentCopy,
        CancellationToken ct = default)
    {
        var pending = await _store.ListAsync(accountId, includeSent: false, ct).ConfigureAwait(false);
        pending = pending.Where(x => x.State is OutboxState.Pending or OutboxState.Failed).ToList();
        var sent = 0;
        var failed = 0;
        foreach (var item in pending)
        {
            IImapMailSession? imap = null;
            try
            {
                await _store.MarkSendingAsync(item.Id, ct).ConfigureAwait(false);
                string? sentMailbox = null;
                if (!serverSavesSentCopy)
                {
                    imap = await imapFactory(ct).ConfigureAwait(false);
                    var boxes = await imap.ListMailboxesAsync(ct).ConfigureAwait(false);
                    sentMailbox = boxes.FirstOrDefault(IsSentMailbox)?.Name;
                    if (sentMailbox == null) throw new InvalidOperationException("服务器上没有找到“已发送”文件夹，无法保存发件副本。");
                }

                var current = await _store.GetAsync(item.Id, ct).ConfigureAwait(false) ?? item;
                if (!current.SmtpDone)
                {
                    await using var input = new FileStream(current.MimePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    var message = await MimeMessage.LoadAsync(input, ct).ConfigureAwait(false);
                    var sender = await senderFactory(ct).ConfigureAwait(false);
                    await _store.MarkSmtpInFlightAsync(item.Id, ct).ConfigureAwait(false);
                    await sender.SendAsync(message, ct).ConfigureAwait(false);
                    await _store.MarkSmtpDoneAsync(item.Id, sentMailbox, ct).ConfigureAwait(false);
                }

                if (!serverSavesSentCopy)
                {
                    current = await _store.GetAsync(item.Id, ct).ConfigureAwait(false) ?? item;
                    if (!current.AppendDone)
                    {
                        await using var input = new FileStream(current.MimePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                        var copy = await MimeMessage.LoadAsync(input, ct).ConfigureAwait(false);
                        await imap!.AppendMessageAsync(sentMailbox!, copy, seen: true, ct).ConfigureAwait(false);
                        await _store.MarkAppendDoneAsync(item.Id, ct).ConfigureAwait(false);
                    }
                }

                // 发送与服务器副本都完成后，队列项删除；邮件本身进入服务器的已发送文件夹并随普通同步落回本地。
                await _store.DeleteAsync(item.Id, ct).ConfigureAwait(false);
                if (File.Exists(item.MimePath)) File.Delete(item.MimePath);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await _store.MarkFailedAsync(item.Id, ex.GetType().Name + ": " + ex.Message, ct).ConfigureAwait(false);
                failed++;
            }
            finally
            {
                if (imap != null) await imap.DisposeAsync().ConfigureAwait(false);
            }
        }
        var remaining = (await _store.ListAsync(accountId, includeSent: false, ct).ConfigureAwait(false)).Count;
        return new OutboxProcessResult(sent, failed, remaining);
    }

    private static bool IsSentMailbox(RemoteMailboxInfo mailbox)
    {
        if (mailbox.Role == RemoteMailboxRole.Sent) return true;
        var leaf = mailbox.Name.Split('/').LastOrDefault() ?? mailbox.Name;
        return leaf.Equals("Sent", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("Sent Items", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("已发送", StringComparison.OrdinalIgnoreCase);
    }
}
