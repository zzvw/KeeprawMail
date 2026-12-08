using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Reading;
using KeeprawMail.Core.Storage;

namespace KeeprawMail.Core.Sync;

public sealed record RawMessageRequest(string EmailId, string AccountId, string Mailbox, uint Uid)
{
    public static RawMessageRequest? From(StoredEmail email) =>
        email.ImapUid is uint uid ? new RawMessageRequest(email.Id, email.AccountId, email.Mailbox, uid) : null;
}

public sealed record RawMessageResult(bool Success, string BodyLocalPath, long Size, string Snippet, bool FromCache, string? Error)
{
    public SyncStage? FailedStage => Success ? null : SyncStage.FetchBody;

    public static RawMessageResult Ok(string path, long size, string snippet, bool fromCache) => new(true, path, size, snippet, fromCache, null);
    public static RawMessageResult Fail(string error) => new(false, "", 0, "", false, error);
}

/// <summary>
/// 单封原始邮件下载器：用 BODY.PEEK[] 取完整 RFC 822 邮件，原子写入标准 .eml，再立即从本地 .eml 解析摘要。
/// 同一封邮件的并发请求由 <see cref="SingleFlight{TKey,T}"/> 合并：后台下载与“打开这封”不会重复下载。
/// 失败不在这里隐藏：结果中带用户可读原因，后台任务与阅读页都必须展示。
/// </summary>
public sealed class RawMessageDownloader
{
    private readonly EmailStore _emails;
    private readonly RawMailStore _store;
    private readonly Func<string, CancellationToken, Task<IImapMailSession>> _sessionFactory;
    private readonly Action<string>? _log;
    private readonly SingleFlight<string, RawMessageResult> _flight = new(StringComparer.Ordinal);

    public RawMessageDownloader(EmailStore emails, RawMailStore store,
        Func<string, CancellationToken, Task<IImapMailSession>> sessionFactory, Action<string>? log = null)
    {
        _emails = emails;
        _store = store;
        _sessionFactory = sessionFactory;
        _log = log;
    }

    public int DownloadsStarted => _flight.Started;
    public int DownloadsJoined => _flight.Joined;

    /// <summary>优先保证某一封邮件落地（阅读 / 回复 / 转发时调用），独立建立该账号连接。</summary>
    public async Task<RawMessageResult> EnsureAsync(RawMessageRequest request, CancellationToken ct = default)
    {
        return await _flight.RunAsync(request.EmailId, async token =>
        {
            if (await TryCompleteLocalAsync(request, token).ConfigureAwait(false) is { } local)
                return local;
            await using var session = await _sessionFactory(request.AccountId, token).ConfigureAwait(false);
            return await DownloadCoreAsync(session, request, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>后台任务复用同一连接下载；并发打开同一封时仍会合并。</summary>
    public async Task<RawMessageResult> EnsureWithSessionAsync(IImapMailSession session, RawMessageRequest request, CancellationToken ct = default)
    {
        return await _flight.RunAsync(request.EmailId, token => DownloadCoreAsync(session, request, token), ct).ConfigureAwait(false);
    }


    private async Task<RawMessageResult?> TryCompleteLocalAsync(RawMessageRequest request, CancellationToken ct)
    {
        var row = await _emails.GetByIdAsync(request.EmailId, ct).ConfigureAwait(false);
        return row == null ? null : await TryCompleteLocalAsync(row, ct).ConfigureAwait(false);
    }

    private async Task<RawMessageResult?> TryCompleteLocalAsync(StoredEmail row, CancellationToken ct)
    {
        if (_store.FindCompleteMessagePath(row.AccountId, row.Mailbox, row.ImapUid, row.BodyLocalPath) is not { } existing)
            return null;
        var local = await LocalMailReader.LoadAsync(existing, ct).ConfigureAwait(false);
        var size = new FileInfo(existing).Length;
        if (row.BodyState != MailDownloadState.Complete || existing != row.BodyLocalPath || size != row.BodySize
            || row.LocalParseVersion < 1
            || row.HasAttachment != (local.Attachments.Count > 0)
            || (local.MessageId.Length > 0 && row.MessageId != local.MessageId)
            || (local.InReplyTo.Length > 0 && row.InReplyTo != local.InReplyTo)
            || (local.References.Length > 0 && row.References != local.References))
            await _emails.UpdateRawMessageAsync(row.Id, existing, size, local.Snippet, local.Attachments.Count > 0, local.MessageId, local.InReplyTo, local.References, ct).ConfigureAwait(false);
        return RawMessageResult.Ok(existing, size, local.Snippet, true);
    }

    private async Task<RawMessageResult> DownloadCoreAsync(IImapMailSession session, RawMessageRequest request, CancellationToken ct)
    {
        var row = await _emails.GetByIdAsync(request.EmailId, ct).ConfigureAwait(false);
        if (row == null) return RawMessageResult.Fail("这封邮件已从本地索引删除。");
        if (await TryCompleteLocalAsync(row, ct).ConfigureAwait(false) is { } cached)
            return cached;

        string path;
        LocalMailContent content;
        try
        {
            path = await _store.WriteMessageAsync(request.AccountId, request.Mailbox, request.Uid,
                async (output, token) => await session.FetchRawMessageAsync(request.Mailbox, request.Uid, output, token).ConfigureAwait(false),
                ct).ConfigureAwait(false);
            content = await LocalMailReader.LoadAsync(path, ct).ConfigureAwait(false);
        }
        catch (RemoteMessageNotFoundException ex)
        {
            await _emails.UpdateDownloadStateAsync(request.EmailId, MailDownloadState.Failed, ex.Message, ct).ConfigureAwait(false);
            return RawMessageResult.Fail(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await _emails.UpdateDownloadStateAsync(request.EmailId, MailDownloadState.Failed, ex.Message, ct).ConfigureAwait(false);
            return RawMessageResult.Fail(ex.Message);
        }

        var size = new FileInfo(path).Length;
        var updated = await _emails.UpdateRawMessageAsync(request.EmailId, path, size, content.Snippet, content.Attachments.Count > 0, content.MessageId, content.InReplyTo, content.References, ct).ConfigureAwait(false);
        if (!updated)
        {
            _store.TryDeleteFile(path, out _);
            return RawMessageResult.Fail("这封邮件已从本地索引删除。");
        }
        _log?.Invoke($"raw {request.AccountId}/{request.Mailbox}/{request.Uid} bytes={size}");
        return RawMessageResult.Ok(path, size, content.Snippet, false);
    }
}
