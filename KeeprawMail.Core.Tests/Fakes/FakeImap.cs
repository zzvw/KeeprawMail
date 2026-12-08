using System.Collections.Concurrent;
using KeeprawMail.Core.Imap;

namespace KeeprawMail.Core.Tests.Fakes;

/// <summary>假 IMAP 服务器上的一封邮件。</summary>
public sealed class FakeMessage
{
    public required uint Uid { get; init; }
    public string Subject { get; set; } = "";
    public string SenderName { get; set; } = "Sender";
    public string SenderAddress { get; set; } = "sender@example.test";
    public string Recipients { get; set; } = "test@example.test";
    public string Cc { get; set; } = "";
    public DateTimeOffset Date { get; set; } = DateTimeOffset.UnixEpoch;
    public bool Seen { get; set; }
    public bool Flagged { get; set; }
    public ulong ModSeq { get; set; } = 1;
    public string Body { get; set; } = "";
    /// <summary>完整 RFC 822 原文；为空时由 Body / 元数据生成一封简单邮件。</summary>
    public string? Raw { get; set; }

    public byte[] RawBytes()
    {
        if (Raw != null)
            return System.Text.Encoding.UTF8.GetBytes(Raw.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        var raw = "From: " + SenderName + " <" + SenderAddress + ">\r\n"
            + "To: " + Recipients + "\r\n"
            + (Cc.Length == 0 ? "" : "Cc: " + Cc + "\r\n")
            + "Subject: " + Subject + "\r\n"
            + "Date: " + Date.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "\r\n"
            + "Content-Type: text/html; charset=utf-8\r\n\r\n"
            + Body;
        return System.Text.Encoding.UTF8.GetBytes(raw);
    }
}

/// <summary>假 IMAP 文件夹。</summary>
public sealed class FakeMailbox
{
    public required string Name { get; init; }
    public uint UidValidity { get; set; } = 1;
    public uint UidNext { get; set; } = 1;
    public ulong HighestModSeq { get; set; } = 1;
    public SortedDictionary<uint, FakeMessage> Messages { get; } = new();
    /// <summary>QRESYNC：被删除的 UID 及删除时的 MODSEQ。</summary>
    public List<(uint Uid, ulong ModSeq)> Expunged { get; } = new();

    public FakeMessage Add(string subject, Action<FakeMessage>? configure = null)
    {
        var m = new FakeMessage { Uid = UidNext++, Subject = subject, Date = DateTimeOffset.UnixEpoch.AddDays(UidNext), ModSeq = ++HighestModSeq, Body = $"<p>{subject}</p>" };
        configure?.Invoke(m);
        Messages[m.Uid] = m;
        return m;
    }

    public void SetFlags(uint uid, bool? seen = null, bool? flagged = null)
    {
        var m = Messages[uid];
        if (seen.HasValue) m.Seen = seen.Value;
        if (flagged.HasValue) m.Flagged = flagged.Value;
        m.ModSeq = ++HighestModSeq;
    }

    public void Expunge(uint uid)
    {
        Messages.Remove(uid);
        Expunged.Add((uid, ++HighestModSeq));
    }

    /// <summary>模拟服务器重建文件夹：UIDVALIDITY 变化，UID 重新从 1 分配。</summary>
    public void Recreate(uint newUidValidity, params string[] subjects)
    {
        Messages.Clear();
        Expunged.Clear();
        UidValidity = newUidValidity;
        UidNext = 1;
        foreach (var s in subjects) Add(s);
    }
}

/// <summary>按账号保存文件夹的假服务器，记录每类请求的次数。</summary>
public sealed class FakeImapServer
{
    public ConcurrentDictionary<string, FakeMailbox> Mailboxes { get; } = new(StringComparer.Ordinal);
    public bool CondStore { get; set; }
    public bool QResync { get; set; }

    public int Opens, SearchFrom, SearchAll, MetadataFetches, MetadataMessages, FlagFetches, FlagMessages, BodyFetches, SessionsCreated, PreviewFetches, PreviewMessages, StoreOperations, MoveOperations, ExpungeOperations, MailboxLists;
    public Func<Exception>? OperationFailure { get; set; }
    /// <summary>故障注入：只让 APPEND 失败（LIST / 其它文件夹操作仍正常）。</summary>
    public Func<Exception>? AppendFailure { get; set; }
    /// <summary>测试 SPECIAL-USE 缺失的服务器；关闭后 LIST 只返回 None 角色，名称回退逻辑才会被真正执行。</summary>
    public bool InferRoles { get; set; } = true;
    public List<(string Mailbox, IReadOnlyList<uint> Uids)> PreviewRequests { get; } = new();
    public List<string> OpenOrder { get; } = new();

    /// <summary>故障注入：预览请求抛出的异常（为 null 时正常）。</summary>
    public Func<Exception>? PreviewFailure { get; set; }
    public long AttachmentBytesDownloaded;
    public List<(uint Min, uint Max, ulong? ChangedSince)> FlagRequests { get; } = new();
    public List<IReadOnlyList<uint>> MetadataRequests { get; } = new();

    /// <summary>故障注入：第 N 次（从 1 开始）元数据请求抛出网络异常。</summary>
    public int FailMetadataFetchNumber { get; set; }

    /// <summary>故障注入：正文下载抛出的异常（为 null 时正常）。</summary>
    public Func<Exception>? BodyFailure { get; set; }

    /// <summary>正文下载人为延迟（用于并发合并测试）。</summary>
    public TaskCompletionSource? BodyGate { get; set; }

    public FakeMailbox Mailbox(string name)
    {
        return Mailboxes.GetOrAdd(name, n => new FakeMailbox { Name = n });
    }

    public void ResetCounters()
    {
        Opens = SearchFrom = SearchAll = MetadataFetches = MetadataMessages = FlagFetches = FlagMessages = BodyFetches = SessionsCreated = PreviewFetches = PreviewMessages = 0;
        lock (PreviewRequests) PreviewRequests.Clear();
        AttachmentBytesDownloaded = 0;
        FlagRequests.Clear();
        MetadataRequests.Clear();
    }

    public int TotalRequests => Opens + SearchFrom + SearchAll + MetadataFetches + FlagFetches + BodyFetches;

    public FakeImapSession CreateSession()
    {
        Interlocked.Increment(ref SessionsCreated);
        return new FakeImapSession(this);
    }
}

public sealed class FakeImapSession : IImapMailSession
{
    private readonly FakeImapServer _server;
    private FakeMailbox? _open;

    public FakeImapSession(FakeImapServer server) => _server = server;

    public bool IsConnected => true;
    public bool SupportsCondStore => _server.CondStore || _server.QResync;
    public bool SupportsQResync => _server.QResync;
    public bool Disposed { get; private set; }

    public Task<MailboxSnapshot> OpenMailboxAsync(string mailboxName, CancellationToken ct)
    {
        Interlocked.Increment(ref _server.Opens);
        lock (_server.OpenOrder) _server.OpenOrder.Add(mailboxName);
        if (!_server.Mailboxes.TryGetValue(mailboxName, out var mb))
            throw new IOException($"NO [NONEXISTENT] {mailboxName}");
        _open = mb;
        lock (mb)
            return Task.FromResult(new MailboxSnapshot(mb.Name, mb.UidValidity, mb.UidNext, SupportsCondStore ? mb.HighestModSeq : null, mb.Messages.Count));
    }

    public Task<IReadOnlyList<uint>> SearchUidsFromAsync(uint minUid, CancellationToken ct)
    {
        Interlocked.Increment(ref _server.SearchFrom);
        var mb = _open!;
        lock (mb)
        {
            IReadOnlyList<uint> r = mb.Messages.Keys.Where(u => u >= minUid).ToList();
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<uint>> SearchAllUidsAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _server.SearchAll);
        var mb = _open!;
        lock (mb)
        {
            IReadOnlyList<uint> r = mb.Messages.Keys.ToList();
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<RemoteMessage>> FetchMetadataAsync(IReadOnlyList<uint> uids, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref _server.MetadataFetches);
        lock (_server.MetadataRequests) _server.MetadataRequests.Add(uids.ToList());
        if (_server.FailMetadataFetchNumber == n)
            throw new IOException("connection reset by peer (injected)");
        var mb = _open!;
        lock (mb)
        {
            IReadOnlyList<RemoteMessage> r = uids.Where(mb.Messages.ContainsKey).Select(u => mb.Messages[u])
                .Select(m => new RemoteMessage(m.Uid, m.Subject, m.SenderName, m.SenderAddress, m.Date, m.Seen, m.Flagged) { Size = m.RawBytes().LongLength, Recipients = m.Recipients, Cc = m.Cc }).ToList();
            Interlocked.Add(ref _server.MetadataMessages, r.Count);
            return Task.FromResult(r);
        }
    }

    public Task<FlagFetchResult> FetchFlagsAsync(uint minUid, uint maxUid, ulong? changedSince, CancellationToken ct)
    {
        Interlocked.Increment(ref _server.FlagFetches);
        lock (_server.FlagRequests) _server.FlagRequests.Add((minUid, maxUid, changedSince));
        if (changedSince.HasValue && !SupportsCondStore) throw new NotSupportedException("no CONDSTORE");
        var mb = _open!;
        lock (mb)
        {
            var flags = mb.Messages.Values.Where(m => m.Uid >= minUid && m.Uid <= maxUid && (changedSince is null || m.ModSeq > changedSince))
                .Select(m => new RemoteFlags(m.Uid, m.Seen, m.Flagged)).ToList();
            var vanished = SupportsQResync && changedSince.HasValue
                ? mb.Expunged.Where(e => e.ModSeq > changedSince && e.Uid >= minUid && e.Uid <= maxUid).Select(e => e.Uid).ToList()
                : new List<uint>();
            Interlocked.Add(ref _server.FlagMessages, flags.Count);
            return Task.FromResult(new FlagFetchResult(flags, vanished));
        }
    }

    public async Task FetchRawMessageAsync(string mailboxName, uint uid, Stream output, CancellationToken ct)
    {
        Interlocked.Increment(ref _server.BodyFetches);
        if (_server.BodyFailure is { } fail) throw fail();
        if (!_server.Mailboxes.TryGetValue(mailboxName, out var mb)) throw new IOException("no mailbox");
        FakeMessage? m;
        lock (mb) mb.Messages.TryGetValue(uid, out m);
        if (m == null) throw new RemoteMessageNotFoundException("服务器上已找不到这封邮件");
        await output.WriteAsync(m.RawBytes(), ct).ConfigureAwait(false);
    }

    public bool SupportsUidPlus => true;

    public async Task<uint?> AppendMessageAsync(string mailboxName, MimeKit.MimeMessage message, bool seen, CancellationToken ct)
    {
        if (_server.OperationFailure is { } fail) throw fail();
        if (_server.AppendFailure is { } appendFail) throw appendFail();
        var mb = Mailbox(mailboxName);
        using var ms = new MemoryStream();
        await message.WriteToAsync(ms, ct).ConfigureAwait(false);
        var raw = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        var from = message.From.Mailboxes.FirstOrDefault();
        lock (mb)
        {
            var m = new FakeMessage
            {
                Uid = mb.UidNext++,
                Subject = message.Subject ?? "",
                SenderName = from?.Name ?? "",
                SenderAddress = from?.Address ?? "",
                Recipients = message.To.ToString(),
                Cc = message.Cc.ToString(),
                Date = message.Date,
                Seen = seen,
                ModSeq = ++mb.HighestModSeq,
                Raw = raw,
            };
            mb.Messages[m.Uid] = m;
            return m.Uid;
        }
    }

    public Task<IReadOnlyList<RemoteMailboxInfo>> ListMailboxesAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _server.MailboxLists);
        if (_server.OperationFailure is { } fail) throw fail();
        IReadOnlyList<RemoteMailboxInfo> result = _server.Mailboxes.Values.Select(mb => new RemoteMailboxInfo(mb.Name, InferRole(mb.Name))).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return Task.FromResult(result);
    }

    private RemoteMailboxRole InferRole(string name)
    {
        if (!_server.InferRoles) return RemoteMailboxRole.None;
        if (name.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) return RemoteMailboxRole.Inbox;
        if (name.Equals("Trash", StringComparison.OrdinalIgnoreCase) || name.Equals("Deleted Items", StringComparison.OrdinalIgnoreCase) || name.Equals("Deleted Messages", StringComparison.OrdinalIgnoreCase) || name.Equals("[Gmail]/Trash", StringComparison.OrdinalIgnoreCase)) return RemoteMailboxRole.Trash;
        if (name.Equals("Archive", StringComparison.OrdinalIgnoreCase) || name.Equals("[Gmail]/All Mail", StringComparison.OrdinalIgnoreCase) || name.Equals("All Mail", StringComparison.OrdinalIgnoreCase)) return RemoteMailboxRole.Archive;
        if (name.Equals("Sent", StringComparison.OrdinalIgnoreCase) || name.Equals("Sent Items", StringComparison.OrdinalIgnoreCase) || name.Equals("[Gmail]/Sent Mail", StringComparison.OrdinalIgnoreCase)) return RemoteMailboxRole.Sent;
        if (name.Equals("Drafts", StringComparison.OrdinalIgnoreCase) || name.Equals("[Gmail]/Drafts", StringComparison.OrdinalIgnoreCase)) return RemoteMailboxRole.Drafts;
        if (name.Equals("Junk", StringComparison.OrdinalIgnoreCase) || name.Equals("Spam", StringComparison.OrdinalIgnoreCase) || name.Equals("[Gmail]/Spam", StringComparison.OrdinalIgnoreCase)) return RemoteMailboxRole.Junk;
        return RemoteMailboxRole.None;
    }

    private FakeMailbox Mailbox(string name) => _server.Mailboxes.TryGetValue(name, out var mb) ? mb : throw new IOException($"NO [NONEXISTENT] {name}");

    public Task SetSeenAsync(string mailboxName, IReadOnlyList<uint> uids, bool seen, CancellationToken ct)
    {
        Interlocked.Increment(ref _server.StoreOperations);
        if (_server.OperationFailure is { } fail) throw fail();
        var mb = Mailbox(mailboxName);
        lock (mb) foreach (var uid in uids) if (mb.Messages.TryGetValue(uid, out var m)) m.Seen = seen;
        return Task.CompletedTask;
    }

    public Task SetFlaggedAsync(string mailboxName, IReadOnlyList<uint> uids, bool flagged, CancellationToken ct)
    {
        Interlocked.Increment(ref _server.StoreOperations);
        if (_server.OperationFailure is { } fail) throw fail();
        var mb = Mailbox(mailboxName);
        lock (mb) foreach (var uid in uids) if (mb.Messages.TryGetValue(uid, out var m)) m.Flagged = flagged;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UidMapping>> MoveMessagesAsync(string sourceMailbox, IReadOnlyList<uint> uids, string destinationMailbox, CancellationToken ct)
    {
        Interlocked.Increment(ref _server.MoveOperations);
        if (_server.OperationFailure is { } fail) throw fail();
        var source = Mailbox(sourceMailbox);
        var destination = Mailbox(destinationMailbox);
        var mappings = new List<UidMapping>();
        lock (source)
        lock (destination)
        {
            foreach (var uid in uids.Distinct().OrderBy(u => u))
            {
                if (!source.Messages.Remove(uid, out var m)) continue;
                var copy = new FakeMessage
                {
                    Uid = destination.UidNext++, Subject = m.Subject, SenderName = m.SenderName, SenderAddress = m.SenderAddress,
                    Recipients = m.Recipients, Cc = m.Cc, Date = m.Date, Seen = m.Seen, Flagged = m.Flagged,
                    ModSeq = ++destination.HighestModSeq, Body = m.Body, Raw = m.Raw,
                };
                destination.Messages[copy.Uid] = copy;
                mappings.Add(new UidMapping(uid, copy.Uid));
            }
        }
        return Task.FromResult<IReadOnlyList<UidMapping>>(mappings);
    }

    public Task PermanentlyDeleteMessagesAsync(string mailboxName, IReadOnlyList<uint> uids, CancellationToken ct)
    {
        Interlocked.Increment(ref _server.ExpungeOperations);
        if (_server.OperationFailure is { } fail) throw fail();
        var mb = Mailbox(mailboxName);
        lock (mb) foreach (var uid in uids) mb.Expunge(uid);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
