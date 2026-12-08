# 任务 8 审查报告：自动收信、通知与系统托盘

状态：实现已完成，最终全量测试 / WinUI 构建结果见文末。本文按实际完成顺序记录，便于逐步审查。

## 1. 开工核对

已按要求重新读取：

- `docs/SyncDesign.md`
- `docs/SearchDesign.md`
- `docs/CredentialStorage.md`
- `docs/ProxyConfiguration.md`
- `docs/WindowsManualVerification.md`
- `.github/workflows/ci.yml`
- 本任务点名的 `KeeprawMail/Views/SettingsPage.xaml`，以及同步、连接、主窗口相关源文件

核对结论：代码里原来没有 IMAP IDLE、轮询定时器、Windows 通知注册、系统托盘或关闭窗口拦截；设置页只有一个未接功能的 `Notifications` 开关。手动同步已经集中在 `AccountSyncService`，并且该服务内部有按账号串行化，所以这次没有另写一套同步逻辑。

## 2. Core 自动收信协调器

- `KeeprawMail.Core/Receiving/AutoReceive.cs:52` 新增 `AutoReceiveService`：每个账号一条后台循环。
- `KeeprawMail.Core/Receiving/AutoReceive.cs:10` 的注释明确了关键边界：IDLE 连接只观察 INBOX，不写本地同步游标；真正写游标的是普通账号同步。
- `KeeprawMail.Core/Receiving/AutoReceive.cs:131` 先做一次普通增量同步；如果应用关闭期间到达新邮件，这次同步也会通过 `RaiseNewMail` 产生通知，但首次基线仍不会把历史邮件当新邮件。
- `KeeprawMail.Core/Receiving/AutoReceive.cs:143` 服务器支持 IDLE 时进入 IDLE；`:154` 不支持 IDLE 时按设置间隔轮询。
- `KeeprawMail.Core/Receiving/AutoReceive.cs:174` 连接 / 同步异常后按逐步拉长的间隔重连；`:169` 识别 Refresh Token 失效并进入“需要重新授权”，不再无意义重试。

## 3. IDLE 协议实现和“同步后到进入 IDLE 前”的边界

- `KeeprawMail.Core/Imap/MailKitImapSession.cs:45` 从 MailKit capabilities 判断服务器是否支持 IDLE。
- `KeeprawMail.Core/Imap/MailKitImapSession.cs:256` 打开 INBOX 并记录 `UIDNEXT-1`；`:264` 用 MailKit `IdleAsync` 等待 `CountChanged`。
- `KeeprawMail.Core/Sync/MailboxSyncEngine.cs:50` 每次文件夹同步返回最后的 UID 游标；`KeeprawMail.Core/Sync/AccountSyncReport.cs:32` 汇总成每个文件夹的 `UidCursors`。
- `KeeprawMail.Core/Receiving/AutoReceive.cs:145` 每次进入 IDLE 前比较 IDLE 看到的 INBOX 最高 UID 和刚同步的游标。邮件如果恰好在“同步完成后、进入 IDLE 前”到达，会先补同步，不会一直等不到推送。
- IDLE 默认每 2 分钟结束并重新进入一次（`KeeprawMail.Core/Receiving/AutoReceive.cs:25`）。这不是用它替代推送，而是给休眠唤醒后的半开连接一个 bounded 恢复时间。

审查时修过的问题：第一版没有 UID 游标比较。测试暴露出“首次同步结果刚写入、但后台循环还没进 IDLE 时追加邮件”可能收不到推送；后来补了 `UidCursors` 和进入 IDLE 前比较，并增加确定性测试。

## 4. 新邮件 Id 的产生规则

- `KeeprawMail.Core/Sync/MailboxSyncEngine.cs:233` 只在增量同步真正写入新邮件时记录 `NewMessageIds`。
- 首次基线故意不填这个列表，避免第一次添加账号时给历史邮件连发通知。
- `KeeprawMail.Core/Sync/AccountSyncService.cs:88` 把各文件夹的新邮件 Id 汇总进账号报告。
- 通知事件只携带本地邮件 Id，不携带密码、Token、授权码或邮件正文。

## 5. 假服务器与自动化测试

`KeeprawMail.Core.Tests/Fakes/ScriptedImapServer.cs` 增加了：

- IDLE capability 与 `IDLE / DONE` 交互；
- 新邮件追加时向 IDLE 连接发送 `EXISTS`；
- `DropConnections` 模拟服务器 / 网络掐断连接；
- XOAUTH2 校验与 `OAuthAttempts` 记录，用于确认刷新后的 Token 真的用于重连。

测试在 `KeeprawMail.Core.Tests/Sync/AutoReceiveTests.cs`：

- `:90` IDLE 推送触发增量同步，只报告新到的一封；
- `:114` 应用离线期间到达的邮件，在下一次启动后的第一次增量同步产生通知；
- `:141` “同步完成后、进入 IDLE 前”到达的邮件通过 UID 比较补同步；
- `:178` 服务器不支持 IDLE 时按轮询间隔同步，且不发 IDLE 命令；
- `:202` IDLE 连接被掐断后自动重连，状态出现过“重连中”再回“在线”；
- `:226` 保存的 access token 过期后，重连时刷新并用新 token 认证。
- Refresh Token 被拒绝时进入“需要重新授权”，后台循环停止，不再反复无效重试。

这些测试全部使用本地 `ScriptedImapServer`，不连接真实邮箱。

## 6. WinUI 状态栏与账号串行化

- `KeeprawMail/ViewModels/MainViewModel.cs:674` 创建并校对每个账号的自动收信循环；账号删除后停止，新账号出现后启动。审查时发现列表刷新可能并发进入这里，已加 `_autoReceiveGate`，避免并发创建两套后台 IDLE 循环。
- `KeeprawMail/ViewModels/MainViewModel.cs:718` 自动收信触发的是同一个 `SyncService` 和同一个 `ImapService.ConnectForSyncAsync`，所以代理、TLS、TokenManager 和文件夹选择与手动同步一致。
- `KeeprawMail/ViewModels/MainViewModel.cs:721` 状态栏按账号显示“在线 / 重连中 / 需要重新授权”；通知注册失败原因也放在同一区域。
- `KeeprawMail/Views/MailPage.xaml:396` 的状态栏新增自动收信文本。
- `KeeprawMail/Views/SettingsPage.xaml.cs` 保存全局代理、账号代理或轮询间隔后会重启相应自动收信连接；Gmail 重新授权成功后立即重启该账号循环，不依赖用户再点“立即同步”。

串行化结论：IDLE 连接不调用 `MailboxSyncEngine`，因此不保存 `MailboxSyncState`。所有真正推进游标的自动 / 手动同步都走同一个 `AccountSyncService` 实例，原有 `AccountCriticalSection` 测试继续覆盖“同一账号串行”。

## 7. Windows 通知和点击打开邮件

- `KeeprawMail/Services/WindowsNotificationService.cs:17` 注册 Windows App SDK 通知；失败原因返回给界面，不阻断启动。
- `KeeprawMail/Services/WindowsNotificationService.cs:38` 通知包含发件人、主题、摘要和本地邮件 Id；XML 文本经过转义。
- `KeeprawMail/Services/WindowsNotificationService.cs:59` 点击通知解析本地邮件 Id，不在这里联网。
- `KeeprawMail/App.xaml.cs:49` 应用启动时注册通知并订阅点击事件。
- `KeeprawMail/Data/DatabaseContext.cs` 新增按本地 Id 读取邮件；`KeeprawMail/MainWindow.xaml.cs:113` 恢复窗口并调用 `MailPage.OpenEmailByIdAsync`；`KeeprawMail/Views/MailPage.xaml.cs` 从数据库直接打开该邮件，即使它不在当前列表分页里。
- `KeeprawMail.Core/Storage/EmailStore.cs` 的 `GetByIdsAsync` 对多封新邮件按 500 个参数一批读取，避免离线很久后的一次批量通知碰到 SQLite 变量上限。
- `KeeprawMail/ViewModels/MainViewModel.cs:751` 发送通知前遵守设置开关；如果摘要需要完整 `.eml`，走现有 `RawMessageDownloader` 本机落地路径，失败会把原因显示到状态栏。

## 8. 系统托盘、未读数、直接退出和开机自启

- `KeeprawMail/Services/TrayIconService.cs:11` 用原生 Win32 `Shell_NotifyIconW`、隐藏消息窗口和 GDI 位图实现托盘，没有引入第三方托盘控件或额外浏览器组件。
- `KeeprawMail/Services/TrayIconService.cs:65` 动态生成带未读数的 32x32 图标；`:114` 右键菜单提供“打开 KeeprawMail / 退出”。
- `KeeprawMail/MainWindow.xaml.cs:99` 拦截窗口关闭：默认取消关闭并隐藏到托盘；设置为直接退出或托盘菜单选择退出时才真正关闭。审查时又补了两点：启动前先读出关闭行为，避免设置加载前误用默认值；托盘创建失败时不直接消失，而是让用户选“直接退出”或“返回”。
- `KeeprawMail/MainWindow.xaml.cs:47` 托盘未读数来自所有账号 INBOX 的本地未读汇总。
- `KeeprawMail/MainWindow.xaml.cs:122` 真正关闭时释放托盘图标并停止自动收信循环。
- `KeeprawMail/Services/StartupRegistration.cs:6` 开机自启只写当前用户 Run 键，不写系统目录、不需要管理员权限。
- `KeeprawMail/KeeprawMail.csproj` 只为这个原生托盘实现开启 unsafe code；没有新增第三方依赖。

## 9. 设置页接线

`KeeprawMail/Views/SettingsPage.xaml:20` 起新增 / 接通：

- “新邮件通知”开关真正保存并控制通知；
- “关闭窗口时最小化到系统托盘继续收信”开关；
- “开机自动启动”开关；
- 1–120 分钟的轮询间隔，保存后重启自动收信循环。

通知、托盘行为和轮询间隔存储在 `KeeprawMail/Services/SettingsService.cs:168` 起；开机自启以注册表 Run 键本身为准，不另存一份可能失真的数据库状态。没有数据库结构版本变化，因为这些值使用已有设置表；没有删除账号、邮件、正文缓存或凭据。

## 10. 文档和人工验收

- `docs/SyncDesign.md` 增加第 14 节，说明自动收信、UID 边界、串行化、通知和托盘设计。
- `docs/WindowsManualVerification.md` 增加第 25 节，状态“待人工验证”，覆盖真实 Windows 下的自动收信、断网 / 休眠 / 代理、通知点击、托盘未读数、退出和开机自启。
- 我没有真实 Windows 桌面和真实邮箱，所以没有把这些项目写成“已验证”。

## 11. 本机测试记录

已实际运行的 targeted 测试：

`dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore --filter AutoReceiveTests -v:m`

结果：7 通过、0 失败、0 跳过。

最终全量测试命令（最后一次 Core 代码修改之后运行）：

`dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore -v:m`

结果：367 通过、0 失败、0 跳过。

最终 WinUI 构建命令（最后一次代码修改之后运行）：

`dotnet build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore -v:m`

结果：0 警告、0 错误。

另运行 Core 的 IL 警告即失败构建：

`dotnet build KeeprawMail.Core/KeeprawMail.Core.csproj -c Release -warnaserror:IL2026,IL2046,IL2057,IL2067,IL2070,IL2072,IL2075,IL2087,IL2090,IL2091,IL3050,IL3051 --no-restore -v:m`

结果：0 警告、0 错误。

GitHub CI：在 PR 检查里查看 Linux / Windows 两个任务结果；Windows 任务还包含 Native AOT 发布，不能只用本机普通构建替代。
