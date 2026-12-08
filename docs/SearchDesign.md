# 本地邮件搜索（完整正文版）

KeeprawMail 的搜索**只在本机 SQLite 数据库中查找已经同步下来的邮件**：不连接邮件服务器、不发送 IMAP SEARCH、不为了搜索下载正文或附件。

## 1. 搜索范围

| 可以搜到 | 搜不到 |
| --- | --- |
| 主题 `Subject` | 从未同步到本机的邮件 |
| 发件人姓名与邮箱 | 附件文件内容本身 |
| 收件人姓名与邮箱 `Recipients` | 尚未进入 `EmailSearchDocuments` 的邮件（重建期间界面提示结果可能不全） |
| 抄送姓名与邮箱 `Cc` | 已损坏或缺失的 `.eml` 的完整正文；这类邮件仍先按主题、地址、已有摘要进入索引 |
| 完整 `.eml` 解析出的正文纯文本（不是 200 字摘要） | 邮件服务器上还没有同步下来的新邮件 |
| 附件文件名 | 附件二进制内容 |

正文索引来自本地 `.eml`：HTML 先转成纯文本，纯文本不再截断到摘要长度。附件不下载额外内容，只索引邮件里已有的文件名。

## 2. 搜索语法

| 输入 | 含义 |
| --- | --- |
| `invoice` | 在主题、发件人、收件人、抄送、正文、附件名中搜索；英文保留词前缀匹配，不区分大小写 |
| `invoice payment` | 空格分隔的多个词必须全部匹配（AND），可以分别出现在不同字段 |
| `"flight confirmation"` | 引号短语：词序一致才匹配（不做前缀扩展） |
| `subject:invoice` / `subject:"月度 账单"` | 只搜主题 |
| `from:amazon` / `from:noreply@amazon.com` / `from:京东` | 搜发件人姓名与发件人邮箱 |
| `to:zhangsan` / `to:张三` | 搜收件人姓名与邮箱 |
| `cc:lisi` / `cc:李四` | 搜抄送姓名与邮箱 |
| `filename:季度报告.pdf` | 搜附件文件名 |
| `has:attachment` | 只保留本地 `.eml` 中解析到附件的邮件 |
| `before:2026-02-01` | 只保留本机日期 2026-02-01 零点之前的邮件 |
| `after:2026-02-01` | 只保留本机日期 2026-02-01 零点及以后的邮件 |
| `in:Archive` / `in:"[Gmail]/Sent Mail"` | 只搜指定文件夹；INBOX 按 IMAP 规则不区分大小写 |
| `发票` / `电子发票 已开` | 中文按第 3 节的两字词索引匹配 |

- 字段名只有 `subject:`、`from:`、`to:`、`cc:`、`filename:`（不区分大小写，白名单）。其它带冒号的输入按普通文字处理。
- 没有 OR / NOT / 括号等运算符：用户输入里的 `AND`、`OR`、`NOT`、`*`、`^`、`(`、`)`、`:`、`%`、`_`、`'` 都不会变成 SQL 或 FTS 运算符。
- 缺少结束引号时，引号后的全部内容当作短语。控制字符（含 NUL）当作空格。
- 只有标点符号的词被忽略；整个输入都没有文字 / 数字时提示“请输入至少一个文字、字母或数字再搜索”。
- 输入超过 256 个字符或超过 16 个词时给出提示，不会悄悄截断。

## 3. 中文、日文、谚文切词

SQLite FTS5 默认的 unicode61 会把连续中文当成一个长 token，直接搜“发票”找不到“您的电子发票已开具”。v7 不加载原生分词扩展，而是在写入索引前和查询前用同一段 C# 代码做规范化：

- 连续中日韩文字切成**相邻两字一组**：`电子发票` → `电子 子发 发票`。
- 查询做同样切分，并放进 FTS5 字符串短语中匹配，保证两个字仍按原顺序相邻出现。
- 每个连续 CJK 段的最后一个字额外作为单字 token 写入索引；单字查询使用 FTS5 前缀匹配。这样“票”能命中“发票”，不需要扫描正文。
- 中文标点不切断 CJK 连续段：`您好，世界` 与 `您好世界` 使用同一种索引形式。空白、英文、数字会切断连续段。
- 繁体汉字、日文假名、谚文、扩展区汉字都按同一规则处理。扩展区字符按 Unicode Rune 处理，不把 UTF-16 代理项当成两个字符。
- 英文、数字、邮箱地址仍交给 unicode61。因为规范化后 CJK 与英文之间已经有明确边界，`购买iPhone订单` 中的 `iPhone` 可以直接按词前缀搜到，不再需要旧版对四列短摘要做 LIKE 扫描。

不采用 trigram 的原因不变：trigram 对两个汉字的高频词没有优势，而且会显著放大索引。当前方案只需要托管 C# 代码，Native AOT 不引入额外原生分词库。

## 4. 索引结构与后台重建

完整正文索引最初在结构版本 **7** 引入；当前数据库结构版本是 **9**（v8 本地导入邮件标记，v9 文件夹目录）。相关表：

- `Emails.Recipients` / `Emails.Cc`：同步 ENVELOPE 时保存平铺后的收件人、抄送。
- `EmailSearchDocuments`：每封邮件一行，保存六个规范化索引列、正文纯文本、附件名、收件人 / 抄送显示文本、是否有附件、用于避免重复写入的内容键。
- `EmailSearchDocuments_FTS`：FTS5 外部内容表，只索引 `SubjectIndex`、`SenderIndex`、`RecipientIndex`、`CcIndex`、`BodyIndex`、`AttachmentIndex`。
- `EmailSearchIndexQueue`：等待建立完整正文索引的邮件队列；`QueueVersion` 在每次重新入队时递增，索引器只删除自己开始处理时的版本，避免“处理期间正文刚好下载完成”被旧的索引完成操作误删。

触发器规则：

- 新增邮件、元数据变化、摘要变化、`.eml` 路径 / 大小 / 下载状态变化都会把邮件放入队列。
- 删除邮件或删除账号会同时删除队列和搜索文档。
- 从 v6 或更早版本升级时，已有邮件全部入队；迁移本身不解析大正文，避免启动时长时间阻塞。

后台索引器 `MailSearchIndexer` 每批处理 50 封：

- `.eml` 已完整下载：从本地文件解析正文、附件名、收件人和抄送。
- `.eml` 尚未下载：先索引主题、地址和已有摘要，让邮件尽早可搜；完整 `.eml` 落地后触发器会重新入队，再补完整正文和附件名。
- `.eml` 缺失或损坏：仍索引主题、地址和已有摘要，但这封邮件留在队列中并记录错误类型，搜索结果继续提示“索引建立中，结果可能不全”；不会每秒重复解析同一个已知坏文件，只有邮件行再次变化时才重新入队。

## 5. 查询实现（`KeeprawMail.Core`）

- `Search/MailSearchQuery.cs`：解析语法并生成 FTS5 MATCH 表达式。每个词都是双引号 FTS 字符串，内部双引号成对转义；列名来自白名单。英文普通词加 `*` 做前缀；CJK 先规范化再按短语匹配；末尾是单个 CJK 字时使用前缀匹配。
- `Storage/EmailStore.Search.cs`：`SearchAsync(query, limit, offset, ct, scope)` 用同一个 WHERE 做 `COUNT(*)` 和一页 `SELECT`。`scope` 为空时保持默认行为：搜索所有账号、所有已同步文件夹；界面勾选“仅当前文件夹”时传入与列表相同的 `MailListScope`，不另外拼一套筛选：

```sql
SELECT <邮件列>
FROM Emails e JOIN EmailSearchDocuments d ON d.EmailId = e.Id
WHERE d.rowid IN (
  SELECT rowid FROM EmailSearchDocuments_FTS WHERE EmailSearchDocuments_FTS MATCH $F0
)
  AND d.HasAttachment = 1              -- 仅 has:attachment 时
  AND julianday(e.Date) >= julianday($Qn) -- 仅 after: 时；before:/after: 按本机日期换算成 UTC 边界
  AND (e.Mailbox = $Qn OR (e.Mailbox = 'INBOX' COLLATE NOCASE AND $Qn = 'INBOX' COLLATE NOCASE)) -- 仅 in: 时；INBOX 以外精确匹配
ORDER BY julianday(Date) DESC, Date DESC, Id DESC
LIMIT $Limit OFFSET $Offset
```

- 所有用户输入都通过参数绑定；SQL 文本中只有固定片段、白名单列名和参数名。
- SQLite VM progress handler 检查取消令牌；连续快速搜索时仍由 `LatestOnlyRunner` 只采用最后一次结果。
- 搜索结果会读取同一批邮件的 `BodyText` / `AttachmentNames`，由 `SearchContextBuilder` 取第一个命中位置前后约 70 个字符作为上下文，并返回 UTF-16 高亮范围。CJK 高亮匹配忽略标点差异，但英文 `a` 等真实文字不会被跳过。

## 6. 界面行为（`KeeprawMail`）

- 搜索框按 Enter 或点击放大镜才搜索；清空搜索框或点击“清除搜索”恢复统一收件箱。
- 搜索结果每次加载 200 封，底部“加载更多结果”每次追加 200 封。
- 每个搜索结果显示命中处上下文，并用 WinUI `TextBlock.TextHighlighters` 高亮命中词；正文不放进 WebView2 列表项。
- 索引队列非空时，结果标题追加“索引建立中，结果可能不全”。
- 无匹配时显示搜索范围说明；搜索失败显示失败提示，不显示假成功。
- 搜索框旁有“仅当前文件夹”开关：不勾选时仍搜索所有已同步文件夹；勾选时，“全部收件箱”限定所有账号 INBOX，选中某个文件夹时限定该账号该文件夹。不勾选时仍可用 `in:` 手动指定文件夹；勾选时 `in:` 与当前文件夹条件同时生效。
- 同步完成后仍保留关键词并重新执行本地搜索。
- 搜索结果像普通邮件一样打开：按邮件自己的 `AccountId / Mailbox / ImapUid` 读取本地 `.eml`；尚未下载完整原文时优先下载这一封。
- `Ctrl+E` 聚焦搜索框。限制不变：焦点在 WebView2 正文内部时按键由 WebView2 处理。

## 7. 10 万封实测

测试：`Performance_100000Mails_FullBodyChinese`。测试用真实 SQLite + FTS5 + 生产 CJK 规范化函数直接造 10 万条索引文档；这样测的是**查询耗时**，不把 MIME 解析和文件 IO 的索引重建时间混入查询数字。合成正文 UTF-8 平均约 5 KiB，分布在 3 个账号、INBOX / Sent。数字含 `COUNT(*)`、首页 200 封读取和命中上下文生成；每个查询跑 5 次。

本机 Windows（2026-12-07，Release）实测：

| 查询 | 匹配数 | 返回 | 中位耗时 | 最大耗时 |
| --- | ---: | ---: | ---: | ---: |
| `发票` | 14306 | 200 | 111 ms | 127 ms |
| `电子发票` | 5000 | 200 | 59 ms | 66 ms |
| `票` | 14306 | 200 | 110 ms | 114 ms |
| `订单 退款` | 5000 | 200 | 55 ms | 57 ms |
| `发票 invoice` | 14306 | 200 | 125 ms | 129 ms |
| `"您好，张经理"` | 5000 | 200 | 62 ms | 64 ms |
| `不存在的词` | 0 | 0 | 1 ms | 1 ms |

同一实测写入 100000 封元数据用 2552 ms；批量建立完整正文索引文档用 31473 ms。搜索全程只读本地 SQLite，IMAP 请求数 = 0，下载字节 = 0。Linux CI 每次也会重新生成并上传 `search-performance-metrics.txt`；不同机器数字会变，文档这里只记录本机实测，不写估计。

## 8. 回归覆盖

自动化测试覆盖：

- 两字词、单字、中英混排、繁体、日文假名、带标点中文短语、扩展区汉字。
- 正文超过原 280 字摘要长度后仍可搜。
- `to:`、`cc:`、`filename:`、`has:attachment`、`before:`、`after:`、`in:`。
- 队列未建完时搜索可用并返回“索引建立中”；索引完成后该提示消失。
- 命中上下文和高亮范围。
- v2 旧库升级到 v7 不丢账号、邮件、`.eml` 或凭据；旧邮件进入后台索引队列。
- 删除邮件 / 删除账号后搜索文档同步删除；FTS5 `integrity-check` 通过。

## 9. 附件解析与搜索字段的一致性

任务 7 后 `LocalMailReader` 同时给搜索索引和阅读页返回附件清单。搜索索引里的 `AttachmentNames` / `HasAttachment` 描述的是可保存附件，`cid:` 内嵌图片不算附件；这保证 `filename:`、`has:attachment` 与阅读页附件栏看到的是同一套 MIME 解析结果。`Emails.HasAttachment` 是列表回形针标记，`EmailSearchDocuments.HasAttachment` 是搜索过滤标记；两表都有同名列，搜索 SQL 必须显式使用 `e.` / `d.` 前缀，避免 SQLite 报列名歧义。
