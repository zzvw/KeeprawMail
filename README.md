# KeeprawMail

KeeprawMail 是一个本地优先的 Windows 原生邮件客户端。界面使用 WinUI 3 / Windows App SDK 1.6，协议与本地存储逻辑在 `KeeprawMail.Core`，运行目标是 .NET 9 + Native AOT。

## 当前能做什么

- **账号**：Gmail（应用专用密码，或 OAuth）、Outlook / Hotmail / Microsoft 365（OAuth）、QQ / 163 等授权码邮箱，以及任意 IMAP/SMTP。没有自己的账号体系，不上传任何数据。
- **本地完整邮件**：同步邮件头后，后台把完整原始邮件下载成标准 `.eml`；正文、附件都从本机 `.eml` 读取，断网也能看。每个账号可设置下载全部、只下载最近 N 天，或大邮件先只下邮件头。
- **全文搜索**：搜索完整正文、主题、发件人、收件人、抄送和附件名，中文按子串匹配；搜索不联网。见 [docs/SearchDesign.md](docs/SearchDesign.md)。
- **文件夹与统一收件箱**：统一收件箱加各账号的文件夹导航；自动收信（IMAP IDLE，不支持时轮询）和 Windows 通知。
- **邮件操作**：删除、归档、移动、已读、星标都先改服务器、成功后再改本地；失败会在界面上列出原因。见 [docs/MailOperationsDesign.md](docs/MailOperationsDesign.md)。
- **写信**：新建、回复、转发 HTML 邮件，经本地发件箱由 SMTP 发出；草稿保存在本地。发送中途程序退出的邮件不会自动重发，由你确认。
- **阅读页**：HTML 正文在禁用脚本的 WebView2 中显示；远程图片默认不加载，点“显示图片”后由主程序经应用代理下载，只允许 HTTPS。
- **备份**：整个数据目录拷走就是邮件备份；也可导出 / 恢复 ZIP、导入导出 `.eml` 和 mbox、使用便携模式。见 [docs/Backup.md](docs/Backup.md)。
- **代理与 TLS**：全局或按账号配置 HTTP / SOCKS5 代理；IMAP、SMTP、OAuth、远程图片走同一套代理与证书校验。
- **凭据**：密码、OAuth Token、代理密码用当前 Windows 用户的 DPAPI 加密保存，数据库里没有存放它们的列。
- **插件与 MCP**：AI 等能力只通过插件提供，插件运行在独立进程里；主程序自带的 MCP 服务端默认关闭。不装插件、不开 MCP 时，程序不发任何 AI 相关请求。见 [docs/PluginDesign.md](docs/PluginDesign.md)。

## 限制

- 本版本不升级旧版本的数据，也不能回退到旧版本。数据库结构版本不是 14 的数据目录会被拒绝打开（窗口里说明原因，文件不会被改动）；需要把数据目录移走或清空后重新添加账号、重新同步。
- 还没下载完成的邮件断网时不能阅读，也搜不到它的完整正文；附件文件的内容不能搜索，只能搜附件名。
- 凭据绑定当前 Windows 用户：换电脑或换 Windows 用户后需要重新输入授权码或重新登录，或者使用备份 ZIP 的“加密导出凭据”。
- 系统浏览器里的 OAuth 登录页使用浏览器自己的代理设置，不受应用代理控制。
- Windows 界面相关的行为还没有全部人工验收，清单和状态见 [docs/WindowsManualVerification.md](docs/WindowsManualVerification.md)。

## 构建与测试

### 环境要求

- Windows 10 1809 或更高版本（开发机建议 Windows 10/11 x64）。
- .NET 9 SDK。
- Visual Studio C++ 生成工具（Native AOT 发布需要）。
- 无需连接真实邮箱即可运行核心测试；测试使用仓库内的本地假 IMAP/SMTP/OAuth 服务器。

### 运行核心测试

核心库不依赖 WinUI，可在 Windows 或 Linux 上运行：

```powershell
dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release
```

### 构建并发布 Windows 客户端

```powershell
dotnet publish KeeprawMail/KeeprawMail.csproj -c Release -r win-x64 -p:Platform=x64 `
  -p:PublishAot=true -p:WindowsAppSDKSelfContained=true `
  -o artifacts/KeeprawMail-win-x64
```

发布后运行 `artifacts/KeeprawMail-win-x64/KeeprawMail.exe`。CI 的 Windows 任务也会执行同一发布命令，并把 Native AOT 警告视为失败。

也可以直接用 CI 产物：在 GitHub Actions 的 Windows 任务中下载 `KeeprawMail-win-x64-aot`，解压整个目录后运行其中的 `KeeprawMail.exe`。

## OAuth Client ID

Gmail 默认用 Google 的“应用专用密码”添加，添加账号页面里有三步说明，不需要 Client ID。想用“使用 Google 登录”或添加 Microsoft 账号时，才需要你自己创建 OAuth Client ID；仓库不内置任何 Client ID 或 Secret。没有配置 Client ID 时，添加账号页面不显示“使用 Google 登录”。

Gmail 的配置方法和“测试用户 / 7 天 Refresh Token / 应用被阻止”等限制见 [docs/HowToGetGmailClientId.md](docs/HowToGetGmailClientId.md)。Microsoft / Outlook / Microsoft 365 的配置方法见 [docs/HowToGetMicrosoftClientId.md](docs/HowToGetMicrosoftClientId.md)。推荐把凭据放在 `%LOCALAPPDATA%\KeeprawMail\oauth.credentials.json`，不要提交到仓库。

## 代理与 TLS

代理支持全局配置和按账号覆盖。HTTP 代理通过 CONNECT 转发，SOCKS5 使用真正的 SOCKS5 协议；支持需要用户名密码的 HTTP / SOCKS5 代理，代理密码存入系统加密凭据存储；不再支持 SOCKS4/SOCKS4A。

IMAP、SMTP、HTTPS 使用统一的证书校验：证书不受信任、主机名不匹配、过期或明确吊销都会拒绝；只有吊销状态暂时未知时按软失败放行。详细规则见 [docs/ProxyConfiguration.md](docs/ProxyConfiguration.md)。

## 本地数据

数据默认在 `%LOCALAPPDATA%\KeeprawMail\`：

- `keepraw.db`：账号（没有密码 / Token 列）、邮件元数据、搜索索引、同步状态、设置。它只是索引，丢失后可由 `Emails\` 重建邮件索引。
- `Emails\`：按账号 / 文件夹保存的完整标准 `.eml` 原始邮件。
- `Drafts\`：本地草稿。
- `credentials\`：DPAPI 加密后的密码、OAuth Token 和代理凭据。
- `logs\diagnostics.log`：脱敏诊断日志。

## 更多文档

- [IMAP 同步与本地完整邮件设计](docs/SyncDesign.md)
- [本地搜索设计](docs/SearchDesign.md)
- [邮件操作设计](docs/MailOperationsDesign.md)
- [备份、迁移和便携模式](docs/Backup.md)
- [凭据存储](docs/CredentialStorage.md)
- [代理配置](docs/ProxyConfiguration.md)
- [插件系统与 MCP 设计](docs/PluginDesign.md)
- [如何获取 Gmail Client ID](docs/HowToGetGmailClientId.md)
- [如何获取 Microsoft Client ID](docs/HowToGetMicrosoftClientId.md)
- [Windows 手工验收清单](docs/WindowsManualVerification.md)
- [待办](docs/TODO.md)
