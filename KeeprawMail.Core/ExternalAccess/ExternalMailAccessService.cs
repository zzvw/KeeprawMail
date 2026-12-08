using System.Net;
using System.Text;
using KeeprawMail.Core.Compose;
using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Reading;
using KeeprawMail.Core.Search;
using KeeprawMail.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.ExternalAccess;

public sealed record ExternalAccountInfo(string AccountId, string Email, string Provider, string DisplayName);
public sealed record ExternalMessageSummary(
    string Id,
    string AccountId,
    string Mailbox,
    string Subject,
    string SenderName,
    string SenderAddress,
    string Recipients,
    string Cc,
    DateTimeOffset Date,
    bool IsRead,
    bool IsStarred,
    bool HasAttachment,
    IReadOnlyList<string> HitFields);
public sealed record ExternalMessagePage(IReadOnlyList<ExternalMessageSummary> Items, int Total, string? NextCursor, bool IsIndexBuilding = false);
public sealed record ExternalMessageBody(
    string Id,
    string AccountId,
    string Mailbox,
    string Subject,
    string SenderName,
    string SenderAddress,
    string Recipients,
    string Cc,
    DateTimeOffset Date,
    string Body,
    bool IsHtml,
    IReadOnlyList<string> AttachmentNames);
public sealed record ExternalDraftInput(string AccountId, string To, string Cc, string Bcc, string Subject, string PlainText);
public sealed record ExternalDraftResult(string DraftId, string AccountId, string? ServerMailbox, uint? ServerUid, DateTimeOffset UpdatedAt);

/// <summary>
/// MCP / 插件共用的受控邮件访问。所有方法先查授权，再按邮件真实 AccountId 二次校验；
/// 读取只使用本地 SQLite / .eml，缺失正文不会触发联网下载。
/// </summary>
public sealed class ExternalMailAccessService
{
    public const int MaxPageSize = 100;
    public const int MaxBodyBytes = 2 * 1024 * 1024;
    public const int MaxDraftTextBytes = 256 * 1024;

    private readonly string _connectionString;
    private readonly string _dataRoot;
    private readonly ExternalPermissionStore _permissions;
    private readonly EmailStore _emails;
    private readonly Func<string, CancellationToken, Task<IImapMailSession>> _imapSessionFactory;

    public ExternalMailAccessService(
        string connectionString,
        string dataRoot,
        ExternalPermissionStore permissions,
        Func<string, CancellationToken, Task<IImapMailSession>> imapSessionFactory)
    {
        _connectionString = connectionString;
        _dataRoot = dataRoot;
        _permissions = permissions;
        _emails = new EmailStore(connectionString);
        _imapSessionFactory = imapSessionFactory;
    }

    public async Task<IReadOnlyList<ExternalAccountInfo>> ListAccountsAsync(string principalType, string principalId, CancellationToken ct = default)
    {
        await RequireEnabledAsync(principalType, principalId, ct).ConfigureAwait(false);
        var scope = await _permissions.GetGrantedScopeAsync(principalType, principalId, ExternalCapabilities.MailListRead, ct).ConfigureAwait(false);
        if (!scope.HasWildcard && scope.AccountIds.Count == 0) throw ExternalAccessException.PermissionDenied(ExternalCapabilities.MailListRead);
        var accounts = await ReadAccountsAsync(ct).ConfigureAwait(false);
        return accounts.Where(a => scope.HasWildcard || scope.AccountIds.Contains(a.AccountId)).ToList();
    }

    public async Task<ExternalMessagePage> ListMessagesAsync(
        string principalType,
        string principalId,
        string? accountId,
        string? mailbox,
        int limit,
        string? cursor,
        CancellationToken ct = default)
    {
        var accountIds = await ResolveAccountScopeAsync(principalType, principalId, ExternalCapabilities.MailListRead, accountId, ct).ConfigureAwait(false);
        var (pageLimit, offset) = ParsePage(limit, cursor);
        ValidateMailbox(mailbox);
        var page = await _emails.GetPageForAccountsAsync(accountIds, mailbox, pageLimit, offset, ct).ConfigureAwait(false);
        return new ExternalMessagePage(page.Items.Select(ToSummary).ToList(), page.Total, NextCursor(offset, page.Items.Count, page.Total));
    }

    public async Task<ExternalMessagePage> SearchMessagesAsync(
        string principalType,
        string principalId,
        string queryText,
        string? accountId,
        string? mailbox,
        int limit,
        string? cursor,
        CancellationToken ct = default)
    {
        var accountIds = await ResolveAccountScopeAsync(principalType, principalId, ExternalCapabilities.MailSearch, accountId, ct).ConfigureAwait(false);
        var (pageLimit, offset) = ParsePage(limit, cursor);
        ValidateMailbox(mailbox);
        if (!MailSearchQuery.TryParse(queryText, out var query, out var error) || query == null)
            throw new ExternalAccessException("invalid_arguments", error ?? "请输入搜索内容。");
        var page = await _emails.SearchAsync(query, pageLimit, offset, ct, scope: null, accountIds: accountIds, mailbox: mailbox).ConfigureAwait(false);
        return new ExternalMessagePage(page.Items.Select(ToSummary).ToList(), page.TotalCount, NextCursor(offset, page.Items.Count, page.TotalCount), page.IsIndexBuilding);
    }

    public async Task<ExternalMessageBody> ReadMessageAsync(string principalType, string principalId, string id, string format, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ExternalAccessException("invalid_arguments", "邮件 id 不能为空。");
        if (format is not ("text" or "html")) throw new ExternalAccessException("invalid_arguments", "format 只能是 text 或 html。");
        var rows = await _emails.GetByIdsAsync(new[] { id }, ct).ConfigureAwait(false);
        if (rows.Count == 0) throw ExternalAccessException.NotFound("这封邮件");
        var row = rows[0];
        await RequireAccountPermissionAsync(principalType, principalId, ExternalCapabilities.MailBodyRead, row.AccountId, ct).ConfigureAwait(false);
        if (row.BodyState != MailDownloadState.Complete || row.BodyLocalPath.Length == 0 || !File.Exists(row.BodyLocalPath))
            throw ExternalAccessException.BodyNotDownloaded(row.BodyState.ToString());

        var content = await LocalMailReader.LoadAsync(row.BodyLocalPath, ct).ConfigureAwait(false);
        var body = format == "html"
            ? content.Body
            : content.IsHtml ? MailComposer.HtmlToPlainText(content.Body) : content.Body;
        if (Encoding.UTF8.GetByteCount(body) > MaxBodyBytes)
            throw new ExternalAccessException("message_too_large", "这封邮件正文超过 MCP 单次读取上限（2 MiB）。");
        return new ExternalMessageBody(
            row.Id,
            row.AccountId,
            row.Mailbox,
            row.Subject,
            row.SenderName,
            row.SenderAddress,
            row.Recipients,
            row.Cc,
            row.Date,
            body,
            format == "html" && content.IsHtml,
            content.Attachments.Select(a => a.FileName).ToList());
    }

    public async Task<ExternalDraftResult> CreateDraftAsync(string principalType, string principalId, ExternalDraftInput input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.AccountId)) throw new ExternalAccessException("invalid_arguments", "accountId 不能为空。");
        if (Encoding.UTF8.GetByteCount(input.PlainText) > MaxDraftTextBytes)
            throw new ExternalAccessException("message_too_large", "草稿正文超过 256 KiB。");
        await RequireAccountPermissionAsync(principalType, principalId, ExternalCapabilities.MailDraftCreate, input.AccountId, ct).ConfigureAwait(false);
        var account = (await ReadAccountsAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.AccountId == input.AccountId);
        if (account == null) throw ExternalAccessException.NotFound("这个账号");

        var html = WebUtility.HtmlEncode(input.PlainText).Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "<br/>");
        var message = MailComposer.Build(new ComposeRequest(
            account.Email,
            account.DisplayName,
            await ReadAccountSignatureAsync(input.AccountId, ct).ConfigureAwait(false),
            input.To,
            input.Cc,
            input.Bcc,
            input.Subject,
            html,
            Array.Empty<ComposeAttachment>(),
            Original: null,
            ComposeKind.New,
            RequireRecipient: true));
        var drafts = new ServerDraftService(new ComposeDraftStore(_connectionString), _dataRoot);
        var record = await drafts.SaveAsync(
            draftId: null,
            input.AccountId,
            message,
            ct2 => _imapSessionFactory(input.AccountId, ct2),
            ct).ConfigureAwait(false);
        return new ExternalDraftResult(record.Id, record.AccountId, record.ServerMailbox, record.ServerUid, record.UpdatedAt);
    }

    private async Task<List<string>> ResolveAccountScopeAsync(string principalType, string principalId, string capability, string? accountId, CancellationToken ct)
    {
        await RequireEnabledAsync(principalType, principalId, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            await RequireAccountPermissionAsync(principalType, principalId, capability, accountId, ct).ConfigureAwait(false);
            return new List<string> { accountId };
        }

        var scope = await _permissions.GetGrantedScopeAsync(principalType, principalId, capability, ct).ConfigureAwait(false);
        if (!scope.HasWildcard && scope.AccountIds.Count == 0) throw ExternalAccessException.PermissionDenied(capability);
        if (scope.HasWildcard)
            return (await ReadAccountsAsync(ct).ConfigureAwait(false)).Select(a => a.AccountId).ToList();
        var existing = (await ReadAccountsAsync(ct).ConfigureAwait(false)).Select(a => a.AccountId).ToHashSet(StringComparer.Ordinal);
        return scope.AccountIds.Where(existing.Contains).ToList();
    }

    private async Task RequireEnabledAsync(string principalType, string principalId, CancellationToken ct)
    {
        var principal = await _permissions.GetPrincipalAsync(principalType, principalId, ct).ConfigureAwait(false);
        if (principal is not { Enabled: true }) throw ExternalAccessException.Disabled();
    }

    private async Task RequireAccountPermissionAsync(string principalType, string principalId, string capability, string accountId, CancellationToken ct)
    {
        await RequireEnabledAsync(principalType, principalId, ct).ConfigureAwait(false);
        if (!await _permissions.IsGrantedAsync(principalType, principalId, capability, accountId, ct).ConfigureAwait(false))
            throw ExternalAccessException.PermissionDenied(capability);
    }

    private async Task<List<ExternalAccountInfo>> ReadAccountsAsync(CancellationToken ct)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, Email, IFNULL(DisplayName, ''), Provider FROM Accounts ORDER BY Email";
        var rows = new List<ExternalAccountInfo>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(new ExternalAccountInfo(r.GetString(0), r.GetString(1), ProviderName(r.GetInt32(3)), r.GetString(2)));
        return rows;
    }

    private async Task<string> ReadAccountSignatureAsync(string accountId, CancellationToken ct)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT IFNULL(Signature, '') FROM Accounts WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", accountId);
        return (string?)await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? "";
    }

    private static string ProviderName(int provider) => provider switch
    {
        1 => "gmail",
        2 => "outlook",
        3 => "qq",
        4 => "netease163",
        5 => "netease126",
        6 => "icloud",
        7 => "yahoo",
        8 => "yandex",
        9 => "sina",
        _ => "custom",
    };

    private static ExternalMessageSummary ToSummary(StoredEmail row) => new(
        row.Id,
        row.AccountId,
        row.Mailbox,
        row.Subject,
        row.SenderName,
        row.SenderAddress,
        row.Recipients,
        row.Cc,
        row.Date,
        row.IsRead,
        row.IsStarred,
        row.HasAttachment,
        row.SearchHitFields);

    private static (int Limit, int Offset) ParsePage(int limit, string? cursor)
    {
        if (limit <= 0) limit = 50;
        if (limit > MaxPageSize) throw new ExternalAccessException("invalid_arguments", $"limit 最大是 {MaxPageSize}。");
        if (string.IsNullOrEmpty(cursor)) return (limit, 0);
        if (!int.TryParse(cursor, out var offset) || offset < 0)
            throw new ExternalAccessException("invalid_arguments", "cursor 无效。");
        return (limit, offset);
    }

    private static string? NextCursor(int offset, int count, int total)
    {
        var next = offset + count;
        return next < total ? next.ToString() : null;
    }

    private static void ValidateMailbox(string? mailbox)
    {
        if (mailbox != null && mailbox.Length > 200)
            throw new ExternalAccessException("invalid_arguments", "mailbox 太长。");
    }
}
