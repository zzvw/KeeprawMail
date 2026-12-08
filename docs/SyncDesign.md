# IMAP 同步与本地完整邮件设计

本文描述当前实现。核心目标改为**本地优先**：邮件头同步只负责建立索引，后台任务把每封邮件的完整 RFC 822 原文下载到本机标准 `.eml` 文件；阅读、摘要和附件解码都只解析本地 `.eml`。不再使用“打开时才取正文部分”和“最多 8 KiB 摘要预览”的旧路径。

## 1. 磁盘格式与备份

原始邮件保存在应用数据目录：

```
%LOCALAPPDATA%\KeeprawMail\Emails\<账号>\<文件夹>\<UID>.eml
```

- `.eml` 是服务器 `BODY.PEEK[]` 返回的原始字节，不是提取后的 HTML，也不是应用私有格式。
- 账号和文件夹路径段使用可反转的百分号编码，Windows 保留名、路径分隔符和非 ASCII 字符都会编码；重建索引时能还原原账号 ID 与文件夹名。
- 写入先落 `.tmp-*` 临时文件，写完后替换目标 `.eml`，避免半文件被当成完整邮件。
- 数据库只是索引。整个数据目录可以直接复制备份；如果数据库丢失，启动时会扫描 `.eml` 重建邮件索引。
- 已读、星标等 IMAP Flags 不能只从 `.eml` 还原；重建后需要下一次服务器同步恢复。账号密码 / OAuth Token 也不在 `.eml` 中，重建出的账号占位记录不能自动登录，需重新配置账号。

## 2. 邮件头增量同步（保留原有机制）

`MailboxSyncEngine` 仍使用 UIDVALIDITY + UID 游标做增量同步：

1. `EXAMINE` 文件夹，读取 UIDVALIDITY、UIDNEXT、EXISTS、HIGHESTMODSEQ。
2. UIDVALIDITY 变化 ⇒ 只重置该账号该文件夹，重新建立基线。
3. 无同步状态 ⇒ `UID SEARCH ALL` 后按 UID 升序分批取 `UID/FLAGS/INTERNALDATE/ENVELOPE/RFC822.SIZE`；每批元数据与游标在同一事务提交，中断后从游标继续。
4. 有同步状态 ⇒ 只查 UID 大于游标的新邮件。
5. Flags：支持 CONDSTORE 时按 MODSEQ 取变化；不支持时检查最近窗口，并按间隔做 UID-only 全量核对。支持 QRESYNC 时用 VANISHED 发现删除。
6. `EXAMINE` 已返回的 EXISTS 少于本地游标内邮件数时，立即做一次只取 UID 的移出核对；否则不额外请求。
7. 只有确认 UID 已不在服务器上才删除本地索引行；对应 `.eml` 在数据库事务提交后删除。删除失败进入待清理队列，不影响同步结果。

这一阶段**不下载正文或附件**。`RFC822.SIZE` 只用于“单封超过 N MB 先只下邮件头”的策略判断。

### 2.1 文件夹目录

每次账号同步连接并认证成功后，先列服务器上全部**可选中**文件夹：

- `NoSelect` 的层级节点不进入同步，也不进入文件夹目录。
- 服务器返回的 SPECIAL-USE 角色保存到 `Mailboxes.Role`；服务器没有标记时只按常见名称补认 Inbox / Sent / Drafts / Trash / Junk / Archive。自定义文件夹保持 `None`。
- 文件夹目录保存在 `Mailboxes` 表，每次成功 LIST 后按服务器目录核对。
- 服务器新增文件夹 ⇒ 本地目录新增，并在本轮同步该文件夹；服务器删除文件夹 ⇒ 本地目录删除该文件夹条目、该文件夹服务器邮件的索引和对应 `.eml`。`IsLocal` 的导入邮件不是服务器邮件，不随服务器文件夹删除。
- IMAP LIST 不提供稳定的文件夹身份。改名在客户端表现为“旧名称消失 + 新名称出现”：旧文件夹的本地服务器邮件按删除规则清理，新文件夹重新同步；本地磁盘上可能重新下载一次 `.eml`。
- Gmail 的 `[Gmail]/All Mail` 含同一账号几乎所有邮件。默认不同步，避免同一邮件保存两份；它仍出现在文件夹目录中，用户在账号下载设置里明确开启后才进入邮件同步列表。其它服务商的普通 `Archive` 不受这个例外影响。
- 首次同步文件夹很多的账号时，`AccountSyncService` 无论服务器返回顺序如何，都先同步 `INBOX`，其它文件夹再按名称排序。同步本身是异步后台任务，界面线程不等待某个文件夹完成；INBOX 的完成进度一返回，界面就先刷新列表，不等其它文件夹全部完成。

## 3. 后台完整下载

`FullDownloadService` 在邮件头同步后启动，按账号串行：

- 顺序：按邮件时间从新到旧，时间相同按 UID 从新到旧。
- 每封用 `BODY.PEEK[]` 取完整原文；`PEEK` 不修改服务器上的未读状态。
- 下载后立即原子写入 `.eml`，再从这个本地文件解析正文、摘要和附件列表，更新索引。
- 暂停在“邮件边界”生效：已经开始的一封会完成或失败，暂停期间不开始下一封。
- 取消可随时终止；已经完成的 `.eml` 保留。
- 断线、应用退出或取消后再次启动时，索引中已完整且文件仍存在的邮件直接跳过，不重复下载；未完成的邮件继续下载。
- 下载进度通过 `ProgressChanged` 输出，界面状态栏显示完成数 / 总数和失败数，并提供暂停、继续、取消。
- 单个账号同时只有一个后台下载任务；后台下载和用户打开同一封邮件由 `SingleFlight` 合并，不会重复取同一封。

## 4. 每封邮件的状态流转

数据库字段：

- `BodyLocalPath`：本地 `.eml` 绝对路径；空表示尚未落地。
- `BodySize`：邮件头同步时是服务器报告的 `RFC822.SIZE`（用于下载策略）；完整下载成功后改写为本地 `.eml` 的实际字节数。
- `BodyState`：`Pending=0`、`Complete=1`、`Skipped=2`、`Failed=3`。
- `BodyError`：最近一次失败原因；成功或只是被策略跳过时清空。

状态流转：

```
邮件头首次写入索引
        │
        ▼
     Pending ──后台/打开时下载成功──► Complete
        │                              ▲
        ├──下载/写入/解析失败──► Failed ─┘（下一轮后台或再次打开时重试）
        │
        └──不符合账号策略──► Skipped ──用户打开这封时立即下载成功──► Complete
```

其它规则：

- `Complete` 但 `.eml` 文件不存在或大小为 0 ⇒ 后台任务视为未完成并重新下载。
- 服务器删除 / 移出 ⇒ 索引行删除，`.eml` 一并删除，不再保留状态。
- UIDVALIDITY 重置 ⇒ 该文件夹旧索引与 `.eml` 清理后重新同步。
- 打开尚未落地的邮件时调用 `RawMessageDownloader.EnsureAsync` 优先下载这一封；即使是 `Skipped`，用户显式打开也表示现在要完整下载。
- 失败原因写入 `BodyError` 并显示在阅读页 / 下载进度中，不只写调试日志。

## 5. 每账号下载策略

设置页每个账号有“下载设置”：

- **下载全部邮件**（默认）：所有已同步邮件头都进入完整下载。
- **只下载最近 N 天**：早于截止时间的邮件先标记 `Skipped`。
- **单封超过 N MB 先只下邮件头**：大于阈值的邮件先标记 `Skipped`；`N=0` 或不填表示不限制。

`Skipped` 不是永久排除：用户打开这封邮件时会立即优先下载完整 `.eml`。

同一个账号下载设置里还有“同步 Gmail 的 [Gmail]/All Mail”。默认关闭；开启从下一次账号同步开始生效。关闭或开启本身不删除已经下载到本机的邮件。

## 6. 阅读、摘要和附件

- `LocalMailReader` 用 MimeKit 从本地 `.eml` 解析：`multipart/alternative` 优先 HTML，其次纯文本；纯文本在 WebView2 中编码显示。
- 摘要不是独立下载的 8 KiB 预览，而是从完整 `.eml` 的正文提取。
- 附件列表（文件名、类型、编码后大小）来自同一个 `.eml`；点击附件链接时在本机解码保存到 `Attachments` 目录并打开所在文件夹，不访问服务器。
- 阅读页面缓存仍只是临时 HTML 页面，启动时清空；它不是邮件数据备份。

## 7. 数据库结构版本

当前结构版本是 14（`MailStoreSchema.SchemaVersion`）。程序只打开两种库：全新的空库（建成当前结构）和结构版本正好是 14 的库。其它版本的库启动时被拒绝并在窗口里说明原因，文件不会被改动；本版本不包含任何从旧结构升级的代码。

数据库只是索引：数据库文件丢失但 `Emails\` 还在时，启动会扫描 `.eml` 重建邮件索引，账号需要重新添加。

## 8. 取消与错误边界

- 下载中的网络失败只把当前邮件标记 `Failed`，不会清空其它已完成邮件。
- 连接中断后，当前邮件标记 `Failed`；后台任务在下一封前换新连接继续。若应用退出或任务取消，下一次启动从第一封未完成邮件继续。
- 数据库事务失败不会推进邮件头同步游标。
- 文件删除失败不会回滚“服务器已删除”的索引事实，路径进入待清理队列。

## 9. 文件夹导航与列表范围

左侧文件夹面板顶部是“全部收件箱”（所有账号的 INBOX），下面按账号分组显示 `Mailboxes` 表中的文件夹，右侧未读数来自本地 `Emails` 表。

列表范围由 Core 的 `MailListScope` 表示：

- `MailListScope.AllInboxes` ⇒ `Mailbox = 'INBOX' COLLATE NOCASE`，保持统一收件箱规则；
- 选择某个文件夹 ⇒ 同时限定 `AccountId + Mailbox`；INBOX 不区分大小写，其它文件夹按服务器名称精确匹配；
- `EmailStore.GetPageAsync` 的 COUNT 与 SELECT 使用同一个范围条件；界面搜索勾选“仅当前文件夹”时，`EmailStore.SearchAsync` 也接收同一个 `MailListScope`。搜索语法里的 `in:` 仍可在不勾选时手动限定文件夹。

旧文档中“列表查询和预览候选共用同一套筛选”的“预览候选”已经过时：任务 1 后 8 KiB 网络预览和 `GetPreviewCandidatesAsync` 已删除，不存在另一路需要同步筛选的预览查询。当前保留这个原则的形式是：列表查询与“仅当前文件夹”搜索共用 `MailListScope`，界面不另拼一套 SQL。

## 10. 用户邮件操作

用户主动删除、归档、移动、标记已读 / 未读、加 / 去星标不再走“先改本地、后台碰碰运气”的路径，而由 `MailOperationService` 执行：服务器命令成功后，本地 SQLite 与搜索索引在同一事务更新；服务器拒绝或断网时本地不改，界面显示失败原因。移动 / 删除时 `.eml` 也随目标文件夹移动或按永久删除清理。详细规则见 `docs/MailOperationsDesign.md`。

## 11. 自动化测试

`KeeprawMail.Core.Tests` 使用本地 `ScriptedImapServer` / `FakeImap` / `TlsMailServer`，不连接真实邮箱。覆盖：

- 完整 `.eml` 下载、保存路径、按新到旧顺序、`BODY.PEEK[]`、附件与正文从本地解析；
- 下载中断后恢复，已完成邮件不重复下载；
- 服务器删除后本地索引和 `.eml` 删除；
- 删除数据库后从 `.eml` 文件夹重建，邮件数和正文内容一致；
- 下载策略、暂停 / 继续、取消；
- 删除、归档、移动、已读 / 未读、星标在成功、服务器拒绝、断网下服务器与本地状态一致；
- 文件夹新增、改名（旧名称消失 + 新名称出现）、删除后的本地目录 / 邮件 / `.eml` 变化，Gmail All Mail 默认排除与设置开启，INBOX 首次同步优先，列表与当前文件夹搜索共用 `MailListScope`；
- 组信的多收件人、中文名字 / 主题、附件、回复头、转发附件；发件箱失败重试、SMTP 成功后 APPEND 失败不重发、重启恢复；真实 MailKit IMAP APPEND 与 `TlsMailServer` SMTP 端到端发送。

## 12. 写信、发件箱与服务器草稿

写信的业务规则在 Core，不在 WinUI 页面里：

- `Compose/MailComposer.cs` 把收件人 / 抄送 / 密送、主题、HTML 正文、附件和可选原邮件组成 `MimeMessage`；地址支持多个以及“名字 <地址>”。
- 纯文本部分由同一份 HTML 生成，不再写固定英文占位句。
- 回复 / 回复全部设置 `In-Reply-To` 与合并后的 `References`；转发复制原邮件附件。
- 账号的 `DisplayName` 与 `Signature` 保存在 `Accounts`，备份恢复也保留。

发送不是界面直连 SMTP：

1. 点击发送后先把完整 `MimeMessage` 写成数据目录 `Outbox/<账号>/<id>.eml`，再插入 `OutgoingMessages` 行；入队成功后才关闭写信标签页。
2. 后台 `OutboxService` 按账号串行处理队列。SMTP 成功后立刻写入 `SmtpDone`；如果随后的 IMAP APPEND 失败，重试只补已发送副本，不重发 SMTP。
3. Gmail 由服务器自动保存已发送，客户端不再 APPEND；其它账号寻找 SPECIAL-USE 为 Sent 的文件夹，找不到时退回常见名称 `Sent` / `Sent Items` / `已发送`，仍找不到则失败原因保留在队列界面。
4. SMTP 与服务器副本都完成后队列行和发件箱临时 `.eml` 才删除；已发送邮件随后通过正常文件夹同步落回本地。
5. 应用退出时处于 Sending 的行，下次启动恢复为 Pending；已经完成的 SMTP / APPEND 阶段不会重做。

草稿也使用标准 `.eml`：

- 自动保存先写 `ComposeDrafts/<账号>/<draft>.eml`，再 IMAP APPEND 到服务器 Drafts；同一份草稿更新时先写新版本，再永久删除旧 UID，网络失败不会覆盖本机刚写的内容。
- 服务器草稿经普通文件夹同步进入邮件列表，因此 Drafts 文件夹里能看到全部草稿；点击草稿会回到写信编辑器继续编辑。
- 发送入队或用户明确取消后删除本地草稿映射；已知服务器 UID 的草稿也会永久删除。

发件箱和草稿分别保存在 `OutgoingMessages` / `ComposeDrafts` 两张表。删除账号时，这两张表在删除账号行的同一事务内清理，对应本地目录随后删除。

## 13. 阅读页附件、远程图片与会话元数据

`Emails` 表用 `HasAttachment`、`MessageId`、`InReplyTo`、`ReferencesText`、`LocalParseVersion` 五列保存附件标记和会话元数据。列名使用 `ReferencesText` 是因为 `REFERENCES` 是 SQLite 语法关键字。`LocalParseVersion=0` 表示升级前已经完整的 `.eml` 还没有回本机文件补解析。

元数据来源分两层：

1. 邮件头同步只从 IMAP ENVELOPE 保存 `MessageId` 和 `In-Reply-To`，它不会覆盖已经从完整 `.eml` 解析出的 `ReferencesText`。
2. 完整 `.eml` 已在本机或新下载完成时，`RawMessageDownloader` 用 `LocalMailReader` 重新解析附件、`Message-ID`、`In-Reply-To`、`References` 并补齐数据库；后台完整下载遇到 `LocalParseVersion=0` 且文件仍存在的旧邮件时只回本机文件补解析，不重新下载。

阅读页附件不是网络附件清单：附件名、内嵌图片和保存内容都来自本机 `.eml`。`cid:` 图片在本地解码成 `data:` 后插入阅读 HTML；默认远程图片不允许加载，只有用户点击“显示图片”或已记住该发件人后，生成的页面才改用允许 `https:` / `http:` 图片的 CSP。

会话归并算法在 Core，只用 `Message-ID` / `In-Reply-To` / `References`，不按主题猜测。界面把当前已加载并分页到内存的邮件交给算法折叠；设置关闭后同一批邮件立即按每封一行显示。边界：尚未滚动加载的成员不会提前计入会话数，加载更多后重新计算。

## 14. 自动收信、IDLE 与通知

自动收信协调器在 Core 的 `Receiving/AutoReceive.cs`，界面只负责提供已认证连接和把状态显示出来。规则：

1. 每个账号一条后台循环。循环先做一次普通增量同步，再对 INBOX 建立 IMAP IDLE 等待；服务器推送 `EXISTS` 后，IDLE 连接本身不写本地数据库，而是调用同一个 `AccountSyncService` 做普通增量同步。
2. 手动同步、IDLE 推送同步、轮询同步都进入同一个 `AccountSyncService` 实例；该服务内部仍使用 `AccountCriticalSection` 按账号串行推进同步游标。IDLE 连接只观察，不保存 `MailboxSyncState`，因此不存在两条连接同时写同一个文件夹游标。
3. 服务器不支持 IDLE 时不建等待命令，按设置页保存的间隔轮询；默认 5 分钟，界面限制 1–120 分钟。
4. 同步结束时的 INBOX UID 游标会随 `AccountSyncReport.UidCursors` 返回。进入 IDLE 前再次打开 INBOX，并用 `UIDNEXT-1` 与刚同步的游标比较：如果邮件恰好在“同步完成后、进入 IDLE 前”到达，会先补一次同步，而不是永久等不到推送。
5. 断网、代理进程重启或服务器掐断连接时，后台循环按 5 秒起步、最长 5 分钟的间隔重连；OAuth Refresh Token 失效时停止重试并把账号标为“需要重新授权”，重新授权成功后界面会重启该账号循环。IDLE 每 2 分钟结束并重新进入一次，避免休眠唤醒后的半开连接永久挂住。
6. 首次启动后的基线同步不产生“新邮件”通知；如果应用关闭期间到达邮件，下一次启动的第一次增量同步会产生通知。

Windows 通知、托盘和开机自启属于 WinUI 连接层：

- 通知正文只包含发件人、主题、摘要和本地邮件 Id；点击通知后由主窗口按本地 Id 从 SQLite 打开邮件，不重新连接服务器。
- `Notifications` 设置真正写入设置表；关闭后不弹新邮件通知，但自动同步仍继续。
- 默认关闭窗口时隐藏到系统托盘并继续收信；设置可改为直接退出。托盘图标由原生 Win32 `Shell_NotifyIconW` 和 GDI 生成，显示所有账号 INBOX 的未读数；右键菜单可打开窗口或真正退出。
- 开机自启只写当前用户 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，不写系统目录，也不需要管理员权限。

自动收信的协议测试在 `KeeprawMail.Core.Tests/Sync/AutoReceiveTests.cs`：覆盖 IDLE 推送、非 IDLE 轮询、同步后到进入 IDLE 前的边界、应用离线期间到达、连接被掐断重连、Token 过期后刷新并重连。
