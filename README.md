# KeeprawMail

KeeprawMail 是一个本地优先的 Windows 原生邮件客户端。界面使用 WinUI 3 / Windows App SDK 1.6，协议与本地存储逻辑在 `KeeprawMail.Core`，运行目标是 .NET 9 + Native AOT。

## 当前能做什么

- 添加 Gmail（OAuth）和 Outlook / Hotmail / Microsoft 365（OAuth）账号，以及 QQ、163、126、iCloud、Yahoo、Yandex、Sina 或自定义 IMAP/SMTP 账号；QQ / 163 类账号使用授权码或密码。
- 手动同步多个账号的邮件头；同一账号串行、不同账号并发；支持增量同步、Flags 同步和服务器端删除核对。同步后后台用 `BODY.PEEK[]` 把完整原始邮件下载成本机标准 `.eml` 文件。
- 首页显示所有账号的统一收件箱（只显示 INBOX），按真实接收时间排序，并按 Windows 当前时区显示时间；滚动到底部继续按页加载，不再有每账号 100 封上限。
- 完整邮件下载到本地后，从 `.eml` 解析正文、摘要和附件列表；HTML 正文在禁用脚本的 WebView2 中显示。尚未下载的邮件打开时会优先下载这一封。
- 点击阅读页中的附件链接时，从本地 `.eml` 解码并保存附件，不访问服务器。
- 每个账号可设置下载全部邮件、只下载最近 N 天，或让超过 N MB 的邮件先只下邮件头；后台下载进度可暂停、继续、取消。
- 本地搜索已同步邮件的主题、发件人姓名、发件人邮箱和摘要；中文按子串匹配。
- 新建、回复、转发 HTML 邮件并通过 SMTP 发送；撰写内容会保存为本地草稿。
- 全局或按账号配置 HTTP / SOCKS5 代理；IMAP、SMTP、OAuth Token 交换与刷新都走同一套代理与 TLS 校验策略。
- 账号密码、OAuth Token 和代理密码使用当前 Windows 用户的 DPAPI 加密保存，不以明文写入 SQLite。

## 当前不能做什么

- 还没有完整的正文全文搜索：搜索只覆盖主题、发件人和摘要，完整正文、附件名、附件内容、收件人和抄送暂不可搜索。设计说明见 [docs/SearchDesign.md](docs/SearchDesign.md)。
- 还没下载完成的邮件断网时不能阅读；刚添加账号或刚改宽下载策略后，需要等后台完整下载结束。
- 首页只显示统一收件箱；暂时没有浏览已发送、归档、垃圾箱等文件夹的导航界面。
- 凭据用 DPAPI 绑定当前 Windows 用户。复制 `%LOCALAPPDATA%\KeeprawMail\` 可以备份邮件和设置，但换电脑或换 Windows 用户后凭据无法解密，需要重新输入授权码或重新登录 Gmail / Microsoft。
- AI / MCP 插件体系还没有实现；当前主程序也不包含 AI 功能。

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

Gmail 和 Microsoft 登录都需要你自己创建 OAuth Client ID；仓库不内置任何 Client ID 或 Secret。

Gmail 的配置方法和“测试用户 / 7 天 Refresh Token / 应用被阻止”等限制见 [docs/HowToGetGmailClientId.md](docs/HowToGetGmailClientId.md)。Microsoft / Outlook / Microsoft 365 的配置方法见 [docs/HowToGetMicrosoftClientId.md](docs/HowToGetMicrosoftClientId.md)。推荐把凭据放在 `%LOCALAPPDATA%\KeeprawMail\oauth.credentials.json`，不要提交到仓库。

## 代理与 TLS

代理支持全局配置和按账号覆盖。HTTP 代理通过 CONNECT 转发，SOCKS5 使用真正的 SOCKS5 协议；支持需要用户名密码的 HTTP / SOCKS5 代理，代理密码存入系统加密凭据存储；不再支持 SOCKS4/SOCKS4A。

IMAP、SMTP、HTTPS 使用统一的证书校验：证书不受信任、主机名不匹配、过期或明确吊销都会拒绝；只有吊销状态暂时未知时按软失败放行。详细规则见 [docs/ProxyConfiguration.md](docs/ProxyConfiguration.md)。

## 本地数据

数据默认在 `%LOCALAPPDATA%\KeeprawMail\`：

- `keepraw.db`：账号（不含明文密码/Token）、邮件元数据、摘要、完整下载状态、同步状态、设置。它只是索引，丢失后可由 `Emails\` 重建邮件索引。
- `Emails\`：按账号 / 文件夹保存的完整标准 `.eml` 原始邮件。
- `Drafts\`：本地草稿。
- `credentials\`：DPAPI 加密后的密码、OAuth Token 和代理凭据。
- `logs\diagnostics.log`：脱敏诊断日志。

## 更多文档

- [IMAP 同步与本地完整邮件设计](docs/SyncDesign.md)
- [本地搜索设计](docs/SearchDesign.md)
- [凭据存储与迁移](docs/CredentialStorage.md)
- [如何获取 Gmail Client ID](docs/HowToGetGmailClientId.md)
- [如何获取 Microsoft Client ID](docs/HowToGetMicrosoftClientId.md)
- [代理配置](docs/ProxyConfiguration.md)
- [Windows 手工验收清单](docs/WindowsManualVerification.md)
