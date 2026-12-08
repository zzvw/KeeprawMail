# 任务 10 第一部分报告：MCP 服务端（只读工具 + 创建草稿）

状态：实现已完成，待 PR 与人工验收。这个 PR 只做 MCP 服务端；插件宿主和“总结当前邮件”示例插件不在本 PR。

## 1. 改了什么

### 1.1 数据库升到 v12，只加表，不删旧数据

- `MailStoreSchema.SchemaVersion` 从 11 升到 12：`KeeprawMail.Core/Storage/EmailStore.cs:145`。
- 新增外部主体表 `ExternalPrincipals`：`KeeprawMail.Core/Storage/EmailStore.cs:266`。
- 新增逐项权限表 `ExternalPermissionGrants`：`KeeprawMail.Core/Storage/EmailStore.cs:277`。
- 预留精确 URL 网络授权表 `ExternalNetworkGrants`，本 PR 不开放 `network.fetch`：`KeeprawMail.Core/Storage/EmailStore.cs:288`。
- 这些表都用 `CREATE TABLE IF NOT EXISTS` 建；旧账号、邮件、正文缓存、凭据不清空。幂等测试在 `KeeprawMail.Core.Tests/ExternalAccessTests.cs:22`。
- 删除账号时只删除这个账号的外部授权行，不影响 wildcard 授权：`KeeprawMail.Core/Storage/AccountRepository.cs:274`。

### 1.2 权限默认全部拒绝

- 权限存储在 Core，不依赖界面：`KeeprawMail.Core/ExternalAccess/ExternalPermissionStore.cs:9`。
- 新建 MCP profile 时 `Enabled=false`，默认停用：`KeeprawMail.Core/ExternalAccess/ExternalPermissionStore.cs:15`。
- 每次能力调用都实时查 SQLite，撤权后下一次调用就失败，不用重启主程序：`KeeprawMail.Core/ExternalAccess/ExternalPermissionStore.cs:130`。
- 未授权调用在发起任何 IMAP 连接前被拒绝，测试在 `KeeprawMail.Core.Tests/ExternalAccessTests.cs:71`。

### 1.3 外部访问服务只开放设计确认的第一批能力

- 统一入口是 `ExternalMailAccessService`：`KeeprawMail.Core/ExternalAccess/ExternalMailAccessService.cs:48`。
- `mail.accounts.list` 只返回授权范围内账号的 id、邮箱、provider、显示名：`KeeprawMail.Core/ExternalAccess/ExternalMailAccessService.cs:73`。
- `mail.messages.list` 只返回本地索引里的元数据，不返回摘要和正文：`KeeprawMail.Core/ExternalAccess/ExternalMailAccessService.cs:82`。
- `mail.messages.search` 用现有完整正文索引，并按授权账号限定范围：`KeeprawMail.Core/ExternalAccess/ExternalMailAccessService.cs:98`。
- 搜索结果带 `hitFields`，例如 `subject` / `body` / `filename`，但不带完整正文：`KeeprawMail.Core/Storage/EmailStore.Search.cs:139`、`KeeprawMail.Core/Storage/EmailStore.Search.cs:144`。
- `mail.messages.read` 只读已经落地的本地 `.eml`；正文没落地时返回 `body_not_downloaded` 和状态，不联网下载：`KeeprawMail.Core/ExternalAccess/ExternalMailAccessService.cs:117`。
- `mail.drafts.create` 只收纯文本，先 HTML 转义，再复用现有服务器 Drafts 保存逻辑：`KeeprawMail.Core/ExternalAccess/ExternalMailAccessService.cs:149`。
- 读正文权限按邮件真实 `AccountId` 二次检查，测试在 `KeeprawMail.Core.Tests/ExternalAccessTests.cs:148`。
- 创建草稿必须授权；未授权时不会连接 IMAP，授权后会在假服务器 Drafts 里追加草稿，测试在 `KeeprawMail.Core.Tests/ExternalAccessTests.cs:161`。

### 1.4 MCP 协议与工具

- 协议处理在 Core，只用 `JsonObject` / `JsonArray` DOM，不用反射式 JSON 序列化：`KeeprawMail.Core/Mcp/McpProtocolHandler.cs:11`。
- 同时支持现代 `server/discover` 路径和旧客户端 `initialize` 路径：`KeeprawMail.Core/Mcp/McpProtocolHandler.cs:62`。
- 当前声明支持的最高版本是 `2026-07-28`；不支持的现代版本返回 `-32022`，并带支持版本列表：`KeeprawMail.Core/Mcp/McpProtocolHandler.cs:293`。
- 固定暴露 5 个工具：`mail.accounts.list`、`mail.messages.list`、`mail.messages.search`、`mail.messages.read`、`mail.drafts.create`：`KeeprawMail.Core/Mcp/McpProtocolHandler.cs:103` 附近。
- 工具列表里没有发送、修改、删除工具。
- 每条 stdio / 管道消息是一行 UTF-8 JSON-RPC，单条上限 4 MiB：`KeeprawMail.Core/Mcp/JsonRpcLineConnection.cs:13`、`KeeprawMail.Core/Mcp/JsonRpcLineConnection.cs:15`。
- 协议形状、现代握手、未授权错误码测试在 `KeeprawMail.Core.Tests/McpProtocolTests.cs:36`、`KeeprawMail.Core.Tests/McpProtocolTests.cs:84`。

### 1.5 命名管道、bridge 与关闭行为

- 每个启用的 MCP profile 一条命名管道；全局关闭或没有启用 profile 时 `ServerCount=0`，没有管道监听：`KeeprawMail.Core/Mcp/McpHostController.cs:10`、`KeeprawMail.Core/Mcp/McpHostController.cs:28`。
- 每个 profile 最多 4 个并发 bridge 连接，第 5 个拒绝：`KeeprawMail.Core/Mcp/McpProfileServer.cs:13`；测试在 `KeeprawMail.Core.Tests/McpPipeServerTests.cs:108`。
- 关闭 MCP 或没有启用 profile 不创建管道的测试在 `KeeprawMail.Core.Tests/McpPipeServerTests.cs:39`。
- bridge 只做 stdio 和命名管道之间的原始字节复制，不解析 JSON、不写数据库、不访问网络：`KeeprawMail.Core/Mcp/McpBridge.cs:4`。
- `--mcp-bridge` 在 WinUI / Xaml 初始化前分支：`KeeprawMail/Program.cs:28`。
- bridge 失败时 stderr 只显示通用原因，不泄露管道名和系统错误细节：`KeeprawMail/Program.cs:82`。
- 真实 Windows 宿主创建管道时 ACL 只给当前 Windows 用户：`KeeprawMail/Services/McpHostService.cs:94`。
- 复制给外部 AI 客户端的连接命令是 `--mcp-bridge --profile <id>`：`KeeprawMail/Services/McpHostService.cs:66`。
- 主程序启动时加载 MCP 开关：`KeeprawMail/App.xaml.cs:62`；真正退出窗口时关闭 MCP 宿主：`KeeprawMail/MainWindow.xaml.cs:121`。

### 1.6 设置界面

- 设置页新增 MCP 总开关，默认关闭：`KeeprawMail/Views/SettingsPage.xaml:58`、`KeeprawMail/Services/SettingsService.cs:203`。
- 用户可新建 profile：`KeeprawMail/Views/SettingsPage.xaml:61`、`KeeprawMail/Views/SettingsPage.xaml.cs:268`。
- 界面逐项提供 4 个第一版权限：读列表、搜索、读正文、创建草稿：`KeeprawMail/Views/SettingsPage.xaml.cs:15`。
- 每项权限可按全部账号或单个账号授权：`KeeprawMail/Views/SettingsPage.xaml.cs:373`。
- 界面明示“搜索能间接探测正文内容”和“外部 AI 客户端可能把内容发到自己的云端”：`KeeprawMail/Views/SettingsPage.xaml:53`。

## 2. 没有做什么

- 没有实现插件宿主；这是下一个 PR。
- 没有实现示例 AI 插件；主程序没有 AI 接口地址、模型、prompt 或 AI 请求代码。
- 没有实现 `mail.send`、修改、删除工具。
- 没有监听 TCP / HTTP 端口；MCP 只走当前用户命名管道。
- 没有让 `mail.messages.read` 联网补下缺失正文。
- 没有改插件直连网络策略；`network.fetch` 只是预留表，本 PR 不开放。

## 3. 我实际运行过的测试

以下数字只来自我实际运行过的命令。

1. ` /c/dotnet/dotnet.exe test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore -v:m --filter "ExternalAccessTests|McpProtocolTests|McpPipeServerTests|LegacyUpgradeTests.Upgrade_PreservesEmailsAndBodyCache_BackfillsUid_IsRepeatable|LocalMailSearchTests.Reinitialize_ExistingDatabase_NoDataLoss_CurrentSchema_SearchWorks" `
   - 24 通过，0 失败，0 跳过。
2. `/c/dotnet/dotnet.exe test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore -v:m`
   - 399 通过，0 失败，0 跳过。
3. `/c/dotnet/dotnet.exe build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore -v:m`
   - 构建成功，0 警告，0 错误。
4. `/c/dotnet/dotnet.exe build KeeprawMail.Core/KeeprawMail.Core.csproj -c Release --no-restore -v:m -warnaserror:IL2026,IL3050`
   - 构建成功，0 警告，0 错误。
5. `git diff --check`
   - 无输出。

本机缺少完整 Windows C++ linker 时不能用普通构建冒充 Native AOT 验证；以 GitHub Windows CI 的 Release/AOT publish 为准。

## 4. 人工验收

我没有真实 Windows 桌面、真实邮箱或 Claude Desktop / Cursor，所以这些都不能写“已验证”。手工步骤已追加到 `docs/WindowsManualVerification.md:673`，状态是“待人工验证”。重点包括：

- 默认关闭 MCP 时无 `KeeprawMail.Mcp` 管道、无新增 TCP/HTTP 监听、无 bridge 后台进程；
- profile 默认停用，启用后才出现管道；
- 未授权调用全部被拒绝；
- 按账号授权后只能访问该账号；
- 中文全文搜索返回命中字段但不返回完整正文；
- 缺失正文返回 `body_not_downloaded`，不联网补下；
- 创建草稿能在服务器 Drafts 看到；
- 第 5 个并发连接被拒绝；
- 退出主程序后 bridge 不残留。
