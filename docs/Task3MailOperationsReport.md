# 任务 3 审查报告：邮件操作服务器与本地一致

本报告按实施顺序写清每一步做了什么、为什么这样做、哪里能核对、哪些已经自动化测试、哪些只能人工验收。只写本 PR 真正做过的内容。

## 1. 协议能力扩展

完成内容：

- `IImapMailSession` 增加文件夹发现、批量已读 / 未读、批量星标、批量移动、永久删除能力：`KeeprawMail.Core/Imap/ImapSessionContracts.cs:81-96`。
- 移动返回 COPYUID 的源 UID → 目标 UID 映射；没有 UIDPLUS 时拒绝移动和永久删除，因为无法可靠维护本地 UID，也无法安全地只 EXPUNGE 指定 UID：`KeeprawMail.Core/Imap/MailKitImapSession.cs:210-240`。
- 文件夹角色优先用服务器 SPECIAL-USE；没有标记时识别常见 Trash / Archive / Gmail 名称：`KeeprawMail.Core/Imap/MailKitImapSession.cs:149-190`。

为什么这么改：删除和移动不是“改一个字符串字段”。IMAP 移动后 UID 会变；如果不知道新 UID，本地索引就会和服务器事实脱节。

## 2. 测试假服务器补齐真实写操作

完成内容：

- `ScriptedImapServer` 支持 `UID STORE`、`UID COPY`、`UID MOVE`、`UID EXPUNGE`、`NAMESPACE`、SPECIAL-USE 文件夹属性、COPYUID 返回和写操作故障注入：`KeeprawMail.Core.Tests/Fakes/ScriptedImapServer.cs:213-243`、`283-382`。
- 服务器拒绝（`NO`）和断线（`DROP`）都能按命令注入：`KeeprawMail.Core.Tests/Fakes/ScriptedImapServer.cs:74-75`。

为什么这么改：任务要求验证“成功、服务器拒绝、断网”三种情况；这些都必须走真实 MailKit 客户端和真实 IMAP 命令，不能只在内存假对象里假设命令成功。

## 3. Core 邮件操作服务

完成内容：

- 新增 `MailOperationService`：`KeeprawMail.Core/Operations/MailOperationService.cs:23`。
- 删除：不在废纸篓则批量移动到废纸篓；已在废纸篓则 `\Deleted` + `UID EXPUNGE`：`KeeprawMail.Core/Operations/MailOperationService.cs:105-170`。
- 归档：Gmail / 非 Gmail 都使用服务器发现的归档文件夹；找不到时不发命令并返回明确中文错误：`KeeprawMail.Core/Operations/MailOperationService.cs:45-51`。
- 移动到指定文件夹：`KeeprawMail.Core/Operations/MailOperationService.cs:53-57`。
- 已读 / 未读、加 / 去星标：`KeeprawMail.Core/Operations/MailOperationService.cs:60-64`。
- 同一账号、同一文件夹的一批 UID 只发一条批量命令；一批操作只开一条账号会话：`KeeprawMail.Core/Operations/MailOperationService.cs:209-277`。
- 服务器异常时这一批直接全部标记失败，本地不改：`KeeprawMail.Core/Operations/MailOperationService.cs:227-243`、`298-318`。

为什么这么改：用户要的是服务器和本地都真的生效。先把服务器改成功，再改本地；如果服务器没成功，本地就不能先改，否则断网或服务器拒绝后界面会说谎。

## 4. 本地事务与 `.eml`

完成内容：

- Flags 在一个 SQLite 事务中更新：`KeeprawMail.Core/Storage/EmailStore.Operations.cs:17-48`。
- 永久删除在一个事务中删除 `Emails` 行；已有触发器同事务删除搜索文档，返回 `.eml` 路径供事务提交后安全删除：`KeeprawMail.Core/Storage/EmailStore.Operations.cs:52-91`。
- 移动在一个事务中写入目标 `账号|文件夹|新UID` 行、迁移搜索文档 `EmailId`、删除源行：`KeeprawMail.Core/Storage/EmailStore.Operations.cs:96-177`。
- 移动前把完整 `.eml` 复制到目标 UID 路径；事务提交后删除源 `.eml`，删除失败进入已有 `PendingCleanup` 机制：`KeeprawMail.Core/Operations/MailOperationService.cs:244-276`。
- Gmail 目标文件夹可能已经有同一封邮件；本地移动逻辑按本地完整程度保留最有用的正文索引，不重复建行：`KeeprawMail.Core/Storage/EmailStore.Operations.cs:104-118`。

为什么搜索文档直接迁移：移动不改变正文内容，只改变所属邮件 ID。直接在同一事务改 `EmailId` 后，移动完成立刻还能搜到；不必等后台全文索引重建。

## 5. 按账号串行化

完成内容：

- 新增 `AccountCriticalSection`：`KeeprawMail.Core/Sync/AccountCriticalSection.cs:9-25`。
- 同步服务可接入这个锁：`KeeprawMail.Core/Sync/AccountSyncService.cs:44-52`。
- WinUI 里同步和邮件操作共用同一个实例：`KeeprawMail/ViewModels/MainViewModel.cs:264`、`273-281`、`762-768`。

为什么这么改：`SingleFlight` 的语义是“同一个同步重复触发就合并”，不能把删除和移动也合并掉。邮件操作需要排队，不是合并。

边界说明：后台完整下载本来就会建立自己的连接。这个 PR 保证的是同步与邮件写操作共用连接组装路径并按账号排队；它没有改成长期常驻的每账号 IMAP 连接池。

## 6. WinUI 接入

完成内容：

- 邮件列表改为 Extended 多选：`KeeprawMail/Views/MailPage.xaml:142-145`。
- 工具栏新增 Archive、Move、Mark as Read；Delete 和 Mark as Unread 改为批量操作：`KeeprawMail/Views/MailPage.xaml:47-71`。
- ViewModel 调用 Core 服务，不再自己打开一封一连接的 `ImapService`：`KeeprawMail/ViewModels/MainViewModel.cs:774-792`。
- 删除 / 归档 / 移动先乐观移除；失败邮件按原位置放回，成功邮件从数据库刷新出新 UID / 新文件夹：`KeeprawMail/ViewModels/MainViewModel.cs:795-889`。
- 标记已读 / 未读 / 星标不先改界面，服务器和本地都成功后才改：`KeeprawMail/ViewModels/MainViewModel.cs:784-788`。
- 打开未读邮件时也走同一个服务器优先的已读操作：`KeeprawMail/ViewModels/MainViewModel.cs:900-905`。
- 失败原因用 ContentDialog 逐封显示：`KeeprawMail/Views/MailPage.xaml.cs:63-75`。
- 删除 / 移动成功后关闭仍指向旧邮件 ID 的阅读标签页：`KeeprawMail/Views/MailPage.xaml.cs:77-98`。
- Move 对话框列服务器真实文件夹；跨账号多选按账号分组选择目标：`KeeprawMail/Views/MailPage.xaml.cs:562-610`。
- 旧 `ImapService` 里只改服务器、失败吞掉的一组单封操作方法已删除；`ImapService` 现在只负责连接组装：`KeeprawMail/Services/ImapService.cs`。
- 旧 `DatabaseContext` 中“只改本地、不管服务器”的 `UpdateEmailReadStatusAsync` / `UpdateEmailStarredStatusAsync` / `DeleteEmailAsync` 已删除，避免以后再误入本地-only 路径：`KeeprawMail/Data/DatabaseContext.cs`。

为什么这么改：界面不能再先把邮件删掉再“后台试试看”。失败必须让用户看到，并且列表回到真实状态。

## 7. 自动化测试

测试文件：`KeeprawMail.Core.Tests/Sync/MailOperationTests.cs`。

覆盖情况：

- 删除成功：批量进废纸篓；服务器、SQLite、`.eml`、搜索文档一致；三封邮件只用一条连接和一个批量 `UID MOVE`：`84-117`。
- 删除服务器拒绝 / 断网：本地和服务器都不变：`120-140`。
- 已在废纸篓再删除：永久删除，服务器行、本地行和 `.eml` 都消失：`142-158`。
- 移动成功：批量 UID、完整 `.eml` 字节一致、本地旧 ID 消失：`161-179`。
- 移动时服务器只返回部分 UID 映射：已映射邮件落库，未映射邮件本地不动并逐封报告：`182-201`。
- 移动服务器拒绝 / 断网：本地和服务器都不变：`205-219`。
- Gmail 归档进 `[Gmail]/All Mail`：`222-237`。
- 非 Gmail 没有 Archive：发命令前明确失败：`238-253`。
- 归档服务器拒绝 / 断网：本地和服务器都不变：`254-268`。
- 标记已读和未读成功，且各为一个批量 `UID STORE`：`271-291`。
- 标记已读服务器拒绝 / 断网：本地和服务器都不变：`292-305`。
- 加星和去星成功：`306-323`。
- 加星服务器拒绝 / 断网：本地和服务器都不变：`324-336`。

本机实际运行命令：

```text
dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore
```

结果：310 通过、0 失败、0 跳过。这里包括任务 3 新增的 18 个邮件操作测试、1 个按账号串行化测试和原有全部核心测试。

另运行过：

```text
dotnet build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore
```

结果：构建成功、0 错误、10 个既有 C# 警告。CI 的 Linux 与 Windows（含 Native AOT）结果以 GitHub 页面为准。

## 8. 文档与人工验收

- 新设计文档：`docs/MailOperationsDesign.md`。
- Windows 手工验收新增第 20 节：`docs/WindowsManualVerification.md`，状态“待人工验证”。

我没有真实 Windows 桌面和真实邮箱，所以没有写“界面已验证”。需要人工重点验收：多选手势、ContentDialog 错误显示、文件夹选择、真实 Gmail Archive / All Mail 行为、真实服务器拒绝或断网后的列表回滚。