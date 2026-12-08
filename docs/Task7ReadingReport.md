# 任务 7 审查报告：附件、远程图片与会话归并

状态：实现已完成，最终全量测试 / CI 结果见文末。本文按实际完成顺序记录，便于逐步审查。

## 1. 开工核对

已按要求重新读取：

- `docs/SyncDesign.md`
- `docs/SearchDesign.md`
- `docs/CredentialStorage.md`
- `docs/ProxyConfiguration.md`
- `docs/WindowsManualVerification.md`
- `.github/workflows/ci.yml`
- 本任务点名的 `KeeprawMail.Core/Reading/ReaderDocument.cs`、`KeeprawMail/Views/MailPage.xaml.cs`

核对结论：旧 `ReaderDocument` 默认 CSP 允许 `https:` / `http:` 图片；阅读页没有附件入口；纯文本也走 WebView2；数据库没有 Message-ID / References 列，列表也没有会话状态。

## 2. 本地 `.eml` 解析附件、内嵌图片和回信头

- `KeeprawMail.Core/Reading/LocalMailReader.cs:35` 的 `Extract` 现在同时返回正文、附件、cid 内嵌图片、`Message-ID`、`In-Reply-To`、`References`。
- `KeeprawMail.Core/Reading/LocalMailReader.cs:131` 递归遍历嵌套 multipart；正文文本部分不算附件。
- `KeeprawMail.Core/Reading/LocalMailReader.cs:173` 单独收集带 `Content-ID` 的图片，所以 cid 图片不会重复出现在附件栏。
- `KeeprawMail.Core/Reading/LocalMailReader.cs:58` 清理不可信附件名：路径分隔符、Windows 保留名、末尾点 / 空格和过长名字都不会直接变成文件名。
- `KeeprawMail.Core/Reading/LocalMailReader.cs:80` 保存附件时重新从本机 `.eml` 解码指定 MIME 部分；不访问网络。

测试证据：`KeeprawMail.Core.Tests/ReaderDocumentTests.cs:179` 构造嵌套 `multipart/mixed` + `multipart/related`，断言中文附件名 `季度报告 中文.pdf`、附件字节保存和 cid 图片分离；另一个测试断言带 Content-ID 但明确是 attachment 的图片仍留在附件栏，不会从附件列表消失。

## 3. 远程图片默认阻断，cid 内嵌图正常显示

- 默认 CSP 在 `KeeprawMail.Core/Reading/ReaderDocument.cs:32`：图片只允许 `data:`。
- 用户明确允许后才用 `KeeprawMail.Core/Reading/ReaderDocument.cs:37` 的 CSP，才允许 `https:` / `http:` 图片。
- `KeeprawMail.Core/Reading/ReaderDocument.cs:48` 在默认模式删除远程 `src` / `poster`、`srcset` 和 CSS `url(http...)`，不是只靠 CSP 兜底。
- `KeeprawMail.Core/Reading/ReaderDocument.cs:67` 把 `cid:` 图片替换为本机 `.eml` 解码后的 `data:` 内容。
- `KeeprawMail.Core/Reading/ReaderDocument.cs:89` 默认阻止时给阅读页加“显示图片”和“总是显示此发件人的图片”。附件链接的解析也在 Core 的 `KeeprawMail.Core/Reading/ReaderDocument.cs:106`，不藏在界面代码里。

测试证据：`KeeprawMail.Core.Tests/ReaderDocumentTests.cs:151` 断言默认生成页面不包含 tracker 域名、不包含 `srcset=`，并包含阻止提示；`KeeprawMail.Core.Tests/ReaderDocumentTests.cs:169` 断言 cid 图片变成解码后的 base64 数据。

审查时修过的问题：第一版把远程 `src` 改成空字符串 `src=""`。后来改成删除整个属性，避免空 src 在浏览器里产生歧义。

## 4. 数据库结构版本 11 与元数据补齐

- `KeeprawMail.Core/Storage/EmailStore.cs:142` 结构版本升到 11。
- `KeeprawMail.Core/Storage/EmailStore.cs:169` 新增 `HasAttachment / MessageId / InReplyTo / ReferencesText`，随后审查时又补了 `LocalParseVersion`。`References` 是 SQLite 关键字，所以实际列名是 `ReferencesText`；`LocalParseVersion=0` 用来识别升级前还没回本机 `.eml` 补解析的完整邮件。
- `KeeprawMail.Core/Storage/EmailStore.cs:481` 迁移只检查并新增列，不删除账号、邮件、正文缓存或凭据。
- `KeeprawMail.Core/Imap/MailKitImapSession.cs:95` 邮件头同步保存 ENVELOPE 里的 `Message-ID` 和 `In-Reply-To`。
- `KeeprawMail.Core/Storage/EmailStore.Sync.cs:26` 的元数据更新不会用空 ENVELOPE 值覆盖已有值，也不会碰 `ReferencesText`。
- `KeeprawMail.Core/Sync/RawMessageDownloader.cs:83` 对已完整在本机的 `.eml` 重新解析并补写附件 / 回信头，不联网；`KeeprawMail.Core/Sync/RawMessageDownloader.cs:115` 对新下载邮件走同一套字段。后台完整下载遇到 `LocalParseVersion=0` 的旧完整邮件也只回本机文件，不重新下载（`KeeprawMail.Core/Sync/FullDownloadService.cs:169`）。
- 备份导出 / 导入保留这些列；旧备份缺少新列时按空值读取，见 `KeeprawMail.Core/Backup/MailBackupService.cs:518` 附近。

测试证据：`KeeprawMail.Core.Tests/Sync/ConversationStorageTests.cs:11` 断言完整本地 `.eml` 不联网即可补齐附件标记和回信头；`KeeprawMail.Core.Tests/Sync/ConversationStorageTests.cs:59` 断言后续邮件头同步不会清掉 `References`。

审查时修过的问题：搜索联表后 `Emails.HasAttachment` 和 `EmailSearchDocuments.HasAttachment` 同名，SQLite 报 `ambiguous column name: HasAttachment`；`KeeprawMail.Core/Storage/EmailStore.Search.cs:47` 现在显式使用 `e.` 前缀选择邮件列。第一次全量测试因此有 40 个搜索测试失败，修复后 targeted 测试通过，最终全量结果见文末。

## 5. 阅读页：纯文本原生控件，HTML 才用 WebView2

- `KeeprawMail/Views/MailPage.xaml.cs:393` 先读本地正文再决定控件。
- `KeeprawMail/Views/MailPage.xaml.cs:539` 纯文本邮件用 WinUI `ScrollViewer / StackPanel / TextBlock / Button` 显示，不创建 WebView2。
- HTML 邮件仍使用 WebView2，但脚本关闭、导航取消；邮件链接继续交给系统浏览器 / 邮件程序。
- `KeeprawMail/Views/MailPage.xaml.cs:492` 处理“显示图片”；`KeeprawMail/Views/MailPage.xaml.cs:497` 处理“总是显示此发件人的图片”。
- `KeeprawMail/Views/MailPage.xaml.cs:635` 打开附件：从本机 `.eml` 解码到应用附件缓存，再交给系统默认程序。
- `KeeprawMail/Views/MailPage.xaml.cs:659` 另存附件：系统保存对话框选目标后写入。

审查时修过的问题：附件缓存路径原来没有使用附件序号，同一封邮件里两个相同文件名会互相覆盖；现在缓存路径包含附件序号。

## 6. 按发件人记住远程图片选择

- 设置键在 `KeeprawMail/Services/SettingsService.cs:43`，只保存小写邮箱地址和 0/1，不保存邮件内容。
- `KeeprawMail/Services/SettingsService.cs:140` 读取选择，`KeeprawMail/Services/SettingsService.cs:146` 保存选择。
- 打开 HTML 邮件时 `KeeprawMail/Views/MailPage.xaml.cs:446` 先查发件人选择；点击“总是显示”后保存并重新渲染。

## 7. 会话归并算法、列表展开和关闭设置

- Core 算法在 `KeeprawMail.Core/Conversations/ConversationThreader.cs:15`：输入任意邮件集合和四个取值函数，输出可测试的分组。
- 算法只使用 `Message-ID / In-Reply-To / References`，不用主题猜测；References 链用并查集连通，最新邮件做代表行。
- `KeeprawMail/ViewModels/MainViewModel.cs:316` 把当前已加载邮件交给算法，代表行保存其它成员到 `ConversationChildren`。
- `KeeprawMail/Views/MailPage.xaml:278` 列表行有“N 封邮件的会话”按钮；`KeeprawMail/Views/MailPage.xaml:292` 展开后每一封成员都可单独点击。
- `KeeprawMail/Views/MailPage.xaml.cs:283` 展开 / 收起，`ConversationChild_Click` 打开成员邮件。
- 设置页开关在 `KeeprawMail/Views/SettingsPage.xaml.cs:143`；保存后立即调用 `KeeprawMail/ViewModels/MainViewModel.cs:306` 重算当前列表。
- 回形针标记在 `KeeprawMail/Views/MailPage.xaml:232`。

测试证据：`KeeprawMail.Core.Tests/ConversationThreaderTests.cs:13` 覆盖 References 传递链；`:30` 覆盖尖括号、空白和大小写；`:43` 断言主题相似但没有共同 ID 不错误合并；`:58` 覆盖只有 References 没有 In-Reply-To。

已知边界：列表和搜索是分页加载。算法只归并当前已加载到本机内存的邮件；继续滚动加载更多成员后会重新归并。这个边界已写进 `docs/SyncDesign.md` 和人工验收。

## 8. 文档和人工验收

- `docs/SyncDesign.md` 增加第 13 节，说明 v11 列、元数据来源、附件 / cid / 远程图片策略和分页归并边界。
- `docs/SearchDesign.md` 增加第 9 节，说明搜索附件标记和列表附件标记使用同一 MIME 解析结果，并记录同名列必须加表前缀。
- `docs/WindowsManualVerification.md` 增加第 24 节，状态“待人工验证”，覆盖附件打开 / 另存、纯文本原生显示、远程图片网络行为、cid 图片、会话归并和备份升级。

## 9. 本机测试记录

已实际运行的 targeted 测试：

- `dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~ReaderDocumentTests"`：25 通过、0 失败。
- `dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~ConversationStorageTests"`：2 通过、0 失败；`ConversationThreaderTests` 此前 4 通过、0 失败。
- `dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~MailboxCatalogTests.ListAndScopedSearch|FullyQualifiedName~FullTextSearchTests.TwoCharacterWord"`：2 通过、0 失败（这是修复 HasAttachment 列歧义后的确认）。
- `dotnet build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore -v:m`：0 警告、0 错误。

第一次全量测试命令：

`dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore -v:m`

结果：316 通过、40 失败、0 跳过。40 个失败都是搜索 SQL 的 `ambiguous column name: HasAttachment`，不是 40 种独立问题；修复后必须看文末最终全量结果。

最终全量测试命令（最后一次代码修改之后运行，期间没有再改代码）：

`dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore -v:m`

结果：360 通过、0 失败、0 跳过。

最终 WinUI 构建命令（最后一次代码修改之后运行）：

`dotnet build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore -v:m`

结果：0 警告、0 错误。

GitHub CI：在 PR 检查里查看 Linux / Windows 两个任务结果；本文件记录提交前实际运行过的本机结果。


## 10. 第一次 Windows CI 失败与处理

第一次 Windows CI 的 Linux 任务已通过，Windows 任务失败 1 个测试：`FullDownload_PauseAndResume_StopsBetweenMessagesThenContinues`。失败不是功能断言错误，而是测试只给后台暂停 / 恢复任务 5 秒；Windows CI 并行跑完整套件时慢，5 秒时只有第一封完成。这个测试在修改前已在本机连续运行 5 次都通过，说明它是时间敏感的测试问题，不是本任务改出的服务器 / 本地数据不一致。

处理：`KeeprawMail.Core.Tests/Sync/FullDownloadTests.cs:331` 把测试等待后台任务的上限从 5 秒调到 15 秒，并写明原因。产品代码没有为这个问题加重试或吞错。

修正后再次实际运行：

- `dotnet test KeeprawMail.Core.Tests/KeeprawMail.Core.Tests.csproj -c Release --no-restore -v:m`：360 通过、0 失败、0 跳过。
- `dotnet build KeeprawMail/KeeprawMail.csproj -c Release -p:Platform=x64 --no-restore -v:m`：0 警告、0 错误。
