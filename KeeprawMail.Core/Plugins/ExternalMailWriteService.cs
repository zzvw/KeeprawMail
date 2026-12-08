using System.Text;
using KeeprawMail.Core.Compose;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Operations;
using KeeprawMail.Core.Sending;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace KeeprawMail.Core.Plugins;

public sealed record PluginSendConfirmation(
    string InstallationId,
    string PluginName,
    string AccountId,
    string AccountEmail,
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string TextPreview,
    int AttachmentCount,
    string Fingerprint);

public sealed record PluginDeleteConfirmation(
    string InstallationId,
    string PluginName,
    int Count,
    IReadOnlyList<string> Subjects,
    IReadOnlyList<string> AccountEmails,
    IReadOnlyList<string> SourceMailboxes,
    string Fingerprint);

public sealed record PluginSendResult(string OutboxId, string AccountId, string Subject, string? ServerDraftDeleteError);
public sealed record PluginModifyResult(int Succeeded, int Failed, IReadOnlyList<string> Errors);

public interface IPluginConfirmationPrompt
{
    Task<bool> ConfirmSendAsync(PluginSendConfirmation confirmation, CancellationToken ct);
    Task<bool> ConfirmDeleteAsync(PluginDeleteConfirmation confirmation, CancellationToken ct);
}

/// <summary>
/// 插件的发送 / 修改删除写入口。邮件目标只接受本地邮件 id，账号、文件夹、UID 全部从 SQLite 重读；
/// 发送和删除必须 consuming 当次、参数绑定的一次性确认令牌后才执行。
/// </summary>
public sealed class ExternalMailWriteService
{
    public const int MaxModifyCount = 100;
    private const string SendAction = "send";
    private const string DeleteAction = "delete";

    private readonly string _connectionString;
    private readonly string _dataRoot;
    private readonly ExternalPermissionStore _permissions;
    private readonly EmailStore _emails;
    private readonly MailOperationService _operations;
    private readonly PluginConfirmationCenter _confirmations;
    private readonly Func<string, CancellationToken, Task<IImapMailSession>> _imapSessionFactory;

    public ExternalMailWriteService(
        string connectionString,
        string dataRoot,
        ExternalPermissionStore permissions,
        Func<string, CancellationToken, Task<IImapMailSession>> imapSessionFactory,
        PluginConfirmationCenter? confirmations = null,
        AccountCriticalSection? criticalSection = null)
    {
        _connectionString = connectionString;
        _dataRoot = dataRoot;
        _permissions = permissions;
        _emails = new EmailStore(connectionString);
        _imapSessionFactory = imapSessionFactory;
        _confirmations = confirmations ?? new PluginConfirmationCenter();
        _operations = new MailOperationService(_emails, new RawMailStore(Path.Combine(dataRoot, "Emails")), imapSessionFactory, criticalSection);
    }

    public async Task<PluginSendResult> SendDraftAsync(
        string principalType,
        string principalId,
        string draftId,
        IPluginConfirmationPrompt prompt,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(draftId)) throw new ExternalAccessException("invalid_arguments", "draftId 不能为空。");
        var drafts = new ComposeDraftStore(_connectionString);
        var record = await drafts.GetAsync(draftId, ct).ConfigureAwait(false)
            ?? throw ExternalAccessException.NotFound("这个草稿");
        await RequireAccountPermissionAsync(principalType, principalId, ExternalCapabilities.MailSend, record.AccountId, ct).ConfigureAwait(false);
        if (!File.Exists(record.MimePath)) throw ExternalAccessException.NotFound("草稿本机 .eml");
        var bytes = await File.ReadAllBytesAsync(record.MimePath, ct).ConfigureAwait(false);
        var message = await MimeMessage.LoadAsync(new MemoryStream(bytes), ct).ConfigureAwait(false);
        var fingerprint = DraftFingerprint(draftId, bytes);
        var principal = await _permissions.GetPrincipalAsync(principalType, principalId, ct).ConfigureAwait(false)
            ?? throw ExternalAccessException.Disabled();
        var accountEmail = await ReadAccountEmailAsync(record.AccountId, ct).ConfigureAwait(false);
        var plain = message.TextBody ?? (message.HtmlBody != null ? MailComposer.HtmlToPlainText(message.HtmlBody) : "");
        var confirmation = new PluginSendConfirmation(
            principalId,
            principal.DisplayName,
            record.AccountId,
            accountEmail,
            message.To.ToString(),
            message.Cc.ToString(),
            message.Bcc.ToString(),
            message.Subject ?? "",
            Preview(plain),
            message.Attachments.Count(),
            fingerprint);
        if (!await prompt.ConfirmSendAsync(confirmation, ct).ConfigureAwait(false))
            throw new ExternalAccessException("confirmation_rejected", "用户取消了这次发送。");
        await RequireAccountPermissionAsync(principalType, principalId, ExternalCapabilities.MailSend, record.AccountId, ct).ConfigureAwait(false);
        var token = _confirmations.Issue(principalId, SendAction, fingerprint);

        var beforeExecute = await File.ReadAllBytesAsync(record.MimePath, ct).ConfigureAwait(false);
        ConsumeConfirmation(token, principalId, SendAction, DraftFingerprint(draftId, beforeExecute));

        var outbox = new OutboxService(new OutboxStore(_connectionString), _dataRoot);
        var queued = await outbox.EnqueueAsync(record.AccountId, message, ct).ConfigureAwait(false);
        var server = new ServerDraftService(drafts, _dataRoot);
        await server.DeleteLocalAsync(draftId, ct).ConfigureAwait(false);
        string? deleteError = null;
        if (record.ServerMailbox != null && record.ServerUid != null)
        {
            try
            {
                await using var session = await _imapSessionFactory(record.AccountId, ct).ConfigureAwait(false);
                await session.PermanentlyDeleteMessagesAsync(record.ServerMailbox, new[] { record.ServerUid.Value }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                deleteError = ex.GetType().Name + ": " + ex.Message;
            }
        }
        return new PluginSendResult(queued.Id, record.AccountId, queued.Subject, deleteError);
    }

    public async Task<PluginModifyResult> ModifyAsync(
        string principalType,
        string principalId,
        string action,
        IReadOnlyList<string> ids,
        string? destinationMailbox,
        IPluginConfirmationPrompt prompt,
        CancellationToken ct = default)
    {
        if (ids.Count == 0) throw new ExternalAccessException("invalid_arguments", "邮件 id 列表不能为空。");
        if (ids.Count > MaxModifyCount) throw new ExternalAccessException("invalid_arguments", "单次最多修改 100 封邮件。");
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count) throw new ExternalAccessException("invalid_arguments", "邮件 id 列表不能重复。");
        var rows = await _emails.GetByIdsAsync(ids, ct).ConfigureAwait(false);
        if (rows.Count != ids.Count) throw ExternalAccessException.NotFound("其中一封邮件");
        foreach (var row in rows)
            await RequireAccountPermissionAsync(principalType, principalId, ExternalCapabilities.MailModifyDelete, row.AccountId, ct).ConfigureAwait(false);
        var missingUid = rows.FirstOrDefault(row => !row.IsLocal && row.ImapUid == null);
        if (missingUid != null) throw new ExternalAccessException("invalid_arguments", "有邮件缺少服务器 UID，不能执行服务器写操作。");

        var normalizedAction = action switch
        {
            "markRead" => "markRead",
            "markUnread" => "markUnread",
            "star" => "star",
            "unstar" => "unstar",
            "move" => "move",
            "delete" => "delete",
            _ => throw new ExternalAccessException("invalid_arguments", $"未知修改动作：{action}"),
        };
        if (normalizedAction == "move" && string.IsNullOrWhiteSpace(destinationMailbox))
            throw new ExternalAccessException("invalid_arguments", "move 缺少 destinationMailbox。");

        if (normalizedAction == "delete")
        {
            var fingerprint = DeleteFingerprint(ids);
            var principal = await _permissions.GetPrincipalAsync(principalType, principalId, ct).ConfigureAwait(false)
                ?? throw ExternalAccessException.Disabled();
            var emails = new List<string>();
            foreach (var accountId in rows.Select(x => x.AccountId).Distinct(StringComparer.Ordinal))
                emails.Add(await ReadAccountEmailAsync(accountId, ct).ConfigureAwait(false));
            var confirmation = new PluginDeleteConfirmation(
                principalId,
                principal.DisplayName,
                rows.Count,
                rows.Take(5).Select(x => x.Subject).ToList(),
                emails,
                rows.Select(x => x.Mailbox).Distinct(StringComparer.Ordinal).Order().ToList(),
                fingerprint);
            if (!await prompt.ConfirmDeleteAsync(confirmation, ct).ConfigureAwait(false))
                throw new ExternalAccessException("confirmation_rejected", "用户取消了这次删除。");
            foreach (var row in rows)
                await RequireAccountPermissionAsync(principalType, principalId, ExternalCapabilities.MailModifyDelete, row.AccountId, ct).ConfigureAwait(false);
            var token = _confirmations.Issue(principalId, DeleteAction, fingerprint);
            ConsumeConfirmation(token, principalId, DeleteAction, DeleteFingerprint(ids));
        }

        var targets = rows.Select(row => new MailOperationTarget(
            row.AccountId,
            row.Id,
            row.Mailbox,
            row.ImapUid ?? 0,
            row.IsLocal)).ToList();
        var result = normalizedAction switch
        {
            "markRead" => await _operations.SetReadAsync(targets, true, ct).ConfigureAwait(false),
            "markUnread" => await _operations.SetReadAsync(targets, false, ct).ConfigureAwait(false),
            "star" => await _operations.SetStarredAsync(targets, true, ct).ConfigureAwait(false),
            "unstar" => await _operations.SetStarredAsync(targets, false, ct).ConfigureAwait(false),
            "move" => await _operations.MoveAsync(targets, destinationMailbox!, ct).ConfigureAwait(false),
            "delete" => await _operations.DeleteAsync(targets, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException(),
        };
        return new PluginModifyResult(
            result.SucceededIds.Count,
            result.Failures.Count,
            result.Failures.Select(x => x.Error).Take(5).ToList());
    }

    private async Task RequireAccountPermissionAsync(string principalType, string principalId, string capability, string accountId, CancellationToken ct)
    {
        var principal = await _permissions.GetPrincipalAsync(principalType, principalId, ct).ConfigureAwait(false);
        if (principal is not { Enabled: true }) throw ExternalAccessException.Disabled();
        if (!await _permissions.IsGrantedAsync(principalType, principalId, capability, accountId, ct).ConfigureAwait(false))
            throw ExternalAccessException.PermissionDenied(capability);
    }

    private async Task<string> ReadAccountEmailAsync(string accountId, CancellationToken ct)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Email FROM Accounts WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", accountId);
        return (string?)await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? accountId;
    }

    private void ConsumeConfirmation(string token, string principalId, string action, string fingerprint)
    {
        try
        {
            _confirmations.Consume(token, principalId, action, fingerprint);
        }
        catch (InvalidOperationException ex)
        {
            throw new ExternalAccessException("confirmation_required", ex.Message);
        }
    }

    private static string DraftFingerprint(string draftId, byte[] bytes) =>
        PluginConfirmationCenter.Fingerprint(draftId, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());

    private static string DeleteFingerprint(IReadOnlyList<string> ids) =>
        PluginConfirmationCenter.Fingerprint(ids.Order(StringComparer.Ordinal).ToArray());

    private static string Preview(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(5);
        var joined = string.Join('\n', lines);
        return joined.Length <= 500 ? joined : joined[..500];
    }
}
