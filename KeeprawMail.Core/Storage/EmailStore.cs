using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Storage;

/// <summary>Emails 表的一行（与 UI 模型解耦）。</summary>
public sealed record StoredEmail
{
    public string Id { get; init; } = "";
    public string Subject { get; init; } = "";
    public string SenderName { get; init; } = "";
    public string SenderAddress { get; init; } = "";
    /// <summary>收件人姓名与邮箱的平铺文本（多个用逗号分隔）。</summary>
    public string Recipients { get; init; } = "";
    /// <summary>抄送姓名与邮箱的平铺文本（多个用逗号分隔）。</summary>
    public string Cc { get; init; } = "";
    public DateTimeOffset Date { get; init; }
    public string Snippet { get; init; } = "";
    public string BodyLocalPath { get; init; } = "";
    public bool IsRead { get; init; }
    public string Mailbox { get; init; } = "Inbox";
    public string AccountId { get; init; } = "";
    public bool IsStarred { get; init; }

    /// <summary>IMAP UID（UIDVALIDITY 范围内唯一）。为 null 时从 <see cref="Id"/> 解析（旧数据）。</summary>
    public uint? ImapUid { get; init; }

    /// <summary>列表摘要状态（兼容旧结构版本 4 的字段）。摘要由本地完整 .eml 生成。</summary>
    public PreviewState PreviewState { get; init; } = PreviewState.Pending;

    public int PreviewAttempts { get; init; }
    public string? PreviewNextRetryAt { get; init; }
    public int PreviewAlgo { get; init; }
    public string? PreviewDiag { get; init; }

    /// <summary>服务器声明的 RFC822.SIZE；完整下载后同一字段保存实际 .eml 字节数。</summary>
    public long BodySize { get; init; }

    /// <summary>原始 .eml 下载状态。</summary>
    public MailDownloadState BodyState { get; init; } = MailDownloadState.Pending;

    /// <summary>最近一次完整下载失败的用户可读原因（不含邮件内容）。</summary>
    public string BodyError { get; init; } = "";

    /// <summary>从 .eml / mbox 导入的本地邮件：不参与服务器 UID 核对与删除。</summary>
    public bool IsLocal { get; init; }

    /// <summary>本地完整 .eml 是否含可保存附件；未完成下载前为 false。</summary>
    public bool HasAttachment { get; init; }

    /// <summary>RFC 5322 Message-ID，不含尖括号。用于会话归并，不作为同步身份。</summary>
    public string MessageId { get; init; } = "";

    /// <summary>In-Reply-To 中的第一个 Message-ID，不含尖括号。</summary>
    public string InReplyTo { get; init; } = "";

    /// <summary>References 中的 Message-ID，空格分隔且不含尖括号。</summary>
    public string References { get; init; } = "";

    /// <summary>本地 .eml 附件 / 回信头解析版本；0 表示升级后尚未回本机文件补解析。</summary>
    public int LocalParseVersion { get; init; }

    /// <summary>搜索时命中处的上下文（不写入数据库）。</summary>
    public string SearchContext { get; init; } = "";
    /// <summary>搜索上下文中的命中范围（UTF-16 字符偏移；不写入数据库）。</summary>
    public IReadOnlyList<KeeprawMail.Core.Search.SearchHighlight> SearchHighlights { get; init; } = Array.Empty<KeeprawMail.Core.Search.SearchHighlight>();
    /// <summary>本次搜索命中的字段名（subject/from/to/cc/body/filename；不写入数据库）。</summary>
    public IReadOnlyList<string> SearchHitFields { get; init; } = Array.Empty<string>();
}

/// <summary>原始 .eml 下载状态（Emails.BodyState，INTEGER）。</summary>
public enum MailDownloadState
{
    /// <summary>尚未完整下载。</summary>
    Pending = 0,
    /// <summary>本地已有完整 .eml。</summary>
    Complete = 1,
    /// <summary>按当前账号策略暂不下载（时间范围或大小限制）。</summary>
    Skipped = 2,
    /// <summary>最近一次下载失败，之后可继续从未完成位置继续。</summary>
    Failed = 3,
}

/// <summary>
/// 列表摘要预览状态（Emails.PreviewState，INTEGER）。不用空字符串表示状态：
/// Snippet 为空既可能是“还没取”，也可能是“没有文本”，两者必须区分。
/// </summary>
public enum PreviewState
{
    /// <summary>尚未生成预览（新同步的邮件）。</summary>
    Pending = 0,
    /// <summary>Snippet 是有效的纯文本摘要。不会再次获取。</summary>
    Ready = 1,
    /// <summary>
    /// 确实没有可预览的文本：BODYSTRUCTURE 中没有文本正文部分（只有附件等），或文本部分已完整读完但没有文字。
    /// 当前预览算法下不再重试（PreviewAlgo 记录产生它的算法版本，算法升级时可有选择地重新尝试）。
    /// </summary>
    NoText = 2,
    /// <summary>获取失败；按 PreviewNextRetryAt 退避后重试。</summary>
    Failed = 3,
    /// <summary>
    /// 旧版有界预览没有取得可用摘要（历史状态；新版摘要直接来自完整 .eml）。
    /// 与 NoText 区分：列表显示“打开邮件查看内容”，打开后由完整正文生成摘要；当前算法下不自动重试（结果不会变）。
    /// </summary>
    Unavailable = 4,
}

/// <summary>列表预览算法版本（Emails.PreviewAlgo）。</summary>
public static class PreviewAlgorithm
{
    /// <summary>
    /// 0：结构版本 5 之前写入的预览状态（PR3 第一版算法，或 v4 迁移回填）；
    /// 1：当前算法（alternative 中纯文本无用时改读 html、有状态 HTML 扫描、NoText / Unavailable 区分、脱敏诊断）。
    /// 写入 Ready / NoText / Unavailable 时记录当前版本；迁移只重置旧版本写入的 NoText，因此每行最多重新尝试一次。
    /// </summary>
    public const int Current = 1;
}

/// <summary>
/// 邮件表结构与读写。
/// FTS5（外部内容表）由触发器维护：插入 / 删除 / 更新可搜索字段时同步。
/// 保存使用 UPSERT（ON CONFLICT DO UPDATE）而不是 INSERT OR REPLACE：
/// REPLACE 的隐式删除在 recursive_triggers 关闭时不会触发删除触发器，会让 FTS 残留旧条目。
/// </summary>
public static class MailStoreSchema
{
    /// <summary>
    /// 当前结构版本（PRAGMA user_version）。
    ///  * 2：重建一次 FTS，清除历史 REPLACE 留下的残留；
    ///  * 3：Emails 增加 ImapUid 列（从旧 Id 回填）与 (AccountId, Mailbox, ImapUid) 索引，新增 MailboxSyncState 表；
    ///  * 4：Emails 增加列表预览状态列 PreviewState / PreviewAttempts / PreviewNextRetryAt（只在从 &lt; 4 升级时回填一次：
    ///       已有摘要 ⇒ Ready；已缓存正文但摘要为空 ⇒ NoText；其余 ⇒ Pending）；
    ///  * 5：Emails 增加 PreviewAlgo（产生当前预览状态的算法版本）与 PreviewDiag（脱敏诊断），PreviewState 新增 4 Unavailable；
    ///       只在从 &lt; 5 升级时执行一次（与 user_version 同一事务）：旧算法写入的、没有正文缓存的 NoText 重置为 Pending（重新预览一次），
    ///       旧的 Failed 清除退避立即重试；有正文缓存的旧 NoText 保持原状，由预览任务从本地缓存零网络重新生成摘要（PreviewAlgo &lt; 当前版本的行，只做一次）。
    ///  * 6：Emails 增加 BodySize / BodyState / BodyError。升级到 v6 时清空旧的 .html 正文缓存路径引用（文件本身不删除），
    ///       因为那些文件只含提取后的 HTML，不是可重建索引的原始邮件；已有 Snippet 保留，完整 .eml 下载后会重新生成。
    ///  * 7：Emails 增加 Recipients / Cc，新增完整正文搜索文档表、FTS 表与后台索引队列；已有邮件入队重建索引。
    ///  * 8：Emails 增加 IsLocal，标记从 .eml / mbox 导入、没有服务器 UID 语义的本地邮件，同步核对与删除不会碰这些行。
    ///  * 9：新增 Mailboxes 文件夹目录表，保存服务器可选中文件夹与 SPECIAL-USE 角色；从已有 Emails 的文件夹名回填。
    ///  * 10：Accounts 增加 DisplayName / Signature；新增持久化发件箱 OutgoingMessages 与写信草稿映射 ComposeDrafts。
    ///  * 11：Emails 增加 HasAttachment / MessageId / InReplyTo / ReferencesText / LocalParseVersion，用于附件标记与会话归并；只新增列，不回填或删除邮件。
    ///  * 12：新增外部主体 / 权限授权 / 网络授权表（插件与 MCP 共用）。只新增表，默认没有任何主体和授权。
    ///  * 13：新增插件安装实例与插件非秘密设置表。只新增表，默认没有插件。
    /// 每一步都是幂等的（IF NOT EXISTS / 列存在检查 / 只回填 NULL），重复执行不会删除任何账号、邮件、正文缓存或凭据。
    /// </summary>
    public const int SchemaVersion = 13;

    public const string EmailsTableSql = @"
        CREATE TABLE IF NOT EXISTS Emails (
            Id TEXT PRIMARY KEY,
            Subject TEXT,
            SenderName TEXT,
            SenderAddress TEXT,
            Date TEXT,
            Snippet TEXT,
            BodyLocalPath TEXT,
            IsRead INTEGER,
            Mailbox TEXT,
            AccountId TEXT,
            IsStarred INTEGER DEFAULT 0,
            ImapUid INTEGER,
            PreviewState INTEGER NOT NULL DEFAULT 0,
            PreviewAttempts INTEGER NOT NULL DEFAULT 0,
            PreviewNextRetryAt TEXT,
            PreviewAlgo INTEGER NOT NULL DEFAULT 0,
            PreviewDiag TEXT,
            BodySize INTEGER NOT NULL DEFAULT 0,
            BodyState INTEGER NOT NULL DEFAULT 0,
            BodyError TEXT,
            Recipients TEXT,
            Cc TEXT,
            IsLocal INTEGER NOT NULL DEFAULT 0,
            HasAttachment INTEGER NOT NULL DEFAULT 0,
            MessageId TEXT,
            InReplyTo TEXT,
            ReferencesText TEXT,
            LocalParseVersion INTEGER NOT NULL DEFAULT 0,
            FOREIGN KEY(AccountId) REFERENCES Accounts(Id)
        );";

    /// <summary>完整正文搜索的文档表。正文原文只用于本地索引与命中上下文；索引列保存已经 CJK 二字切分后的文本。</summary>
    public const string SearchDocumentsTableSql = @"
        CREATE TABLE IF NOT EXISTS EmailSearchDocuments (
            EmailId TEXT PRIMARY KEY,
            SubjectIndex TEXT NOT NULL,
            SenderIndex TEXT NOT NULL,
            RecipientIndex TEXT NOT NULL,
            CcIndex TEXT NOT NULL,
            BodyIndex TEXT NOT NULL,
            AttachmentIndex TEXT NOT NULL,
            BodyText TEXT NOT NULL,
            AttachmentNames TEXT NOT NULL,
            RecipientText TEXT NOT NULL,
            CcText TEXT NOT NULL,
            HasAttachment INTEGER NOT NULL DEFAULT 0,
            MetadataKey TEXT NOT NULL,
            BodyKey TEXT NOT NULL,
            IndexedAt TEXT NOT NULL,
            FOREIGN KEY(EmailId) REFERENCES Emails(Id) ON DELETE CASCADE
        );";

    public const string SearchFtsSql = @"
        CREATE VIRTUAL TABLE IF NOT EXISTS EmailSearchDocuments_FTS USING fts5(
            SubjectIndex, SenderIndex, RecipientIndex, CcIndex, BodyIndex, AttachmentIndex,
            content='EmailSearchDocuments', content_rowid='rowid'
        );";

    private const string SearchInsertTriggerSql = @"
        CREATE TRIGGER IF NOT EXISTS EmailSearchDocuments_ai AFTER INSERT ON EmailSearchDocuments BEGIN
            INSERT INTO EmailSearchDocuments_FTS(rowid, SubjectIndex, SenderIndex, RecipientIndex, CcIndex, BodyIndex, AttachmentIndex)
            VALUES (new.rowid, new.SubjectIndex, new.SenderIndex, new.RecipientIndex, new.CcIndex, new.BodyIndex, new.AttachmentIndex);
        END;";

    private const string SearchDeleteTriggerSql = @"
        CREATE TRIGGER IF NOT EXISTS EmailSearchDocuments_ad AFTER DELETE ON EmailSearchDocuments BEGIN
            INSERT INTO EmailSearchDocuments_FTS(EmailSearchDocuments_FTS, rowid, SubjectIndex, SenderIndex, RecipientIndex, CcIndex, BodyIndex, AttachmentIndex)
            VALUES('delete', old.rowid, old.SubjectIndex, old.SenderIndex, old.RecipientIndex, old.CcIndex, old.BodyIndex, old.AttachmentIndex);
        END;";

    private const string SearchUpdateTriggerSql = @"
        CREATE TRIGGER IF NOT EXISTS EmailSearchDocuments_au AFTER UPDATE OF SubjectIndex, SenderIndex, RecipientIndex, CcIndex, BodyIndex, AttachmentIndex ON EmailSearchDocuments BEGIN
            INSERT INTO EmailSearchDocuments_FTS(EmailSearchDocuments_FTS, rowid, SubjectIndex, SenderIndex, RecipientIndex, CcIndex, BodyIndex, AttachmentIndex)
            VALUES('delete', old.rowid, old.SubjectIndex, old.SenderIndex, old.RecipientIndex, old.CcIndex, old.BodyIndex, old.AttachmentIndex);
            INSERT INTO EmailSearchDocuments_FTS(rowid, SubjectIndex, SenderIndex, RecipientIndex, CcIndex, BodyIndex, AttachmentIndex)
            VALUES (new.rowid, new.SubjectIndex, new.SenderIndex, new.RecipientIndex, new.CcIndex, new.BodyIndex, new.AttachmentIndex);
        END;";

    /// <summary>等待进入完整正文索引的邮件。索引器成功一封删一行，重建期间搜索仍可用但结果可能不全。</summary>
    public const string SearchIndexQueueTableSql = @"
        CREATE TABLE IF NOT EXISTS EmailSearchIndexQueue (
            EmailId TEXT PRIMARY KEY,
            QueuedAt TEXT NOT NULL,
            QueueVersion INTEGER NOT NULL DEFAULT 0,
            LastError TEXT
        );";

    private const string QueueInsertTriggerSql = @"
        CREATE TRIGGER IF NOT EXISTS Emails_search_queue_ai AFTER INSERT ON Emails BEGIN
            INSERT INTO EmailSearchIndexQueue(EmailId, QueuedAt, QueueVersion, LastError)
            SELECT new.Id, strftime('%Y-%m-%dT%H:%M:%fZ','now'), 0, NULL WHERE NOT EXISTS (SELECT 1 FROM EmailSearchIndexQueue WHERE EmailId = new.Id);
            UPDATE EmailSearchIndexQueue SET QueuedAt = strftime('%Y-%m-%dT%H:%M:%fZ','now'), QueueVersion = QueueVersion + 1, LastError = NULL WHERE EmailId = new.Id;
        END;";

    private const string QueueUpdateTriggerSql = @"
        CREATE TRIGGER IF NOT EXISTS Emails_search_queue_au AFTER UPDATE OF Subject, SenderName, SenderAddress, Recipients, Cc, Snippet, BodyLocalPath, BodySize, BodyState ON Emails BEGIN
            INSERT INTO EmailSearchIndexQueue(EmailId, QueuedAt, QueueVersion, LastError)
            SELECT new.Id, strftime('%Y-%m-%dT%H:%M:%fZ','now'), 0, NULL WHERE NOT EXISTS (SELECT 1 FROM EmailSearchIndexQueue WHERE EmailId = new.Id);
            UPDATE EmailSearchIndexQueue SET QueuedAt = strftime('%Y-%m-%dT%H:%M:%fZ','now'), QueueVersion = QueueVersion + 1, LastError = NULL WHERE EmailId = new.Id;
        END;";

    private const string QueueDeleteTriggerSql = @"
        CREATE TRIGGER IF NOT EXISTS Emails_search_queue_ad AFTER DELETE ON Emails BEGIN
            DELETE FROM EmailSearchIndexQueue WHERE EmailId = old.Id;
            DELETE FROM EmailSearchDocuments WHERE EmailId = old.Id;
        END;";

    public const string PendingCleanupTableSql = @"
        CREATE TABLE IF NOT EXISTS PendingCleanup (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            AccountId TEXT NOT NULL,
            Kind TEXT NOT NULL,
            Target TEXT NOT NULL,
            CreatedAt TEXT NOT NULL
        );";

    /// <summary>插件 / MCP 外部主体。Enabled 默认 0；主体不存在或停用时所有能力都必须拒绝。</summary>
    public const string ExternalPrincipalsTableSql = @"
        CREATE TABLE IF NOT EXISTS ExternalPrincipals (
            Type TEXT NOT NULL,
            Id TEXT NOT NULL,
            DisplayName TEXT NOT NULL,
            Enabled INTEGER NOT NULL DEFAULT 0,
            CreatedAt TEXT NOT NULL,
            PRIMARY KEY(Type, Id)
        );";

    /// <summary>外部主体授权。AccountId 为 NULL 表示所有账号（包括以后添加）；否则只代表一个明确账号。</summary>
    public const string ExternalPermissionGrantsTableSql = @"
        CREATE TABLE IF NOT EXISTS ExternalPermissionGrants (
            PrincipalType TEXT NOT NULL,
            PrincipalId TEXT NOT NULL,
            Capability TEXT NOT NULL,
            AccountId TEXT,
            CreatedAt TEXT NOT NULL,
            FOREIGN KEY(PrincipalType, PrincipalId) REFERENCES ExternalPrincipals(Type, Id)
        );";

    /// <summary>插件安装实例。Id 与 ExternalPrincipals 中 Type='plugin' 的主体 id 相同。</summary>
    public const string PluginInstallationsTableSql = @"
        CREATE TABLE IF NOT EXISTS PluginInstallations (
            Id TEXT PRIMARY KEY,
            ManifestId TEXT NOT NULL,
            Name TEXT NOT NULL,
            Version TEXT NOT NULL,
            PackageHash TEXT NOT NULL,
            InstallPath TEXT NOT NULL,
            Status TEXT NOT NULL,
            LastError TEXT,
            ManifestJson TEXT NOT NULL,
            CreatedAt TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL
        );";

    /// <summary>插件非秘密设置。secret 类型只保存空字符串和 IsSecret=1 标记，秘密原值永远不进 SQLite。</summary>
    public const string PluginSettingsTableSql = @"
        CREATE TABLE IF NOT EXISTS PluginSettings (
            InstallationId TEXT NOT NULL,
            Key TEXT NOT NULL,
            Value TEXT NOT NULL,
            IsSecret INTEGER NOT NULL DEFAULT 0,
            UpdatedAt TEXT NOT NULL,
            PRIMARY KEY(InstallationId, Key),
            FOREIGN KEY(InstallationId) REFERENCES PluginInstallations(Id)
        );";

    /// <summary>network.fetch 的精确 URL 授权。第一版 MCP 不使用；插件宿主与 MCP 共用同一套表。</summary>
    public const string ExternalNetworkGrantsTableSql = @"
        CREATE TABLE IF NOT EXISTS ExternalNetworkGrants (
            PrincipalType TEXT NOT NULL,
            PrincipalId TEXT NOT NULL,
            NormalizedUrl TEXT NOT NULL,
            CreatedAt TEXT NOT NULL,
            PRIMARY KEY(PrincipalType, PrincipalId, NormalizedUrl),
            FOREIGN KEY(PrincipalType, PrincipalId) REFERENCES ExternalPrincipals(Type, Id)
        );";

    /// <summary>
    /// 每账号、每文件夹的同步状态。UIDVALIDITY 与 UID 都是 32 位无符号整数，存 INTEGER（64 位有符号）不会丢精度；
    /// MODSEQ 是 63 位无符号整数（RFC 7162），以十进制 TEXT 保存，读写都按 ulong 解析，彻底避免精度问题。
    /// MailboxName 是服务器返回的完整名称，按 BINARY 比较（不做大小写折叠、不做分割）。
    /// </summary>
    public const string MailboxSyncStateTableSql = @"
        CREATE TABLE IF NOT EXISTS MailboxSyncState (
            AccountId TEXT NOT NULL,
            MailboxName TEXT NOT NULL,
            UidValidity INTEGER NOT NULL,
            LastProcessedUid INTEGER NOT NULL DEFAULT 0,
            HighestModSeq TEXT,
            LastSuccessfulSyncAt TEXT,
            LastFullReconcileAt TEXT,
            PRIMARY KEY (AccountId, MailboxName),
            FOREIGN KEY(AccountId) REFERENCES Accounts(Id)
        );";

    /// <summary>服务器文件夹目录。Role 保存 SPECIAL-USE 对应的角色；自定义文件夹为 None。</summary>
    public const string MailboxesTableSql = @"
        CREATE TABLE IF NOT EXISTS Mailboxes (
            AccountId TEXT NOT NULL,
            Name TEXT NOT NULL,
            Role INTEGER NOT NULL DEFAULT 0,
            Selectable INTEGER NOT NULL DEFAULT 1,
            PRIMARY KEY (AccountId, Name),
            FOREIGN KEY(AccountId) REFERENCES Accounts(Id)
        );";


    /// <summary>本地持久化发件箱。邮件本身保存为数据目录里的标准 .eml，数据库只保存状态、收件人、主题与文件路径。</summary>
    public const string OutgoingMessagesTableSql = @"
        CREATE TABLE IF NOT EXISTS OutgoingMessages (
            Id TEXT PRIMARY KEY,
            AccountId TEXT NOT NULL,
            MimePath TEXT NOT NULL,
            ToText TEXT NOT NULL,
            CcText TEXT NOT NULL,
            Subject TEXT NOT NULL,
            State INTEGER NOT NULL,
            Error TEXT,
            SmtpDone INTEGER NOT NULL DEFAULT 0,
            AppendDone INTEGER NOT NULL DEFAULT 0,
            SentMailbox TEXT,
            CreatedAt TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL,
            FOREIGN KEY(AccountId) REFERENCES Accounts(Id)
        );";

    /// <summary>本地写信草稿与服务器草稿 UID 的映射。草稿正文保存为标准 .eml，服务器草稿经普通文件夹同步进入邮件列表。</summary>
    public const string ComposeDraftsTableSql = @"
        CREATE TABLE IF NOT EXISTS ComposeDrafts (
            Id TEXT PRIMARY KEY,
            AccountId TEXT NOT NULL,
            ServerMailbox TEXT,
            ServerUid INTEGER,
            MimePath TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL,
            FOREIGN KEY(AccountId) REFERENCES Accounts(Id)
        );";

    private const string UidIndexSql = "CREATE INDEX IF NOT EXISTS IX_Emails_Account_Mailbox_Uid ON Emails(AccountId, Mailbox, ImapUid);";

    /// <summary>
    /// 旧数据回填 ImapUid：Id 必须严格等于 AccountId || '|' || Mailbox || '|' || 十进制 UID，且 UID 在 uint32 范围内。
    /// 不符合格式的行保持 NULL（同步时视为本地陈旧行，由基线核对处理），不会被误解析。
    /// </summary>
    private const string BackfillUidSql = @"
        UPDATE Emails SET ImapUid = CAST(substr(Id, length(AccountId) + length(Mailbox) + 3) AS INTEGER)
        WHERE ImapUid IS NULL
          AND AccountId IS NOT NULL AND Mailbox IS NOT NULL
          AND substr(Id, 1, length(AccountId) + length(Mailbox) + 2) = AccountId || '|' || Mailbox || '|'
          AND length(substr(Id, length(AccountId) + length(Mailbox) + 3)) BETWEEN 1 AND 10
          AND substr(Id, length(AccountId) + length(Mailbox) + 3) NOT GLOB '*[^0-9]*'
          AND CAST(substr(Id, length(AccountId) + length(Mailbox) + 3) AS INTEGER) BETWEEN 1 AND 4294967295;";

    /// <summary>
    /// v4 回填：只改 PreviewState（不改 Snippet，因此不触发 FTS 更新触发器）。
    /// 已有摘要（旧版整封下载或 PR2 打开正文时生成） ⇒ Ready；正文已缓存但摘要为空（打开时确认无文本） ⇒ NoText；其余保持 Pending。
    /// </summary>
    private const string BackfillPreviewStateSql = @"
        UPDATE Emails SET PreviewState = CASE
            WHEN IFNULL(Snippet, '') <> '' THEN 1
            WHEN IFNULL(BodyLocalPath, '') <> '' THEN 2
            ELSE 0 END
        WHERE PreviewState = 0;";

    /// <summary>
    /// v5：一次性重新尝试旧算法的 NoText。只改预览列（不改 Snippet、BodyLocalPath、已读 / 星标、UID 或同步状态，FTS 不受影响）。
    /// 条件中的 PreviewAlgo &lt; 1 保证只作用于 v5 之前写入的行；没有正文缓存的才重置为 Pending（有缓存的由本地重算处理，零网络）。
    /// </summary>
    private const string RetryLegacyNoTextSql = @"
        UPDATE Emails SET PreviewState = 0, PreviewAttempts = 0, PreviewNextRetryAt = NULL, PreviewDiag = NULL
        WHERE PreviewState = 2 AND PreviewAlgo < 1 AND IFNULL(BodyLocalPath, '') = '' AND IFNULL(Snippet, '') = '';";

    /// <summary>v5：旧算法留下的 Failed 清除退避，下次预览立即重试一次（之后按正常退避）。</summary>
    private const string RetryLegacyFailedSql = @"
        UPDATE Emails SET PreviewAttempts = 0, PreviewNextRetryAt = NULL
        WHERE PreviewState = 3 AND PreviewAlgo < 1;";

    /// <summary>
    /// v6：旧版 BodyLocalPath 只可能是提取后的 .html 缓存，不是 RFC 822 原始邮件，不能当作完整下载结果。
    /// 清空的是数据库引用，不删除用户磁盘上的旧缓存文件；已有 Snippet 保留。之后完整下载会写入 .eml 路径。
    /// </summary>
    private const string ClearLegacyHtmlBodyPathsSql = @"
        UPDATE Emails SET BodyLocalPath = '', BodySize = 0, BodyState = 0, BodyError = NULL
        WHERE IFNULL(BodyLocalPath, '') <> '';";

    /// <summary>建 Emails / FTS / 触发器 / PendingCleanup / MailboxSyncState（幂等）。需要 Accounts 表已存在。</summary>
    public static async Task EnsureAsync(SqliteConnection c, CancellationToken ct = default)
    {
        foreach (var sql in new[] { EmailsTableSql, PendingCleanupTableSql, MailboxesTableSql, OutgoingMessagesTableSql, ComposeDraftsTableSql, SearchDocumentsTableSql, SearchFtsSql, SearchInsertTriggerSql, SearchDeleteTriggerSql, SearchUpdateTriggerSql, SearchIndexQueueTableSql, QueueInsertTriggerSql, QueueUpdateTriggerSql, QueueDeleteTriggerSql, ExternalPrincipalsTableSql, ExternalPermissionGrantsTableSql, ExternalNetworkGrantsTableSql, PluginInstallationsTableSql, PluginSettingsTableSql })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // 补齐历史版本缺失的 IsStarred 列
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(Emails)";
            using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) cols.Add(r.GetString(1));
        }
        if (!cols.Contains("IsStarred"))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "ALTER TABLE Emails ADD COLUMN IsStarred INTEGER DEFAULT 0";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var accountCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(Accounts)";
            using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) accountCols.Add(r.GetString(1));
        }

        long version;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA user_version";
            version = (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
        }

        // v7 起旧的四列 Emails_FTS 被完整正文索引取代；旧库在下面迁移时删除它。

        // ---- v3：ImapUid 列 + 索引 + 同步状态表（每一步幂等，每次启动都检查）----
        using (var tx = c.BeginTransaction())
        {
            if (!cols.Contains("ImapUid"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN ImapUid INTEGER", ct).ConfigureAwait(false);
            await ExecAsync(c, tx, BackfillUidSql, ct).ConfigureAwait(false);
            await ExecAsync(c, tx, UidIndexSql, ct).ConfigureAwait(false);
            await ExecAsync(c, tx, MailboxSyncStateTableSql, ct).ConfigureAwait(false);

            // ---- v4：列表预览状态（列存在检查，幂等；回填只在从 < 4 升级时执行一次）----
            if (!cols.Contains("PreviewState"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN PreviewState INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            if (!cols.Contains("PreviewAttempts"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN PreviewAttempts INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            if (!cols.Contains("PreviewNextRetryAt"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN PreviewNextRetryAt TEXT", ct).ConfigureAwait(false);
            if (version < 4)
                await ExecAsync(c, tx, BackfillPreviewStateSql, ct).ConfigureAwait(false);

            // ---- v5：预览算法版本与诊断列（列存在检查，幂等）；旧算法 NoText / Failed 的一次性重试只在从 < 5 升级时执行 ----
            if (!cols.Contains("PreviewAlgo"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN PreviewAlgo INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            if (!cols.Contains("PreviewDiag"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN PreviewDiag TEXT", ct).ConfigureAwait(false);
            if (version < 5)
            {
                await ExecAsync(c, tx, RetryLegacyNoTextSql, ct).ConfigureAwait(false);
                await ExecAsync(c, tx, RetryLegacyFailedSql, ct).ConfigureAwait(false);
            }

            // ---- v6：原始 .eml 下载索引；旧 .html 缓存路径只失效引用，不删除文件 ----
            if (!cols.Contains("BodySize"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN BodySize INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            if (!cols.Contains("BodyState"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN BodyState INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            if (!cols.Contains("BodyError"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN BodyError TEXT", ct).ConfigureAwait(false);
            if (version < 6)
                await ExecAsync(c, tx, ClearLegacyHtmlBodyPathsSql, ct).ConfigureAwait(false);

            // ---- v7：完整正文搜索。收件人 / 抄送进入邮件索引；已有邮件全部进入后台索引队列，迁移本身不解析大正文 ----
            if (!cols.Contains("Recipients"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN Recipients TEXT", ct).ConfigureAwait(false);
            if (!cols.Contains("Cc"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN Cc TEXT", ct).ConfigureAwait(false);
            if (version < 7)
                await ExecAsync(c, tx, "INSERT OR IGNORE INTO EmailSearchIndexQueue(EmailId, QueuedAt, QueueVersion) SELECT Id, strftime('%Y-%m-%dT%H:%M:%fZ','now'), 1 FROM Emails", ct).ConfigureAwait(false);
            await ExecAsync(c, tx, "DROP TRIGGER IF EXISTS Emails_ai", ct).ConfigureAwait(false);
            await ExecAsync(c, tx, "DROP TRIGGER IF EXISTS Emails_ad", ct).ConfigureAwait(false);
            await ExecAsync(c, tx, "DROP TRIGGER IF EXISTS Emails_au", ct).ConfigureAwait(false);
            await ExecAsync(c, tx, "DROP TABLE IF EXISTS Emails_FTS", ct).ConfigureAwait(false);

            // ---- v8：本地导入邮件标记。只新增列，已有服务器同步邮件默认 0，不改变任何既有行。----
            if (!cols.Contains("IsLocal"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN IsLocal INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // ---- v9：文件夹目录。只从已有邮件回填名称与可推断角色；第一次成功 LIST 后再按服务器目录核对，不在迁移中删除任何邮件。----
            if (version < 9)
            {
                await ExecAsync(c, tx, EmailStore.BackfillMailboxesFromEmailsSql, ct).ConfigureAwait(false);
            }

            // ---- v10：写信账号资料与持久化发件箱 / 草稿映射。只新增列与表，不影响账号凭据。----
            if (!accountCols.Contains("DisplayName"))
                await ExecAsync(c, tx, "ALTER TABLE Accounts ADD COLUMN DisplayName TEXT", ct).ConfigureAwait(false);
            if (!accountCols.Contains("Signature"))
                await ExecAsync(c, tx, "ALTER TABLE Accounts ADD COLUMN Signature TEXT", ct).ConfigureAwait(false);

            // ---- v11：附件标记与会话归并元数据。只新增列；完整下载或新的元数据同步后填充。----
            if (!cols.Contains("HasAttachment"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN HasAttachment INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            if (!cols.Contains("MessageId"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN MessageId TEXT", ct).ConfigureAwait(false);
            if (!cols.Contains("InReplyTo"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN InReplyTo TEXT", ct).ConfigureAwait(false);
            if (!cols.Contains("ReferencesText"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN ReferencesText TEXT", ct).ConfigureAwait(false);
            if (!cols.Contains("LocalParseVersion"))
                await ExecAsync(c, tx, "ALTER TABLE Emails ADD COLUMN LocalParseVersion INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            if (version < SchemaVersion)
                await ExecAsync(c, tx, $"PRAGMA user_version = {SchemaVersion};", ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task ExecAsync(SqliteConnection c, SqliteTransaction tx, string sql, CancellationToken ct)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

public sealed partial class EmailStore
{
    private readonly string _connectionString;

    public EmailStore(string connectionString) => _connectionString = connectionString;

    /// <summary>首页滚动分页的单页大小。</summary>
    public const int DefaultPageSize = 100;

    /// <summary>
    /// 默认首页的文件夹条件：服务器的收件箱 <c>INBOX</c>。RFC 3501 规定 INBOX 不区分大小写，因此 "Inbox" / "inbox" 也匹配；
    /// 其它文件夹名称一律不做大小写折叠（条件只与字面量 INBOX 比较，不会匹配 "INBOX/子文件夹"、"[Gmail]/All Mail" 等）。
    /// SQLite 的 NOCASE 只折叠 ASCII 字母，与 IMAP 对 INBOX 的规定一致。
    /// </summary>
    public const string DefaultListFilterSql = "Mailbox = 'INBOX' COLLATE NOCASE";

    /// <summary>
    /// 列表排序：按真实时刻（绝对时间）倒序。Date 以 ISO 8601 往返格式保存且保留原始偏移（+08:00、+00:00 等），
    /// 直接按文本排序时不同偏移的邮件会错位（例如 22:00+08:00 实际早于 15:00+00:00），因此用 julianday() 换算成同一时间轴；
    /// 时刻相同时按 Id 固定顺序。存储格式不变。
    /// </summary>
    public const string ListOrderSql = "julianday(Date) DESC, Date DESC, Id DESC";

    /// <summary>与 <see cref="DefaultListFilterSql"/> 相同的规则（C# 侧判断用）。</summary>
    public static bool IsDefaultListMailbox(string? mailbox) => string.Equals(mailbox, "INBOX", StringComparison.OrdinalIgnoreCase);

    private const string Columns = "Id, Subject, SenderName, SenderAddress, Date, Snippet, BodyLocalPath, IsRead, Mailbox, AccountId, IsStarred, ImapUid, PreviewState, BodySize, BodyState, BodyError, Recipients, Cc, IsLocal, HasAttachment, MessageId, InReplyTo, ReferencesText, LocalParseVersion";

    public async Task SaveAsync(IEnumerable<StoredEmail> emails, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $@"
            INSERT INTO Emails ({Columns})
            VALUES ($Id, $Subject, $SenderName, $SenderAddress, $Date, $Snippet, $BodyLocalPath, $IsRead, $Mailbox, $AccountId, $IsStarred, $ImapUid, $PreviewState, $BodySize, $BodyState, $BodyError, $Recipients, $Cc, $IsLocal, $HasAttachment, $MessageId, $InReplyTo, $ReferenceIds, $LocalParseVersion)
            ON CONFLICT(Id) DO UPDATE SET
                Subject = excluded.Subject, SenderName = excluded.SenderName, SenderAddress = excluded.SenderAddress,
                Date = excluded.Date, Snippet = excluded.Snippet, BodyLocalPath = excluded.BodyLocalPath,
                IsRead = excluded.IsRead, Mailbox = excluded.Mailbox, AccountId = excluded.AccountId, IsStarred = excluded.IsStarred,
                ImapUid = excluded.ImapUid, PreviewState = excluded.PreviewState,
                BodySize = excluded.BodySize, BodyState = excluded.BodyState, BodyError = excluded.BodyError,
                Recipients = excluded.Recipients, Cc = excluded.Cc, IsLocal = excluded.IsLocal,
                HasAttachment = excluded.HasAttachment, MessageId = excluded.MessageId,
                InReplyTo = excluded.InReplyTo, ReferencesText = excluded.ReferencesText,
                LocalParseVersion = excluded.LocalParseVersion";
        var p = new Dictionary<string, SqliteParameter>();
        foreach (var name in new[] { "$Id", "$Subject", "$SenderName", "$SenderAddress", "$Date", "$Snippet", "$BodyLocalPath", "$IsRead", "$Mailbox", "$AccountId", "$IsStarred", "$Recipients", "$Cc", "$MessageId", "$InReplyTo", "$ReferenceIds" })
            p[name] = cmd.Parameters.Add(name, SqliteType.Text);
        p["$ImapUid"] = cmd.Parameters.Add("$ImapUid", SqliteType.Integer);
        p["$PreviewState"] = cmd.Parameters.Add("$PreviewState", SqliteType.Integer);
        p["$BodySize"] = cmd.Parameters.Add("$BodySize", SqliteType.Integer);
        p["$BodyState"] = cmd.Parameters.Add("$BodyState", SqliteType.Integer);
        p["$BodyError"] = cmd.Parameters.Add("$BodyError", SqliteType.Text);
        p["$IsLocal"] = cmd.Parameters.Add("$IsLocal", SqliteType.Integer);
        p["$HasAttachment"] = cmd.Parameters.Add("$HasAttachment", SqliteType.Integer);
        p["$LocalParseVersion"] = cmd.Parameters.Add("$LocalParseVersion", SqliteType.Integer);

        foreach (var e in emails)
        {
            p["$Id"].Value = e.Id;
            p["$Subject"].Value = e.Subject ?? "";
            p["$SenderName"].Value = e.SenderName ?? "";
            p["$SenderAddress"].Value = e.SenderAddress ?? "";
            p["$Recipients"].Value = e.Recipients ?? "";
            p["$Cc"].Value = e.Cc ?? "";
            p["$Date"].Value = e.Date.ToString("o");
            p["$Snippet"].Value = e.Snippet ?? "";
            p["$BodyLocalPath"].Value = e.BodyLocalPath ?? "";
            p["$IsRead"].Value = e.IsRead ? 1 : 0;
            p["$Mailbox"].Value = string.IsNullOrEmpty(e.Mailbox) ? "Inbox" : e.Mailbox;
            p["$AccountId"].Value = e.AccountId ?? "";
            p["$IsStarred"].Value = e.IsStarred ? 1 : 0;
            var uid = e.ImapUid ?? EmailIdentity.TryParseUid(e.Id, e.AccountId ?? "", string.IsNullOrEmpty(e.Mailbox) ? "Inbox" : e.Mailbox);
            p["$ImapUid"].Value = uid.HasValue ? (long)uid.Value : DBNull.Value;
            // 带摘要写入但未声明状态的行视为 Ready（兼容只设置 Snippet 的调用方）
            var preview = e.PreviewState == PreviewState.Pending && !string.IsNullOrEmpty(e.Snippet) ? PreviewState.Ready : e.PreviewState;
            p["$PreviewState"].Value = (long)preview;
            p["$BodySize"].Value = e.BodySize;
            p["$BodyState"].Value = (long)e.BodyState;
            p["$BodyError"].Value = string.IsNullOrEmpty(e.BodyError) ? DBNull.Value : e.BodyError;
            p["$IsLocal"].Value = e.IsLocal ? 1 : 0;
            p["$HasAttachment"].Value = e.HasAttachment ? 1 : 0;
            p["$MessageId"].Value = e.MessageId ?? "";
            p["$InReplyTo"].Value = e.InReplyTo ?? "";
            p["$ReferenceIds"].Value = e.References ?? "";
            p["$LocalParseVersion"].Value = (long)e.LocalParseVersion;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 默认首页（统一收件箱 / Unified Inbox）：所有账号的 INBOX 合并后按真实时间倒序分页，不再限制每个账号只显示最近 100 封。
    /// 只按 <see cref="DefaultListFilterSql"/> 过滤显示范围，不删除、不合并任何记录。
    /// </summary>
    public Task<(List<StoredEmail> Items, int Total)> GetRecentPageAsync(int limit = DefaultPageSize, int offset = 0, CancellationToken ct = default) =>
        GetPageAsync(MailListScope.AllInboxes, limit, offset, ct);

    /// <summary>按统一范围对象分页读取列表；同一个 WHERE 同时用于 COUNT 与 SELECT。</summary>
    public async Task<(List<StoredEmail> Items, int Total)> GetPageAsync(MailListScope scope, int limit = DefaultPageSize, int offset = 0, CancellationToken ct = default)
    {
        scope ??= MailListScope.AllInboxes;
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        int total;
        using (var count = c.CreateCommand())
        {
            var filter = scope.BuildCondition(count, "Emails", "$L");
            count.CommandText = $"SELECT COUNT(*) FROM Emails WHERE {filter}";
            total = Convert.ToInt32(await count.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }
        using var cmd = c.CreateCommand();
        var selectFilter = scope.BuildCondition(cmd, "Emails", "$L");
        cmd.CommandText = $@"
            SELECT {Columns} FROM Emails WHERE {selectFilter}
            ORDER BY {ListOrderSql}
            LIMIT $Limit OFFSET $Offset";
        cmd.Parameters.AddWithValue("$Limit", limit);
        cmd.Parameters.AddWithValue("$Offset", offset);
        return (await ReadAsync(cmd, ct).ConfigureAwait(false), total);
    }

    public async Task<List<StoredEmail>> GetForAccountAsync(string accountId, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM Emails WHERE AccountId = $A ORDER BY {ListOrderSql}";
        cmd.Parameters.AddWithValue("$A", accountId);
        return await ReadAsync(cmd, ct).ConfigureAwait(false);
    }

    /// <summary>按邮件 Id 读取本地行；自动收信通知与点击通知打开邮件共用，不访问服务器。</summary>
    public async Task<List<StoredEmail>> GetByIdsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return new List<StoredEmail>();
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        var result = new List<StoredEmail>(ids.Count);
        const int batchSize = 500; // 避免老版本 SQLite 的变量数量上限；通知点击只取一封，离线很久后的批量通知才需要分批
        for (var offset = 0; offset < ids.Count; offset += batchSize)
        {
            using var cmd = c.CreateCommand();
            var count = Math.Min(batchSize, ids.Count - offset);
            var names = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var name = "$I" + i;
                names.Add(name);
                cmd.Parameters.AddWithValue(name, ids[offset + i]);
            }
            cmd.CommandText = $"SELECT {Columns} FROM Emails WHERE Id IN ({string.Join(",", names)})";
            result.AddRange(await ReadAsync(cmd, ct).ConfigureAwait(false));
        }
        return result;
    }

    /// <summary>FTS5 全文搜索，返回匹配的邮件 ID。</summary>
    public async Task<List<string>> SearchIdsAsync(string query, CancellationToken ct = default)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT d.EmailId FROM EmailSearchDocuments_FTS f JOIN EmailSearchDocuments d ON d.rowid = f.rowid WHERE EmailSearchDocuments_FTS MATCH $Q";
        cmd.Parameters.AddWithValue("$Q", query);
        var ids = new List<string>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) ids.Add(r.GetString(0));
        return ids;
    }

    /// <summary>FTS5 一致性检查（索引与 Emails 内容表一致）；不一致时 SQLite 抛出 SQLITE_CORRUPT_VTAB。</summary>
    public async Task IntegrityCheckAsync(CancellationToken ct = default)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO EmailSearchDocuments_FTS(EmailSearchDocuments_FTS, rank) VALUES('integrity-check', 1)";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static PreviewState ToPreviewState(long v) => v is >= 0 and <= 4 ? (PreviewState)v : PreviewState.Pending;

    private static async Task<List<StoredEmail>> ReadAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var list = new List<StoredEmail>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new StoredEmail
            {
                Id = r.GetString(0),
                Subject = r.IsDBNull(1) ? "" : r.GetString(1),
                SenderName = r.IsDBNull(2) ? "" : r.GetString(2),
                SenderAddress = r.IsDBNull(3) ? "" : r.GetString(3),
                Date = r.IsDBNull(4) || !DateTimeOffset.TryParse(r.GetString(4), out var d) ? DateTimeOffset.MinValue : d,
                Snippet = r.IsDBNull(5) ? "" : r.GetString(5),
                BodyLocalPath = r.IsDBNull(6) ? "" : r.GetString(6),
                IsRead = !r.IsDBNull(7) && r.GetInt64(7) == 1,
                Mailbox = r.IsDBNull(8) ? "" : r.GetString(8),
                AccountId = r.IsDBNull(9) ? "" : r.GetString(9),
                IsStarred = !r.IsDBNull(10) && r.GetInt64(10) == 1,
                ImapUid = r.IsDBNull(11) ? null : (uint)r.GetInt64(11),
                PreviewState = r.IsDBNull(12) ? PreviewState.Pending : ToPreviewState(r.GetInt64(12)),
                BodySize = r.IsDBNull(13) ? 0 : r.GetInt64(13),
                BodyState = r.IsDBNull(14) ? MailDownloadState.Pending : (r.GetInt64(14) is >= 0 and <= 3 ? (MailDownloadState)r.GetInt64(14) : MailDownloadState.Pending),
                BodyError = r.IsDBNull(15) ? "" : r.GetString(15),
                Recipients = r.IsDBNull(16) ? "" : r.GetString(16),
                Cc = r.IsDBNull(17) ? "" : r.GetString(17),
                IsLocal = !r.IsDBNull(18) && r.GetInt64(18) == 1,
                HasAttachment = !r.IsDBNull(19) && r.GetInt64(19) == 1,
                MessageId = r.IsDBNull(20) ? "" : r.GetString(20),
                InReplyTo = r.IsDBNull(21) ? "" : r.GetString(21),
                References = r.IsDBNull(22) ? "" : r.GetString(22),
                LocalParseVersion = r.IsDBNull(23) ? 0 : (int)r.GetInt64(23),
            });
        }
        return list;
    }
}
