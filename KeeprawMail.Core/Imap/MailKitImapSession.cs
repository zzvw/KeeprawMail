using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;

namespace KeeprawMail.Core.Imap;

/// <summary>
/// <see cref="IImapMailSession"/> 的 MailKit 4.18.1 实现。传入的 <see cref="ImapClient"/> 必须已经通过
/// 统一的代理解析与 TokenManager 完成连接和认证（本类不做任何网络配置，因此不会绕过代理）。
/// 同步只取元数据；完整邮件用 BODY.PEEK[] 原样下载，绝不改变服务器上的 \Seen。
/// 文件夹一律以只读（EXAMINE）打开。
/// </summary>
public sealed class MailKitImapSession : IImapMailSession
{
    private readonly ImapClient _client;
    private readonly IDisposable? _owner;
    private IMailFolder? _folder;

    private MailKitImapSession(ImapClient client, IDisposable? owner, bool qresync)
    {
        _client = client;
        _owner = owner;
        SupportsQResync = qresync;
    }

    public static async Task<MailKitImapSession> CreateAsync(ImapClient client, IDisposable? owner = null, bool enableQResync = true, CancellationToken ct = default)
    {
        if (!client.IsConnected || !client.IsAuthenticated)
            throw new InvalidOperationException("IMAP 客户端必须先完成连接与认证。");
        var qresync = false;
        if (enableQResync && client.Capabilities.HasFlag(ImapCapabilities.QuickResync))
        {
            await client.EnableQuickResyncAsync(ct).ConfigureAwait(false);
            qresync = true;
        }
        return new MailKitImapSession(client, owner, qresync);
    }

    public bool IsConnected => _client.IsConnected && _client.IsAuthenticated;

    public bool SupportsCondStore => _client.Capabilities.HasFlag(ImapCapabilities.CondStore);
    public bool SupportsQResync { get; }

    public async Task<MailboxSnapshot> OpenMailboxAsync(string mailboxName, CancellationToken ct)
    {
        var folder = await OpenFolderAsync(mailboxName, ct).ConfigureAwait(false);
        return new MailboxSnapshot(
            folder.FullName,
            folder.UidValidity,
            folder.UidNext?.Id,
            SupportsCondStore && folder.HighestModSeq > 0 ? folder.HighestModSeq : null,
            folder.Count);
    }

    public async Task<IReadOnlyList<uint>> SearchUidsFromAsync(uint minUid, CancellationToken ct)
    {
        var folder = RequireFolder();
        if (minUid == 0) minUid = 1;
        var uids = await folder.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(minUid), UniqueId.MaxValue)), ct).ConfigureAwait(false);
        return uids.Select(u => u.Id).Where(u => u >= minUid).OrderBy(u => u).ToList();
    }

    public async Task<IReadOnlyList<uint>> SearchAllUidsAsync(CancellationToken ct)
    {
        var folder = RequireFolder();
        var uids = await folder.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
        return uids.Select(u => u.Id).OrderBy(u => u).ToList();
    }

    public async Task<IReadOnlyList<RemoteMessage>> FetchMetadataAsync(IReadOnlyList<uint> uids, CancellationToken ct)
    {
        var folder = RequireFolder();
        if (uids.Count == 0) return Array.Empty<RemoteMessage>();
        var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate | MessageSummaryItems.Flags | MessageSummaryItems.Size);
        var items = await folder.FetchAsync(uids.Select(u => new UniqueId(u)).ToList(), request, ct).ConfigureAwait(false);
        var wanted = new HashSet<uint>(uids);
        var list = new List<RemoteMessage>(items.Count);
        foreach (var item in items)
        {
            if (!wanted.Contains(item.UniqueId.Id) || item.Envelope == null) continue;
            var from = item.Envelope.From?.Mailboxes.FirstOrDefault();
            list.Add(new RemoteMessage(
                item.UniqueId.Id,
                item.Envelope.Subject ?? "(No Subject)",
                from?.Name ?? "",
                from?.Address ?? "",
                item.InternalDate ?? item.Envelope.Date ?? DateTimeOffset.UnixEpoch,
                item.Flags is { } f && f.HasFlag(MessageFlags.Seen),
                item.Flags is { } g && g.HasFlag(MessageFlags.Flagged))
            {
                Size = item.Size.HasValue ? (long)item.Size.Value : 0,
                Recipients = AddressListFormatter.Flatten(item.Envelope.To),
                Cc = AddressListFormatter.Flatten(item.Envelope.Cc),
            });
        }
        return list;
    }

    public async Task<FlagFetchResult> FetchFlagsAsync(uint minUid, uint maxUid, ulong? changedSince, CancellationToken ct)
    {
        var folder = RequireFolder();
        if (minUid == 0) minUid = 1;
        if (maxUid < minUid) return new FlagFetchResult(Array.Empty<RemoteFlags>(), Array.Empty<uint>());

        var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags;
        if (SupportsCondStore) items |= MessageSummaryItems.ModSeq;
        var request = new FetchRequest(items);
        if (changedSince is ulong cs)
        {
            if (!SupportsCondStore) throw new NotSupportedException("服务器不支持 CONDSTORE，不能使用 CHANGEDSINCE。");
            request.ChangedSince = cs;
        }

        var vanished = new List<uint>();
        void OnVanished(object? sender, MessagesVanishedEventArgs e) => vanished.AddRange(e.UniqueIds.Select(u => u.Id));
        folder.MessagesVanished += OnVanished;
        IList<IMessageSummary> summaries;
        try
        {
            summaries = await folder.FetchAsync(new UniqueIdRange(new UniqueId(minUid), new UniqueId(maxUid)), request, ct).ConfigureAwait(false);
        }
        finally
        {
            folder.MessagesVanished -= OnVanished;
        }

        var flags = summaries
            .Where(s => s.UniqueId.IsValid && s.Flags.HasValue && s.UniqueId.Id >= minUid && s.UniqueId.Id <= maxUid)
            .Select(s => new RemoteFlags(s.UniqueId.Id, s.Flags!.Value.HasFlag(MessageFlags.Seen), s.Flags!.Value.HasFlag(MessageFlags.Flagged)))
            .ToList();
        return new FlagFetchResult(flags, vanished);
    }

    public async Task FetchRawMessageAsync(string mailboxName, uint uid, Stream output, CancellationToken ct)
    {
        var folder = await OpenFolderAsync(mailboxName, ct).ConfigureAwait(false);
        try
        {
            await using var input = await folder.GetStreamAsync(new UniqueId(uid), ct).ConfigureAwait(false);
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        catch (MessageNotFoundException)
        {
            throw new RemoteMessageNotFoundException("服务器上已找不到这封邮件（可能已被删除或移到其它文件夹）。");
        }
    }

    private async Task<IMailFolder> OpenFolderAsync(string mailboxName, CancellationToken ct)
    {
        if (_folder != null && _folder.IsOpen && string.Equals(_folder.FullName, mailboxName, StringComparison.Ordinal))
            return _folder;

        IMailFolder folder = mailboxName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) || mailboxName.Equals("Inbox", StringComparison.Ordinal)
            ? _client.Inbox
            : await _client.GetFolderAsync(mailboxName, ct).ConfigureAwait(false);
        await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        _folder = folder;
        return folder;
    }

    private IMailFolder RequireFolder() => _folder ?? throw new InvalidOperationException("请先调用 OpenMailboxAsync。");

    public async ValueTask DisposeAsync()
    {
        if (_owner != null)
        {
            _owner.Dispose();
            return;
        }
        try
        {
            if (_client.IsConnected) await _client.DisconnectAsync(true).ConfigureAwait(false);
        }
        catch { }
        _client.Dispose();
    }
}
