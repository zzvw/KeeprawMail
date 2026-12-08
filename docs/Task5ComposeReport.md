# 任务 5：写信、回复、转发、发件箱与服务器草稿审查报告

本报告按实现顺序记录改动，方便审查。行号以本 PR 工作区为准。

## 1. 开工核对到的事实

- 旧发送逻辑直接在 `MailPage.xaml.cs` 里组 `MimeMessage`，只支持一个收件人，纯文本部分是固定英文，不带回复头，不入队，也不 APPEND 已发送。
- `ComposePage.xaml(.cs)` 没有任何运行入口；本任务已删除这两个文件。
- 原 `ComposeTab.html` 只是简单编辑器；现已改成任务需要的写信界面。

## 2. Core 组信模块

- 新增 `KeeprawMail.Core/Compose/MailComposer.cs:43`：统一把收件人 / 抄送 / 密送、主题、HTML 正文、附件、可选原邮件组成 `MimeMessage`。
- 地址解析支持多个地址和“名字 <地址>”，格式错误抛出用户可读中文错误：`KeeprawMail.Core/Compose/MailComposer.cs:98`。
- 回复 / 回复全部写 `In-Reply-To` 和合并后的 `References`：`KeeprawMail.Core/Compose/MailComposer.cs:110`。
- 回复全部的收件人计算优先 `Reply-To`，并排除自己的地址：`KeeprawMail.Core/Compose/MailComposer.cs:75`。
- 纯文本部分由 HTML 生成，不再使用固定英文占位：`KeeprawMail.Core/Compose/MailComposer.cs:149`。
- 转发复制原邮件附件：`KeeprawMail.Core/Compose/MailComposer.cs:120`。
- 签名只在最终发送时追加；自动保存草稿时不追加，避免草稿反复打开后签名重复。

## 3. 数据库结构版本 10

- 结构版本升到 10：`KeeprawMail.Core/Storage/EmailStore.cs:126`。
- 新增持久化发件箱表：`KeeprawMail.Core/Storage/EmailStore.cs:272`。
- 新增写信草稿映射表：`KeeprawMail.Core/Storage/EmailStore.cs:291`。
- `Accounts` 增加 `DisplayName` / `Signature`，迁移只加列、不删旧数据：`KeeprawMail.Core/Storage/EmailStore.cs:454` 附近。
- 账号仓库读写这两个字段：`KeeprawMail.Core/Storage/AccountRepository.cs:14`、`:105`、`:148`。
- 备份恢复也保留显示名和签名：`KeeprawMail.Core/Backup/MailBackupService.cs:322`、`:444`。
- 删除账号时，发件箱与草稿映射在删除账号行的同一事务里删除，对应目录随后清理：`KeeprawMail.Core/Storage/AccountRepository.cs:252` 附近。

## 4. 发件箱队列

- 新增 `KeeprawMail.Core/Sending/Outbox.cs:192`。
- 入队先把完整邮件写成标准 `.eml`，再插入数据库：`KeeprawMail.Core/Sending/Outbox.cs:203`。
- 队列处理先 SMTP，成功后立刻持久化 `SmtpDone`；再对非 Gmail 账号 IMAP APPEND 到已发送：`KeeprawMail.Core/Sending/Outbox.cs:222`。
- SMTP 已成功但 APPEND 失败时，重试只补 APPEND，不重发 SMTP：同一文件 `:260` 附近。
- 队列行只有在 SMTP 和服务器副本都完成后才删除：同一文件 `:271` 附近。
- 应用退出时停在 Sending 的邮件，下次启动恢复为 Pending：`KeeprawMail.Core/Sending/Outbox.cs:135`。
- Gmail 由服务器自动保存已发送，不重复 APPEND；其它服务商先找 SPECIAL-USE Sent，找不到再试 `Sent` / `Sent Items` / `已发送`：`KeeprawMail.Core/Sending/Outbox.cs:282` 附近。

## 5. 服务器草稿

- 新增 `KeeprawMail.Core/Compose/ServerDraftService.cs:67`。
- 自动保存先写本机 `.eml`，再 APPEND 到服务器 Drafts：`KeeprawMail.Core/Compose/ServerDraftService.cs:78`。
- 更新草稿时先写新版本，再永久删除旧 UID；网络失败不会弄丢刚写好的本机草稿：同一文件 `:94-105`。
- 服务器草稿仍通过普通文件夹同步进入 Drafts 邮件列表，所以草稿列表不是“只能恢复最近一份”。

## 6. IMAP APPEND 通道

- `IImapMailSession` 增加 `AppendMessageAsync`：`KeeprawMail.Core/Imap/ImapSessionContracts.cs`。
- MailKit 实现打开目标文件夹并调用 `AppendAsync`：`KeeprawMail.Core/Imap/MailKitImapSession.cs`。
- `ScriptedImapServer` 能解析真实 APPEND literal 并返回 APPENDUID；`FakeImap` 增加可注入失败的 APPEND；`TlsMailServer` 记录 SMTP DATA 原文，供端到端解析。

## 7. WinUI 接入

- 写信编辑器有收件人 / 抄送 / 密送、主题、附件选择、拖入附件、地址补全：`KeeprawMail/Assets/ComposeTab.html:40-69`、`:150-215`。
- 地址补全候选来自本机已同步邮件的发件人、收件人、抄送，不联网：`KeeprawMail.Core/Storage/EmailStore.Addresses.cs:9`。
- 新建 / 回复 / 转发统一创建同一个写信标签页：`KeeprawMail/Views/MailPage.xaml.cs:793`。
- 回复和回复全部按钮分别进入同一逻辑：`KeeprawMail/Views/MailPage.xaml.cs:735-762`。
- 转发入口：`KeeprawMail/Views/MailPage.xaml.cs:766-781`。
- 发送只负责组信和入队；网络发送由后台发件箱处理：`KeeprawMail/Views/MailPage.xaml.cs:906-945`、`KeeprawMail/ViewModels/MainViewModel.cs:1079`。
- 发件箱后台处理按账号走已有的串行机制，SMTP 仍使用原有 `SmtpService`，没有绕过代理 / TLS / TokenManager：`KeeprawMail/ViewModels/MainViewModel.cs:1099`。
- 状态栏显示发件箱数量；“查看 / 重试”能列出失败原因并重试：`KeeprawMail/Views/MailPage.xaml.cs:212`、`KeeprawMail/Views/MailPage.xaml` 状态栏区域。
- Drafts 文件夹里的邮件点击后回到编辑器，而不是只读打开：`KeeprawMail/Views/MailPage.xaml.cs:258-310`。
- 回复草稿再次编辑时保留原回复头所需的 Message-ID / References：`KeeprawMail/Views/MailPage.xaml.cs:298-310`。
- 设置页增加“显示名 / 签名”对话框：`KeeprawMail/Views/SettingsPage.xaml.cs:311`。

## 8. 自动化测试

新增或扩展的测试：

- 组信：多收件人、中文名字 / 主题、附件、纯文本不是固定英文、回复头、回复全部收件人、转发带附件、空收件人错误、地址补全来源：`KeeprawMail.Core.Tests/MailComposerTests.cs`。
- 发件箱：重启后队列仍在、SMTP 失败保留并可重试、SMTP 成功后 APPEND 失败不重发、Gmail 跳过 APPEND、无 SPECIAL-USE 时按 `Sent Items` 名称回退、`TlsMailServer` SMTP 端到端：`KeeprawMail.Core.Tests/OutboxTests.cs`。
- 服务器草稿：更新只留一份服务器草稿，APPEND 失败时本机草稿仍在，无 SPECIAL-USE 时按 `Drafts` 名称回退：`KeeprawMail.Core.Tests/ServerDraftTests.cs`。
- 真实 MailKit IMAP APPEND 到 `ScriptedImapServer`：`KeeprawMail.Core.Tests/Sync/MailKitSessionTests.cs:96` 附近。
- 账号显示名 / 签名读写：`KeeprawMail.Core.Tests/AccountRepositoryIntegrationTests.cs`。
- 备份恢复显示名 / 签名：`KeeprawMail.Core.Tests/BackupRestoreTests.cs`。
- 删除账号同时删除发件箱 / 草稿映射：`KeeprawMail.Core.Tests/Sync/LegacyUpgradeTests.cs` 的账号删除测试。

## 9. 已发现并处理的问题

- 初版 `JsonArray.Add(string)` 会触发 Native AOT 的 IL2026 / IL3050 警告；已改成显式 `JsonNode` 添加，当前 WinUI Release x64 构建没有 IL 警告。
- 初版 `CreateComposeTabAsync` 没接新参数，WinUI 编译失败；已重写写信标签页状态与消息处理。
- 点击发送时不再同时触发一次异步 autosave，避免“发送删除草稿”和“ autosave 又写回草稿”竞态。
- 同一服务器草稿重复点击会切到已打开的编辑标签页，不再叠多个同草稿编辑器。
- 删除账号会遇到新发件箱 / 草稿表的外键；已纳入同一事务删除并补测试。
- 审查时发现新增 `DisplayName` / `Signature` 后旧密码账号的密码列读取错位；已修正，并用旧结构升级到 v10 的测试覆盖。
- 审查时发现回复 / 转发把原邮件 HTML 直接放进可执行脚本的编辑器；现在编辑器先用 DOMParser 移除脚本、表单、事件属性和 `javascript:` 链接，引用头部字段也做 HTML 编码。
- 审查时发现从 Drafts 打开草稿可能沿用上次的账号选择；现在按邮件自身的 `AccountId` 选择账号。

## 10. 边界和需要人工确认的点

- 点击“取消”表示丢弃这封草稿；这是明确按钮行为。直接关闭标签页则不会主动删除草稿。
- 大附件在 WebView2 内以 base64 传给宿主，会占内存；本任务没有设置附件大小上限。
- 如果服务器不支持 UIDPLUS / APPENDUID，草稿替换拿不到可靠 UID，可能无法删除旧服务器草稿；是否支持取决于真实服务商，仍需人工验收。
- 没有真实 Windows 桌面和真实邮箱；界面布局、WebView2 拖放、真实服务商行为都必须按 `docs/WindowsManualVerification.md` 第 23 节人工验收。

## 11. 本机最终验证记录

- `dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore -v:m`：346 通过、0 失败、0 跳过。
- `dotnet build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore -v:m`：0 错误、0 警告。
- `dotnet build KeeprawMail.Core/KeeprawMail.Core.csproj -c Release --no-restore -v:m -p:IsAotCompatible=true -p:EnableAotAnalyzer=true -p:EnableTrimAnalyzer=true -p:EnableSingleFileAnalyzer=true -warnaserror:IL2026,IL2070,IL2072,IL3050`：0 错误、0 警告。
