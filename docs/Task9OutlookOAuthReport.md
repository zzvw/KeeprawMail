# 任务 9 审查报告：Microsoft OAuth 登录与代理认证

状态：实现已完成。最终全量 Core 测试、Core IL 检查和 WinUI 构建结果见第 11 节。本文按实际完成顺序记录，便于逐步审查。

## 1. 开工核对

已按要求重新读取：

- `docs/SyncDesign.md`
- `docs/SearchDesign.md`
- `docs/CredentialStorage.md`
- `docs/ProxyConfiguration.md`
- `docs/WindowsManualVerification.md`
- `.github/workflows/ci.yml`
- `KeeprawMail/Views/AddAccountPage.xaml.cs`、`KeeprawMail.Core/Auth/GmailOAuthClient.cs`、Token、代理和网络工厂相关源文件

核对结论：原添加账号页只有 Gmail 显示 OAuth 按钮，Outlook 只能走密码输入；`Microsoft.Identity.Client` 在 `KeeprawMail/KeeprawMail.csproj` 中有引用但代码没有调用；代理类型只保存主机和端口，代码没有代理用户名 / 密码概念。

## 2. 抽出服务商无关 OAuth 实现

- `KeeprawMail.Core/Auth/LoopbackOAuthClient.cs:15` 新增 `LoopbackOAuthClient`。浏览器授权 URL、state 校验、本机回环监听、PKCE、授权码交换、刷新和 `invalid_grant` 处理都在这里。
- `KeeprawMail.Core/Auth/LoopbackOAuthClient.cs:54` 的登录流程仍是“系统浏览器 + 本机回环地址 + PKCE S256”。
- `KeeprawMail.Core/Auth/LoopbackOAuthClient.cs:126` 对 state 不匹配的回调只忽略并继续等正确回调。
- `KeeprawMail.Core/Auth/LoopbackOAuthClient.cs:171` 授权码交换 Token；`:196` 刷新 Token。两者都使用调用方传入的 `ProxyEndpoint`，不绕过代理。
- `KeeprawMail.Core/Auth/LoopbackOAuthClient.cs:231` 不用反射式 JSON 序列化，只解析 `JsonDocument`，符合 Native AOT 限制。
- `KeeprawMail.Core/Auth/GmailOAuthClient.cs` 现在只保留 Google 的端点、scope、`access_type=offline` 和 `prompt=consent` 配置，不再复制登录 / 刷新实现。

## 3. Microsoft OAuth 客户端

- `KeeprawMail.Core/Auth/MicrosoftOAuthClient.cs:9` 新增 `MicrosoftOAuthClient`，它只把 Microsoft 配置转成共用 `LoopbackOAuthClient` 配置。
- `KeeprawMail.Core/Auth/MicrosoftOAuthOptions.cs:16` 默认授权端点是 `https://login.microsoftonline.com/common/oauth2/v2.0/authorize`；`:17` 是 `/token`。`common` 同时覆盖个人 Outlook / Hotmail 和 Microsoft 365 工作 / 学校账号。
- `KeeprawMail.Core/Auth/MicrosoftOAuthOptions.cs:22` 请求的邮件权限是 `https://outlook.office.com/IMAP.AccessAsUser.All` 和 `https://outlook.office.com/SMTP.Send`，并带 `offline_access`；Outlook 资源 scope 放在最前。`:26` 刷新时只发送 IMAP/SMTP 和 `offline_access`，不带 `openid email profile`，避免刷新时 access token 被分到错误的资源。
- 同一行还请求 `openid email profile`。原因：程序必须从 `id_token` 确认浏览器里实际登录的是哪个邮箱，否则无法执行“换账号拒绝保存”。这三个 OIDC scope 不用于收发邮件，收发邮件只靠 IMAP / SMTP scope。
- `KeeprawMail.Core/Auth/MicrosoftOAuthOptions.cs:29` 生产回调主机是 `localhost`，与 Microsoft 桌面应用注册值 `http://localhost` 对应；测试改成 `127.0.0.1`，避免跨平台 `HttpListener` 对 `localhost` 解析差异影响自动化测试。审查时核对过末尾斜杠：MSAL 的 `Uri` 规范化后根路径实际也是 `/`，Google 桌面流程也使用带斜杠根路径，因此共用实现保持 `http://localhost:<端口>/`。
- `KeeprawMail.Core/Auth/MicrosoftOAuthClient.cs:35` 使用 `prompt=select_account`，避免浏览器已登录多个 Microsoft 账号时不给用户选择机会。
- `KeeprawMail.Core/Auth/LoopbackOAuthClient.cs:299` 从 `id_token` 依次读取 `email`、`preferred_username`、`upn`；找不到邮箱会明确失败，不会把授权保存到猜测的账号上。

## 4. TokenManager 多服务商刷新与重新授权

- `KeeprawMail.Core/Auth/OAuthTokenSet.cs:10` 的 Token 集合增加可选 `Provider`。它不是密码或 Token，但和 Token 一起加密、原子保存。
- `KeeprawMail.Core/Auth/OAuthTokenSet.cs:42` 反序列化旧数据时没有 `provider` 字段也能读。
- `KeeprawMail.Core/Auth/TokenManager.cs:33` 新增按 provider 选择刷新器的构造函数；旧构造函数仍可用，兼容已有测试和调用。
- `KeeprawMail.Core/Auth/TokenManager.cs:86` 刷新时按已保存 provider 选择 Google 或 Microsoft 刷新器；`:95` 刷新后保留 provider。
- `KeeprawMail/Services/AppServices.cs:75` 空 provider 默认按 Google 处理，因为本任务之前只有 Gmail OAuth 数据。
- `KeeprawMail/Services/AppServices.cs:123` 重新授权时按账号 provider 选择 Gmail 或 Microsoft 登录器，然后仍走 `AccountReauthorizer` 的“邮箱必须一致，否则不保存”逻辑。
- `KeeprawMail.Core/Auth/AccountReauthorizer.cs` 现在返回服务商无关的 `OAuthLoginResult`；邮箱比较仍是大小写不敏感，换账号会在保存前拒绝。
- 审查时又修了撤销错误文本：`TokenManager` 重抛时保留服务商和服务器撤销原因，不再把整段上一层的“授权已失效”消息嵌进下一段。

审查时修过的关键问题：第一版 `DatabaseContext` 把 `OAuthTokenSet` 拆成 Access/Refresh/Expiry 再重建，会丢掉 `Provider`，导致新 Microsoft 账号第一次刷新被误当 Google。现已在 `KeeprawMail/Data/DatabaseContext.cs:383` 按账号 provider 保留服务商标识；`KeeprawMail/Services/AppServices.cs:136` 的旧明文迁移路径也同样处理。

## 5. Microsoft Client ID 配置与 MSAL 核实

- `KeeprawMail/Services/OAuthCredentials.cs` 支持 `KEEPRAWMAIL_MICROSOFT_CLIENT_ID` / `KEEPRAWMAIL_MICROSOFT_CLIENT_SECRET`，也支持 `%LOCALAPPDATA%\KeeprawMail\oauth.credentials.json` 里的 `microsoftClientId` / `microsoftClientSecret`。环境变量优先，方式和 Gmail 一致。
- 配置缺失时报出带文件路径和文档位置的明确错误；JSON 文件损坏或无法读取也会报错，不再静默当作未配置。
- `docs/HowToGetMicrosoftClientId.md:7` 写明注册应用、`http://localhost` 回调、Office 365 Exchange Online 的 delegated IMAP/SMTP 权限和 `/common` 账号类型。
- `docs/HowToGetMicrosoftClientId.md:60` 写明两种本地配置方式。Microsoft 桌面公开客户端使用 PKCE，通常不创建 client secret。
- `.github/workflows/ci.yml` 与 Gmail 一样显式置空 Microsoft Client ID / Secret，避免公开 CI 意外使用真实凭据；测试仍全部走本地假服务。

MSAL 核实结果：

- 在仓库外临时项目 `C:\Users\Administrator\msal-aot-check` 引用了 `Microsoft.Identity.Client` 4.79.2，并调用 `PublicClientApplicationBuilder` / `AcquireTokenInteractive`。
- 临时项目 publish 日志里 C# 编译通过、没有 IL 警告，随后只有这一条失败：`Platform linker not found ... Desktop Development for C++ workload`。这个失败是本机缺少 C++ workload，不是 MSAL 的 IL 警告。
- MSAL 上游在 [PR #5458](https://github.com/AzureAD/microsoft-authentication-library-for-dotnet/pull/5458) 标记 net8 AOT 兼容（4.77 附近）；但 MSAL 不把 Refresh Token 交给应用，也不适合本任务要求的“Token 保存、刷新、重新授权全部复用 TokenManager 和现有凭据存储”。
- 因此没有使用 MSAL，`Microsoft.Identity.Client` 引用已从 `KeeprawMail/KeeprawMail.csproj` 删除，避免保留一个未使用且会增加安装包体积的依赖。

## 6. 添加账号与 Outlook 界面

- `KeeprawMail/Views/AddAccountPage.xaml:37` 服务商显示为 `Outlook / Hotmail / Microsoft 365`。
- `KeeprawMail/Views/AddAccountPage.xaml.cs:49` Gmail / Outlook 都显示 OAuth 按钮；Outlook 按钮文字是“使用 Microsoft 登录”。
- `KeeprawMail/Views/AddAccountPage.xaml.cs:160` 对 Gmail / Outlook 直接点“保存”会提示使用 OAuth，不再给人密码登录仍可用的错觉。
- `KeeprawMail/Views/AddAccountPage.xaml.cs:267` 根据所选服务商调用 `LoginMicrosoftAsync` 或 `LoginGmailAsync`。
- `KeeprawMail/Views/AddAccountPage.xaml.cs:304` Microsoft 登录成功后默认使用 `outlook.office365.com:993` 和 `smtp.office365.com:587`。
- 已存在的同邮箱 Outlook 账号再次 OAuth 登录时，只更新原账号凭据，不新建重复账号；如果它原来是旧密码账号，会把 AuthType 改成 OAuth2。账号 Id、代理设置、本地邮件和草稿不变。

## 7. 代理用户名 / 密码

- `KeeprawMail.Core/Networking/ProxySettings.cs` 的 `ProxyEndpoint` 增加可选用户名和密码；`ToString()` 仍只输出类型、主机、端口，不输出认证信息。
- `KeeprawMail.Core/Security/ICredentialStore.cs:20` 新增全局代理认证键；`:21` 新增按账号代理认证键。
- `KeeprawMail.Core/Networking/ProxyCredentials.cs:8` 用手写 JSON 保存用户名和密码，不用反射序列化。
- `KeeprawMail.Core/Networking/ProxyCredentials.cs:37` 的 `ProxyCredentialService` 只读写现有 `ICredentialStore`；密码不写 SQLite。
- `KeeprawMail.Core/Networking/NetworkClientFactory.cs:62` HttpClient 的 HTTP / SOCKS5 代理使用 `NetworkCredential`；`:73` MailKit 的 `HttpProxyClient` / `Socks5Client` 也使用同一个凭据。
- `KeeprawMail/Services/AppServices.cs:83` 已有账号连接前统一解析代理并补上凭据；`:99` 添加账号时先用表单里的内存凭据完成 OAuth，账号保存成功后再按账号 Id 保存。
- `KeeprawMail/Views/SettingsPage.xaml:155` 全局代理界面新增用户名 / 密码输入；`KeeprawMail/Views/SettingsPage.xaml.cs:304` 保存到凭据存储。
- 设置页的账号 Edit Proxy 对话框也新增用户名 / 密码；`KeeprawMail/Views/SettingsPage.xaml.cs:612` 保存账号代理认证，`:615` 改为直连 / 继承时删除不再使用的账号代理认证。
- `KeeprawMail.Core/Storage/AccountSecretsService.cs:46` 删除账号时同步删除该账号的代理认证，避免同名新账号误用旧密码。
- `KeeprawMail.Core/Backup/MailBackupService.cs:279` 加密备份凭据现在包含全局代理认证；`:286` 包含每个账号自己的代理认证。恢复逻辑本来按 key/value 还原，所以不需要额外格式。

## 8. 自动化测试

Microsoft 假 OAuth 服务器测试在 `KeeprawMail.Core.Tests/MicrosoftOAuthTests.cs`：

- `:52` 登录：Microsoft scope、PKCE、`select_account`、授权码交换带 scope、从 `id_token` 读邮箱；
- `:78` 刷新：使用 Microsoft token 端点、refresh token；scope 只含 IMAP/SMTP/offline_access，不含 OIDC scope；
- `:95` `TokenManager` 对 Microsoft provider 选择 Microsoft 刷新器，refresh token 轮换后仍保留 provider；
- `:110` refresh token 被撤销后要求重新授权，同一邮箱重新授权后保存新 Token；
- `:130` 重新授权换成另一个邮箱时拒绝保存，原 Token 不变。

代理测试在 `KeeprawMail.Core.Tests/ProxyRoutingTests.cs`：

- `:103` OAuth refresh 通过带用户名密码的 HTTP 代理；
- `:124` OAuth refresh 通过带用户名密码的 SOCKS5 代理；
- `:145` MailKit IMAP 通过带认证的 HTTP / SOCKS5 代理；
- `:175` 代理凭据保存、读取、应用、清空删除和 `ToString()` 不泄露密码。

备份测试在 `KeeprawMail.Core.Tests/BackupRestoreTests.cs:124` 起确认加密导出 / 恢复包含全局和账号代理认证。

测试用假服务器改动在 `KeeprawMail.Core.Tests/Fakes/TestProxyServers.cs`：HTTP 代理可要求 Basic proxy auth，SOCKS5 代理可要求 RFC1929 用户名 / 密码握手。全部测试不连接真实邮箱或真实 OAuth 服务。

## 9. 文档与人工验收

- `docs/ProxyConfiguration.md:38` 已删除“暂不支持代理认证”的旧说法，改为说明 HTTP Basic proxy auth 和 SOCKS5 RFC1929。
- `docs/ProxyConfiguration.md:40` 说明全局 / 账号代理认证的填写位置、删除账号清理和不写日志。
- `docs/CredentialStorage.md` 说明代理凭据、OAuth provider 和备份导出的存储方式。
- `docs/Backup.md` 说明加密导出凭据包含代理用户名密码。
- `docs/WindowsManualVerification.md:642` 新增第 26 节，状态“待人工验证”，覆盖真实 Microsoft 登录、撤销后重新授权、换账号拒绝、Client ID 配置、HTTP / SOCKS5 代理认证和备份恢复。

没有数据库结构版本变化：账号代理仍用已有类型 / 主机 / 端口列；密码和 provider 放在加密凭据值里。没有删除账号、邮件、正文缓存或凭据的迁移。

## 10. 已知边界

- Microsoft 登录页在系统浏览器中打开；浏览器是否走代理由浏览器 / 系统代理决定，应用无法控制外部浏览器。Token 交换、刷新、IMAP、SMTP 走应用代理。
- 公司 / 学校 Microsoft 365 租户可能要求管理员同意；这是 Entra 租户策略，应用不能绕过。
- `localhost` 回调和真实 Microsoft 授权页面无法在本地假服务器测试中验证，已列入人工验收。
- MSAL 的本机验证不能完成最终链接，因为这台 VM 缺少 Visual Studio C++ platform linker；但本 PR 已删除 MSAL，最终 AOT 风险由 Windows CI 对实际产物验证。

## 11. 本机测试记录

targeted Microsoft / Gmail / 重新授权测试曾运行：

`/c/dotnet/dotnet.exe test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore --filter "MicrosoftOAuthTests|GmailOAuthClientTests|ReauthorizationTests" -v:m`

结果：21 通过、0 失败、0 跳过。

targeted 代理测试曾运行：

`/c/dotnet/dotnet.exe test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore --filter ProxyRoutingTests -v:m`

结果：15 通过、0 失败、0 跳过。

targeted 备份测试曾运行：

`/c/dotnet/dotnet.exe test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore --filter BackupRestoreTests -v:m`

结果：3 通过、0 失败、0 跳过。

最终全量 Core 测试命令（最后一次影响行为的 Core 修改之后运行；之后只改过注释 / 文档）：

`/c/dotnet/dotnet.exe test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release -v:m`

结果：377 通过、0 失败、0 跳过。

Core IL 警告检查命令：

`/c/dotnet/dotnet.exe build KeeprawMail.Core/KeeprawMail.Core.csproj -c Release -t:Rebuild -warnaserror:IL2026,IL2046,IL2057,IL2067,IL2070,IL2072,IL2075,IL2087,IL2090,IL2091,IL3050,IL3051 --no-restore -v:m`

结果：0 警告、0 错误。

最终 WinUI 构建命令（最后一次界面代码修改之后运行）：

`/c/dotnet/dotnet.exe build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore -v:m`

结果：0 警告、0 错误。

GitHub CI 还需在 PR 检查里看 Linux / Windows 两个任务；Windows 任务包含 Native AOT 发布，不能只用本机普通构建替代。
