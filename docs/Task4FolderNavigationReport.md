# 任务 4：文件夹导航与全文件夹同步审查报告

本报告按实际完成顺序记录，方便逐步审查。只记录已经做过的事；没有真实 Windows 桌面和真实邮箱的项目不写“已验证”。

## 1. 开工核对

- 旧实现确实只同步 INBOX、Sent、Drafts、Trash、Junk、Archive 六类：`KeeprawMail/Services/ImapService.cs` 原来的 `GetFoldersToSyncAsync` 只调用 `GetFolder(SpecialFolder...)`，用户自建文件夹不会被发现。
- `MailKitImapSession.ListMailboxesAsync` 已经能枚举个人命名空间下的可选中文件夹，但角色只识别 Inbox / Trash / Archive。
- 任务 1 后旧的 8 KiB 网络预览和 `GetPreviewCandidatesAsync` 已不存在。因此“列表查询和预览候选仍共用同一套筛选”里的“预览候选”是过期说法；本任务保留其原则，改成“列表查询与仅当前文件夹搜索共用 `MailListScope`”。

## 2. 文件夹目录与数据库迁移

- `RemoteMailboxRole` 增加 Sent / Drafts / Junk：`KeeprawMail.Core/Imap/ImapSessionContracts.cs`。
- `MailKitImapSession` 优先使用服务器 SPECIAL-USE 属性；没有属性时按常见英文、Gmail、中文名称补认：`KeeprawMail.Core/Imap/MailKitImapSession.cs`。
- 数据库结构版本从 8 升到 9，新增 `Mailboxes(AccountId, Name, Role, Selectable)`：`KeeprawMail.Core/Storage/EmailStore.cs`。
- v9 迁移只从已有 `Emails` 回填文件夹名和可推断角色；不在迁移里删除任何账号、邮件、`.eml`、正文缓存或凭据。
- 新增 `EmailStore.Mailboxes.cs`：
  - 读取单账号 / 全部账号文件夹；
  - 读取每个文件夹未读数；
  - `SyncMailboxCatalogAsync` 在一次 SQLite 事务里新增 / 更新服务器文件夹，并处理服务器上消失的文件夹。
- 服务器文件夹消失时：删除该文件夹的服务器邮件索引、搜索文档（触发器 / 外键路径）、同步状态；数据库提交后删除对应 `.eml`。`IsLocal` 的导入邮件不是服务器邮件，不会被这一步删除。
- IMAP LIST 没有稳定文件夹身份，所以“改名”按协议实际可见结果处理：旧名称消失、新名称出现。本地旧服务器邮件清理，新文件夹重新同步。这一点已写进 `docs/SyncDesign.md`。

## 3. 全文件夹同步、INBOX 优先、Gmail All Mail

- 删除旧的“六个特殊文件夹”同步清单。`ImapService.ConnectForSyncAsync` 现在创建同一个认证会话后用 `ListMailboxesAsync` 列全部可选中文件夹。
- `MailboxSyncPlan` 只决定哪些文件夹进入邮件同步：
  - 默认排除 `[Gmail]/All Mail`；
  - 用户在设置中开启后不排除；
  - 其它服务商普通 `Archive` 不受影响。
- 文件夹目录仍保存全部可选中文件夹，包括默认不同步的 Gmail All Mail。
- `AccountSyncService` 在文件夹循环前先核对文件夹目录，再把 INBOX 排第一，其它文件夹按名称排序。这样首次同步很多文件夹时，先同步收件箱，其它文件夹排在后面。INBOX 的 `Done` 进度一返回，界面就先刷新一次列表，不等几十 / 几百个其它文件夹全部完成。
- 没有新增网络连接路径：仍走 `ImapService.ConnectAsync` / `NetworkClientFactory` / `TlsPolicy` / `TokenManager`，同一个连接完成 LIST 和本轮文件夹同步。

## 4. 列表与搜索范围

- 新增 `MailListScope`：`KeeprawMail.Core/Storage/MailListScope.cs`。
  - `AllInboxes` 表示原来的统一收件箱；
  - 文件夹范围表示 `AccountId + Mailbox`；
  - INBOX 按 IMAP 规则不区分大小写，其它文件夹精确匹配。
- `EmailStore.GetPageAsync` 的 COUNT 和 SELECT 使用同一个范围条件。
- `EmailStore.SearchAsync` 增加可选 scope；不传时仍搜索所有已同步文件夹，传入时只搜当前列表范围。
- 搜索框旁新增“仅当前文件夹”开关。勾选后如果当前已有搜索，会立即重新搜索；不勾选保持原有全局本地搜索。

## 5. 界面与设置

- `MailPage.xaml` 左侧新增文件夹面板：
  - 顶部“全部收件箱”；
  - 下面按账号分组；
  - 账号名加粗；
  - 文件夹缩进；
  - 右侧显示未读数。
- 点击文件夹后清除当前搜索状态并显示该文件夹；点击“全部收件箱”恢复所有账号 INBOX。
- 邮件标记已读 / 未读成功后立即刷新文件夹未读数；删除 / 归档 / 移动成功后的列表刷新也会重读文件夹面板。
- 设置页账号“下载设置”新增“同步 Gmail 的 [Gmail]/All Mail”开关，保存在应用设置表，键为 `IncludeGmailAllMail:<账号ID>`；默认关闭，下一次账号同步生效。
- WinUI XAML 编译时发现 `Grid` 不能使用 `IsEnabled` 绑定（XamlCompiler 直接退出且不输出有用错误）。最终实现不使用这个属性；账号标题由 View 在点击时跳回当前有效文件夹，业务上不会被当成文件夹加载。

## 6. 自动化测试

新增 `KeeprawMail.Core.Tests/Sync/MailboxCatalogTests.cs`，覆盖：

1. 服务器新增文件夹后，本地目录出现且邮件同步；
2. 服务器文件夹改名后，旧名称本地数据消失、新名称出现；
3. 服务器文件夹删除后，本地邮件行、同步状态、搜索文档、已下载 `.eml` 删除；
4. Inbox / Sent / Drafts / Junk / Trash 角色保存（另用真实 MailKit + `ScriptedImapServer` 验证 SPECIAL-USE 属性和自定义文件夹）；
5. Gmail All Mail 默认排除、设置开启后包含；
6. 输入顺序混乱时 INBOX 仍第一个同步；
7. 列表分页和当前文件夹搜索使用同一个 `MailListScope`，包括账号内 INBOX 范围。

另更新迁移测试：结构版本断言为 9，并断言旧库会回填 INBOX 文件夹目录。

本机实际运行：

```text
dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore
Passed! - Failed: 0, Passed: 329, Skipped: 0, Total: 329, Duration: 2 m 6 s
```

WinUI 构建实际运行：

```text
dotnet build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore
Build succeeded. 0 Error(s), 10 Warning(s)
```

10 个警告是仓库已有的 C# 警告（ComposePage / MailPage 的可空与 async 警告），本任务没有新增错误。

## 7. 文档与人工验收

- `docs/SyncDesign.md` 增加文件夹目录、文件夹改名 / 删除语义、INBOX 优先、Gmail All Mail、`MailListScope` 与“预览候选”过时说明。
- `docs/SearchDesign.md` 更新当前结构版本，并写明“仅当前文件夹”与 `in:` 的关系。
- `docs/WindowsManualVerification.md` 增加第 22 节，状态为“待人工验证”。

## 8. 明确边界

- 没有实现文件夹树形缩进 / 折叠；本任务只做按账号分组的平面文件夹列表。
- Gmail All Mail 默认不同步。若用户先开启、下载后又关闭，已经下载到本机的邮件不会被开关本身删除；这一点已写进设计和人工验收。
- 文件夹改名无法沿用旧 `.eml`，因为 IMAP LIST 不暴露稳定文件夹身份；新文件夹按服务器状态重新同步。
- 没有恢复旧的 8 KiB 网络预览候选系统；它与任务 1 的本地优先方向冲突。
- 备份恢复不单独拷贝 `Mailboxes` 表；恢复邮件行后由同一段回填 SQL 重建文件夹目录，下一次服务器 LIST 再按服务器真实情况核对。
