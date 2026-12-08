using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using KeeprawMail.Core.Receiving;

namespace KeeprawMail.Core.Imap;

/// <summary>
/// <see cref="IImapMailSession"/> 的 MailKit 4.18.1 实现。传入的 <see cref="ImapClient"/> 必须已经通过
/// 统一的代理解析与 TokenManager 完成连接和认证（本类不做任何网络配置，因此不会绕过代理）。
/// 同步只取元数据；完整邮件用 BODY.PEEK[] 原样下载，不因阅读或下载改变服务器上的 \Seen。
/// 同步读取用只读模式打开文件夹；用户明确执行的邮件写操作才改用读写模式。
/// </summary>
public sealed class MailKitImapSession : IImapMailSession, IImapIdleSession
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
    public bool SupportsUidPlus => _client.Capabilities.HasFlag(ImapCapabilities.UidPlus);
    public bool SupportsIdle => _client.Capabilities.HasFlag(ImapCapabilities.Idle);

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
                MessageId = NormalizeMessageId(item.Envelope.MessageId),
                InReplyTo = NormalizeMessageId(item.Envelope.InReplyTo),
            });
        }
        return list;
    }

    private static string NormalizeMessageId(string? value) =>
        (value ?? "").Trim().Trim('<', '>').Trim();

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

    public async Task<uint?> AppendMessageAsync(string mailboxName, MimeKit.MimeMessage message, bool seen, CancellationToken ct)
    {
        var folder = await GetFolderAsync(mailboxName, ct).ConfigureAwait(false);
        var uid = await folder.AppendAsync(message, seen ? MessageFlags.Seen : MessageFlags.None, ct).ConfigureAwait(false);
        return uid?.Id;
    }

    public async Task<IReadOnlyList<RemoteMailboxInfo>> ListMailboxesAsync(CancellationToken ct)
    {
        var namespaces = _client.PersonalNamespaces.Count > 0
            ? _client.PersonalNamespaces.ToList()
            : new List<FolderNamespace> { new('/', "") };
        var byName = new Dictionary<string, RemoteMailboxInfo>(StringComparer.Ordinal);
        foreach (var ns in namespaces)
        {
            var folders = await _client.GetFoldersAsync(ns, false, ct).ConfigureAwait(false);
            foreach (var folder in folders)
            {
                if (folder.Attributes.HasFlag(FolderAttributes.NoSelect)) continue;
                byName[folder.FullName] = new RemoteMailboxInfo(folder.FullName, InferRole(folder));
            }
        }
        if (!byName.ContainsKey(_client.Inbox.FullName))
            byName[_client.Inbox.FullName] = new RemoteMailboxInfo(_client.Inbox.FullName, RemoteMailboxRole.Inbox);
        return byName.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static RemoteMailboxRole InferRole(IMailFolder folder)
    {
        var attrs = folder.Attributes;
        if (attrs.HasFlag(FolderAttributes.Inbox) || folder.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) return RemoteMailboxRole.Inbox;
        if (attrs.HasFlag(FolderAttributes.Trash) || IsNamedFolder(folder.FullName, "Trash", "Deleted", "Deleted Items", "Deleted Messages", "[Gmail]/Trash", "已删除")) return RemoteMailboxRole.Trash;
        if (attrs.HasFlag(FolderAttributes.Archive) || IsNamedFolder(folder.FullName, "Archive", "[Gmail]/All Mail", "All Mail", "归档")) return RemoteMailboxRole.Archive;
        if (attrs.HasFlag(FolderAttributes.Sent) || IsNamedFolder(folder.FullName, "Sent", "Sent Items", "Sent Messages", "[Gmail]/Sent Mail", "已发送")) return RemoteMailboxRole.Sent;
        if (attrs.HasFlag(FolderAttributes.Drafts) || IsNamedFolder(folder.FullName, "Drafts", "[Gmail]/Drafts", "草稿")) return RemoteMailboxRole.Drafts;
        if (attrs.HasFlag(FolderAttributes.Junk) || IsNamedFolder(folder.FullName, "Junk", "Spam", "Junk Email", "[Gmail]/Spam", "垃圾邮件")) return RemoteMailboxRole.Junk;
        return RemoteMailboxRole.None;
    }

    private static bool IsNamedFolder(string fullName, params string[] names)
    {
        foreach (var name in names)
        {
            if (fullName.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            var leaf = fullName.Split('/').LastOrDefault() ?? fullName;
            if (leaf.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static List<UniqueId> UniqueIds(IReadOnlyList<uint> uids) =>
        uids.Distinct().OrderBy(u => u).Select(u => new UniqueId(u)).ToList();

    public async Task SetSeenAsync(string mailboxName, IReadOnlyList<uint> uids, bool seen, CancellationToken ct)
    {
        var ids = UniqueIds(uids);
        if (ids.Count == 0) return;
        var folder = await OpenFolderAsync(mailboxName, ct, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (seen) await folder.AddFlagsAsync(ids, MessageFlags.Seen, true, ct).ConfigureAwait(false);
        else await folder.RemoveFlagsAsync(ids, MessageFlags.Seen, true, ct).ConfigureAwait(false);
    }

    public async Task SetFlaggedAsync(string mailboxName, IReadOnlyList<uint> uids, bool flagged, CancellationToken ct)
    {
        var ids = UniqueIds(uids);
        if (ids.Count == 0) return;
        var folder = await OpenFolderAsync(mailboxName, ct, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (flagged) await folder.AddFlagsAsync(ids, MessageFlags.Flagged, true, ct).ConfigureAwait(false);
        else await folder.RemoveFlagsAsync(ids, MessageFlags.Flagged, true, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UidMapping>> MoveMessagesAsync(string sourceMailbox, IReadOnlyList<uint> uids, string destinationMailbox, CancellationToken ct)
    {
        var ids = UniqueIds(uids);
        if (ids.Count == 0) return Array.Empty<UidMapping>();
        if (!SupportsUidPlus)
            throw new NotSupportedException("服务器不支持 UIDPLUS，移动后无法可靠更新本地 UID 索引。");
        var source = await OpenFolderAsync(sourceMailbox, ct, FolderAccess.ReadWrite).ConfigureAwait(false);
        var destination = await GetFolderAsync(destinationMailbox, ct).ConfigureAwait(false);
        var map = await source.MoveToAsync(ids, destination, ct).ConfigureAwait(false);
        var result = new List<UidMapping>(ids.Count);
        foreach (var id in ids)
        {
            if (map.TryGetValue(id, out var destinationId))
                result.Add(new UidMapping(id.Id, destinationId.Id));
        }
        return result;
    }

    public async Task PermanentlyDeleteMessagesAsync(string mailboxName, IReadOnlyList<uint> uids, CancellationToken ct)
    {
        var ids = UniqueIds(uids);
        if (ids.Count == 0) return;
        if (!SupportsUidPlus)
            throw new NotSupportedException("服务器不支持 UIDPLUS，不能只对指定邮件执行 UID EXPUNGE；为避免误删其它邮件，已停止永久删除。");
        var folder = await OpenFolderAsync(mailboxName, ct, FolderAccess.ReadWrite).ConfigureAwait(false);
        await folder.AddFlagsAsync(ids, MessageFlags.Deleted, true, ct).ConfigureAwait(false);
        await folder.ExpungeAsync(ids, ct).ConfigureAwait(false);
    }

    public async Task<IdleMailboxState> OpenMailboxForIdleAsync(string mailboxName, CancellationToken ct)
    {
        if (!SupportsIdle)
            throw new NotSupportedException("服务器不支持 IMAP IDLE。");
        var folder = await OpenFolderAsync(mailboxName, ct).ConfigureAwait(false);
        return new IdleMailboxState(folder.UidNext is UniqueId next && next.Id > 0 ? next.Id - 1 : null);
    }

    public async Task<IdleWaitResult> WaitForMailboxChangeAsync(string mailboxName, TimeSpan maxWait, CancellationToken ct)
    {
        if (!SupportsIdle)
            throw new NotSupportedException("服务器不支持 IMAP IDLE。");
        var folder = await OpenFolderAsync(mailboxName, ct).ConfigureAwait(false);
        var changed = false;
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        done.CancelAfter(maxWait);
        EventHandler<EventArgs> handler = (_, _) =>
        {
            changed = true;
            done.Cancel();
        };
        folder.CountChanged += handler;
        try
        {
            try
            {
                await _client.IdleAsync(done.Token, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && done.IsCancellationRequested)
            {
                // doneToken 是 MailKit 结束 IDLE 的正常信号：超时重新进 IDLE，变化则触发增量同步。
            }
            return changed ? IdleWaitResult.ChangeDetected : IdleWaitResult.TimedOut;
        }
        finally
        {
            folder.CountChanged -= handler;
        }
    }

    private async Task<IMailFolder> GetFolderAsync(string mailboxName, CancellationToken ct)
    {
        return mailboxName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) || mailboxName.Equals("Inbox", StringComparison.Ordinal)
            ? _client.Inbox
            : await _client.GetFolderAsync(mailboxName, ct).ConfigureAwait(false);
    }

    private async Task<IMailFolder> OpenFolderAsync(string mailboxName, CancellationToken ct, FolderAccess access = FolderAccess.ReadOnly)
    {
        if (_folder != null && _folder.IsOpen && string.Equals(_folder.FullName, mailboxName, StringComparison.Ordinal)
            && (_folder.Access == FolderAccess.ReadWrite || _folder.Access == access))
            return _folder;

        IMailFolder folder = await GetFolderAsync(mailboxName, ct).ConfigureAwait(false);
        if (!folder.IsOpen || folder.Access != access)
            await folder.OpenAsync(access, ct).ConfigureAwait(false);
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
