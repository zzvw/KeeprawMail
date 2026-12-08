namespace KeeprawMail.Core.Imap;

/// <summary>打开（EXAMINE）文件夹后服务器报告的状态。</summary>
public sealed record MailboxSnapshot(string MailboxName, uint UidValidity, uint? UidNext, ulong? HighestModSeq, int Count);

/// <summary>一封邮件的元数据（不含正文）。</summary>
public sealed record RemoteMessage(uint Uid, string Subject, string SenderName, string SenderAddress, DateTimeOffset Date, bool IsSeen, bool IsFlagged)
{
    /// <summary>服务器报告的 RFC822.SIZE；服务器未提供时为 0。</summary>
    public long Size { get; init; }

    /// <summary>收件人姓名与邮箱的平铺文本。</summary>
    public string Recipients { get; init; } = "";

    /// <summary>抄送姓名与邮箱的平铺文本。</summary>
    public string Cc { get; init; } = "";

    /// <summary>RFC 5322 Message-ID，不含尖括号；服务器未提供时为空。</summary>
    public string MessageId { get; init; } = "";

    /// <summary>RFC 5322 In-Reply-To 中的第一个 Message-ID，不含尖括号；服务器未提供时为空。</summary>
    public string InReplyTo { get; init; } = "";
}

/// <summary>一封邮件当前的 Flags。</summary>
public sealed record RemoteFlags(uint Uid, bool IsSeen, bool IsFlagged);

/// <summary>Flags 查询结果；<see cref="Vanished"/> 只有启用 QRESYNC 时才可能非空（服务器明确报告已删除的 UID）。</summary>
public sealed record FlagFetchResult(IReadOnlyList<RemoteFlags> Flags, IReadOnlyList<uint> Vanished);

/// <summary>服务器上找不到该 UID（已被删除 / 移动）。</summary>
public sealed class RemoteMessageNotFoundException(string message) : Exception(message);

/// <summary>服务器文件夹的角色。服务器没有 SPECIAL-USE 标记时按常见名称识别。</summary>
public enum RemoteMailboxRole
{
    None = 0,
    Inbox = 1,
    Trash = 2,
    Archive = 3,
    Sent = 4,
    Drafts = 5,
    Junk = 6,
}

/// <summary>服务器文件夹发现结果。Role 是服务器 SPECIAL-USE 标记；服务器没标记时按常见名称识别。</summary>
public sealed record RemoteMailboxInfo(string Name, RemoteMailboxRole Role);

/// <summary>UID MOVE/COPY 后，源 UID 与目标 UID 的对应关系。</summary>
public sealed record UidMapping(uint SourceUid, uint DestinationUid);

/// <summary>
/// 已连接、已认证的 IMAP 会话中同步引擎与完整下载器所需的最小操作集合。
/// 真实实现是 <see cref="MailKitImapSession"/>（MailKit 4.18.1）；测试用可计数的假实现替换。
/// 所有 UID 操作都使用 UID 命令（UID SEARCH / UID FETCH），绝不使用消息序号作为持久化依据。
/// </summary>
public interface IImapMailSession : IAsyncDisposable
{
    /// <summary>底层连接当前仍可用；完整下载遇到失败后可据此决定是否换一条连接继续。</summary>
    bool IsConnected { get; }

    /// <summary>服务器支持 CONDSTORE（RFC 7162），可用 CHANGEDSINCE 只取 Flags 变化。</summary>
    bool SupportsCondStore { get; }

    /// <summary>已启用 QRESYNC（RFC 7162），CHANGEDSINCE 查询还会返回 VANISHED（已删除 UID）。</summary>
    bool SupportsQResync { get; }

    /// <summary>以只读方式（EXAMINE）打开文件夹。之后的 Search / Fetch 都作用于该文件夹。</summary>
    Task<MailboxSnapshot> OpenMailboxAsync(string mailboxName, CancellationToken ct);

    /// <summary>当前文件夹中 UID ≥ <paramref name="minUid"/> 的全部 UID（升序，已去掉 "n:*" 在 n 大于最大 UID 时返回的最大 UID）。</summary>
    Task<IReadOnlyList<uint>> SearchUidsFromAsync(uint minUid, CancellationToken ct);

    /// <summary>当前文件夹全部 UID（UID SEARCH ALL，只返回 UID 列表）。</summary>
    Task<IReadOnlyList<uint>> SearchAllUidsAsync(CancellationToken ct);

    /// <summary>获取指定 UID 的元数据：UID、ENVELOPE、INTERNALDATE、FLAGS、RFC822.SIZE。不下载正文与附件。</summary>
    Task<IReadOnlyList<RemoteMessage>> FetchMetadataAsync(IReadOnlyList<uint> uids, CancellationToken ct);

    /// <summary>获取 UID 区间 [minUid, maxUid] 内邮件的 Flags；<paramref name="changedSince"/> 非空时（需 CONDSTORE）只返回 MODSEQ 更大的邮件。</summary>
    Task<FlagFetchResult> FetchFlagsAsync(uint minUid, uint maxUid, ulong? changedSince, CancellationToken ct);

    /// <summary>
    /// 用 BODY.PEEK[] 把完整 RFC 822 原始邮件（含正文与全部附件）写入 <paramref name="output"/>，不改变 \Seen。
    /// 找不到 UID 时抛出 <see cref="RemoteMessageNotFoundException"/>。
    /// </summary>
    Task FetchRawMessageAsync(string mailboxName, uint uid, Stream output, CancellationToken ct);

    /// <summary>服务器支持 UIDPLUS；移动 / 永久删除必须有它才能可靠维护本地 UID 索引并只清除指定 UID。</summary>
    bool SupportsUidPlus { get; }

    /// <summary>把一封完整邮件追加到服务器文件夹；服务器支持 UIDPLUS 时返回新 UID，否则返回 null。</summary>
    Task<uint?> AppendMessageAsync(string mailboxName, MimeKit.MimeMessage message, bool seen, CancellationToken ct);

    /// <summary>发现服务器文件夹及废纸篓 / 归档角色；用于邮件操作，不影响同步只读路径。</summary>
    Task<IReadOnlyList<RemoteMailboxInfo>> ListMailboxesAsync(CancellationToken ct);

    /// <summary>在同一个读写文件夹会话中用一条 UID STORE 批量设置 \Seen。</summary>
    Task SetSeenAsync(string mailboxName, IReadOnlyList<uint> uids, bool seen, CancellationToken ct);

    /// <summary>在同一个读写文件夹会话中用一条 UID STORE 批量设置 \Flagged。</summary>
    Task SetFlaggedAsync(string mailboxName, IReadOnlyList<uint> uids, bool flagged, CancellationToken ct);

    /// <summary>在同一个读写文件夹会话中用一条 UID MOVE（或服务器等价命令）批量移动邮件，返回 COPYUID 映射。</summary>
    Task<IReadOnlyList<UidMapping>> MoveMessagesAsync(string sourceMailbox, IReadOnlyList<uint> uids, string destinationMailbox, CancellationToken ct);

    /// <summary>永久删除指定 UID：批量加 \Deleted 后用 UID EXPUNGE 只清除这些 UID，不使用可能影响其它邮件的全文件夹 EXPUNGE。</summary>
    Task PermanentlyDeleteMessagesAsync(string mailboxName, IReadOnlyList<uint> uids, CancellationToken ct);
}
