# 任务 10 第二部分审查报告：插件宿主与 AI 摘要示例

本文按实际完成顺序记录，方便逐步审查。设计依据是已合并的 `docs/PluginDesign.md`；第一个 MCP PR 已合并，本文只覆盖第二个 PR：插件宿主、权限内网络出口、发送 / 修改删除、界面挂载、示例插件和备份恢复。

## 1. 存储和安装

1. 数据库结构版本升到 13，只新增插件安装实例表和插件非秘密设置表，不删除账号、邮件、正文缓存或凭据：`KeeprawMail.Core/Storage/EmailStore.cs:146`、`KeeprawMail.Core/Storage/EmailStore.cs:289`、`KeeprawMail.Core/Storage/EmailStore.cs:305`。
2. 插件清单手写 `JsonObject` 解析，不用反射式 JSON：入口在 `KeeprawMail.Core/Plugins/PluginManifest.cs:31`；schema / host API 版本、`.exe` 入口、重复 UI id、未知权限、设置类型都在这里校验。
3. 包内路径禁止绝对路径、盘符、`..`、Windows 设备名和非法文件名字符：`KeeprawMail.Core/Plugins/PluginManifest.cs:104`。
4. 安装时把用户选择的文件夹复制到数据目录，不从原位置运行：`KeeprawMail.Core/Plugins/PluginInstaller.cs:30`。安装后立即计算包哈希，创建默认停用的插件主体，不自动给权限。
5. 每次启动前重新核对哈希：`KeeprawMail.Core/Plugins/PluginInstaller.cs:84`。哈希不一致会拒绝启动；用户人工核对后点“重新确认”，当前哈希才成为新的信任基线：`KeeprawMail.Core/Plugins/PluginInstaller.cs:104`。
6. 更新要求同一个插件 id，更新后主体保留但重新核对哈希：`KeeprawMail.Core/Plugins/PluginInstaller.cs:133`。卸载会停止进程、删除 package / data、授权和 secret：`KeeprawMail.Core/Plugins/PluginInstaller.cs:161`。

对应测试：安装、停用主体、哈希、路径穿越、未知权限、入口缺失、更新和卸载在 `KeeprawMail.Core.Tests/PluginInstallerTests.cs:26`、`:45`、`:59`。

## 2. stdio 宿主和协议

1. 插件是独立 `.exe` 进程，参数用 `ArgumentList`，不经过 shell；环境变量清空后只保留白名单：`KeeprawMail.Core/Plugins/PluginProcess.cs:29`。
2. 一行一个 UTF-8 JSON-RPC 消息，手写 DOM 解析，单条上限 4 MiB：`KeeprawMail.Core/Plugins/JsonRpcDuplex.cs:16`、`:18`、`:48`。
3. 宿主启动后发送 `plugin.initialize`，5 秒内必须回应：`KeeprawMail.Core/Plugins/PluginHost.cs:70`。初始化内容只有协议版本、安装实例 id、data 目录和 UI 清单，没有账号密码、Token 或代理秘密。
4. 阅读页按钮、写信页按钮、右键菜单、面板打开和面板按钮都是宿主到插件的通知：`KeeprawMail.Core/Plugins/PluginHost.cs:107`、`:115`、`:123`、`:134`。
5. 宿主每 10 秒 ping，连续 3 次失败标成“无响应”；不杀主界面，也不影响其它插件：`KeeprawMail.Core/Plugins/PluginHost.cs:207`。
6. 关闭时先发 `app.shutdown`，最多等 2 秒再结束进程树：`KeeprawMail.Core/Plugins/PluginHost.cs:155`。
7. stderr 只排空并记录“有输出”，不把原文写进日志或界面，避免泄露邮件正文 / 密钥：`KeeprawMail.Core/Plugins/PluginHost.cs:232`。
8. 插件管理器不会因为应用启动而启动插件；只有用户点击功能或设置页手动启动才创建进程：`KeeprawMail.Core/Plugins/PluginHostManager.cs:18`、`:80`、`:147`。

对应测试：初始化、按钮事件、主体绑定、进程退出、非法 JSON、ping 超时分别在 `KeeprawMail.Core.Tests/PluginHostTests.cs:12`、`:69`、`:86`。

## 3. 权限和邮件能力

1. 插件请求统一进 `PluginBackend`，主体 id 由宿主绑定，不相信插件自己填身份：`KeeprawMail.Core/Plugins/PluginBackend.cs:49`。
2. 每个插件最多 4 个并发邮件请求，超出返回 busy：`KeeprawMail.Core/Plugins/PluginBackend.cs:75`。
3. 列表、搜索、读正文、创建草稿仍走 PR 1 的 `ExternalMailAccessService` 权限检查；读正文只读本地完整 `.eml`，不替插件联网下载。
4. 插件能创建服务器草稿：`KeeprawMail.Core/Plugins/PluginBackend.cs:158`。
5. 插件发送草稿必须走主程序确认，确认后进入现有发件箱；插件拿不到 SMTP 凭据：`KeeprawMail.Core/Plugins/PluginBackend.cs:181`、`KeeprawMail.Core/Plugins/ExternalMailWriteService.cs:80`。
6. 修改 / 删除复用“先服务器、后本地”的邮件操作；移动本地 `.eml` 时使用正确的 `Emails` 根目录：`KeeprawMail.Core/Plugins/ExternalMailWriteService.cs:140`。
7. 删除和发送的确认令牌一次性、两分钟有效、绑定请求参数：`KeeprawMail.Core/Plugins/PluginConfirmation.cs:10`、`:25`、`:37`。
8. 用户确认期间如果撤销权限，确认后执行前还会再查一次权限，不能靠确认框排队绕过撤权：`KeeprawMail.Core/Plugins/ExternalMailWriteService.cs:80`、`:140`。
9. 插件 settings 只能读自己的非秘密设置；secret 只返回 `isSet`，永不返回原值：`KeeprawMail.Core/Plugins/PluginBackend.cs:230`。

对应测试：一次性令牌、发送权限、确认后撤权、账号范围、移动本地路径、删除确认在 `KeeprawMail.Core.Tests/PluginMailWriteTests.cs:29`、`:41`、`:69`、`:85`、`:104`、`:126`。

## 4. network.fetch 和 secret 注入

1. `network.fetch` 只允许 GET / POST、用户授权的精确规范化 URL、HTTPS；只有 `localhost` / `127.0.0.1` 允许明确使用 HTTP：`KeeprawMail.Core/Plugins/NetworkFetchService.cs:45`。
2. URL 不允许 userinfo、fragment，也不允许把常见 secret key 放在 query：`KeeprawMail.Core/Plugins/NetworkFetchService.cs:49`、`:57`。
3. 请求体最大 2 MiB，响应体最大 4 MiB，不自动跟随重定向：`KeeprawMail.Core/Plugins/NetworkFetchService.cs:23`、`:123`。
4. 请求走现有 `NetworkClientFactory` 和全局代理 / TLS 策略；为了不跟随重定向，handler 缓存键加了 `allowRedirects`：`KeeprawMail.Core/Networking/NetworkClientFactory.cs:12`、`:24`。
5. `{{secret:apiKey}}` 只在请求头里替换，不允许出现在 URL：`KeeprawMail.Core/Plugins/NetworkFetchService.cs:87`、`:141`。
6. 响应和错误消息里如果出现被替换的秘密原文，会掩成 `***`：`KeeprawMail.Core/Plugins/NetworkFetchService.cs:129`、`:135`。
7. `Content-Length` 由主程序计算；`Content-Type` 被正确放到 content header，不会丢失：`KeeprawMail.Core/Plugins/NetworkFetchService.cs:93`。

对应测试：URL 策略、精确授权、HTTP 代理路径、secret 替换 / 掩码、重定向和大小限制在 `KeeprawMail.Core.Tests/PluginNetworkFetchTests.cs:28`、`:39`、`:60`、`:95`、`:113`。

## 5. WinUI 界面

1. 设置页新增插件区域，安装前明确提示“插件不是操作系统沙箱”：`KeeprawMail/Views/SettingsPage.xaml`、`KeeprawMail/Views/SettingsPage.Plugins.cs:27`。
2. 设置页可以安装、启用 / 停用、启动 / 停止 / 重启、重新确认哈希、更新、卸载：`KeeprawMail/Views/SettingsPage.Plugins.cs:106`。
3. 权限逐项授权，账号范围和“全部账号（包括以后添加的账号）”分开显示：`KeeprawMail/Views/SettingsPage.Plugins.cs:288`。
4. `network.fetch` 需要用户输入完整 URL 后逐项授权：`KeeprawMail/Views/SettingsPage.Plugins.cs:329`。
5. secret 设置用 PasswordBox，不回显旧秘密；SQLite 里只保存“该项是 secret”的标记：`KeeprawMail/Views/SettingsPage.Plugins.cs:241`。
6. 阅读页按钮放在 WebView2 上方的真实布局行，不使用会被 WebView2 遮挡的覆盖层：`KeeprawMail/Views/MailPage.Plugins.cs:31`、`KeeprawMail/Views/MailPage.xaml.cs`。
7. 写信页按钮只在点击时读取本次草稿快照，而且只有 manifest 声明 `readsComposeContext` 才读取：`KeeprawMail/Views/MailPage.Plugins.cs:84`、`:139`。
8. 邮件列表右键菜单只传邮件 id：`KeeprawMail/Views/MailPage.Plugins.cs:168`。
9. 侧边面板是原生 WinUI 块，不是 WebView2；只接受 heading / text / status / progress / button / separator，总量最大 256 KiB：`KeeprawMail/Views/MailPage.xaml:381`、`KeeprawMail/Views/MailPage.Plugins.cs:257`、`KeeprawMail.Core/Plugins/PluginBackend.cs:286`。
10. 发送 / 删除确认是原生 ContentDialog，不自动同意；删除确认显示插件、账号、数量、来源文件夹、现有删除规则和前几封主题：`KeeprawMail/Services/PluginConfirmationPrompt.cs:12`、`:18`。

## 6. AI 摘要示例插件

1. 示例插件独立编译为 `ai-summary.exe`，只在收到 `--stdio` 时运行：`plugins/examples/ai-summary/Program.cs:13`。
2. manifest 只申请 `mail.body.read` 和 `network.fetch`：`plugins/examples/ai-summary/plugin.json:12`、`:16`。
3. 点击“总结此邮件”后，插件先读当前邮件，再读取自己的 endpoint / model 设置，用宿主 `network.fetch` 调 OpenAI chat completions 兼容接口：`plugins/examples/ai-summary/Program.cs:90`、`:154`。
4. API Key 不进入插件进程；插件只发送 `Bearer {{secret:apiKey}}`，主程序在请求头替换。
5. 插件把进度、错误和最终摘要写回原生面板：`plugins/examples/ai-summary/Program.cs:220`。
6. 构建和手工安装步骤在 `plugins/examples/ai-summary/README.md`。

端到端测试使用本机假 AI 服务器，不连真实 AI：`KeeprawMail.Core.Tests/AiSummaryPluginTests.cs:30`。测试确认 Authorization 头有秘密、prompt 里有中文正文、请求 body 没有秘密、面板最终有“预算确认”、只发了一次 AI 请求。未授权列表 / 搜索 / 读正文 / 创建草稿 / network.fetch 都不会访问邮件或网络：`KeeprawMail.Core.Tests/AiSummaryPluginTests.cs:95`。不安装或不使用插件时，仅列举和释放管理器不会创建插件进程，也不会发网络请求：`KeeprawMail.Core.Tests/AiSummaryPluginTests.cs:136`。

## 7. 备份恢复

1. ZIP 备份包含 `Plugins/<实例 id>/package` 和 `data`：`KeeprawMail.Core/Backup/MailBackupService.cs:32`、`:110`。
2. 加密导出的凭据包含插件 secret key：`KeeprawMail.Core/Backup/MailBackupService.cs:348`。
3. 恢复插件文件时逐段拒绝路径穿越：`KeeprawMail.Core/Backup/MailBackupService.cs:629`。
4. 恢复后插件强制 `needs_reconfirm`，主体强制停用；非秘密设置和授权行保留，secret 值只存在加密凭据存储，不写进 SQLite：`KeeprawMail.Core/Backup/MailBackupService.cs:399`。
5. 这样即使用户恢复的是别人改过的 ZIP，插件也不能直接自动运行；必须人工核对并重新确认。

对应测试：`KeeprawMail.Core.Tests/BackupRestoreTests.cs:112`。

## 8. 本机实际跑过的验证

在最终代码树上运行过：

```powershell
/c/dotnet/dotnet.exe test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore -v:m
```

结果：427 通过、0 失败、0 跳过，耗时 3 分 8 秒。输出里仍有仓库原先存在的 `ScriptedImapServer.cs` nullable 编译警告；不影响测试结果。

```powershell
/c/dotnet/dotnet.exe build KeeprawMail.Core/KeeprawMail.Core.csproj -c Release --no-restore -v:m -warnaserror:IL2026,IL2046,IL2057,IL2067,IL2070,IL2072,IL2075,IL2087,IL2090,IL2091,IL3050,IL3051
```

结果：0 警告、0 错误。

```powershell
/c/dotnet/dotnet.exe build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore -v:m
```

结果：0 警告、0 错误。

本机缺少完整 Windows 桌面 / 真实邮箱 / 真实 AI 服务，所以真实安装、授权、按钮、面板、崩溃、备份恢复步骤写在 `docs/WindowsManualVerification.md:717`，状态全部是“待人工验证”。

## 9. 审查时重点看这些边界

1. 插件不是操作系统沙箱。它作为独立桌面进程运行，协议外仍能像普通桌面软件一样访问用户机器；安装界面已明确提示，用户只应安装信任的插件。
2. `network.fetch` 是代理和 TLS 受控出口，但不能阻止插件自己直接联网；这是设计文档里已经确认的边界。
3. 面板不是 HTML，不执行 CSS / JS；这牺牲了插件自由度，换 Native AOT 下的安全性和可测试性。
4. 第一版插件不随应用自动启动，只在用户点击或手动启动时运行。这满足“不装 / 不用插件时没有插件进程”。
5. 本机没有做完整 Native AOT publish；Windows CI 的 Release/AOT 发布才是这个 PR 的最终 AOT 验证。
