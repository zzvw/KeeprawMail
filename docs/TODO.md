# 待办

已经确认要做、还没有开工的事项。做完一项就从这里删掉。

下面“设计规范”“写邮件”“主窗口”三节共四项，放在同一个 PR 里做，在 Windows 上实际构建、运行、截图验证。“同步”一节单独处理。

## 设计规范

- [ ] `KeeprawMail/Assets/Keepraw/` 换成 `design-v1.1.1`（现在是 `design-v1.1.0`）。新版文件由仓库所有者提供，整个文件夹替换，不在本地改；新版多一个 `KeeprawFlushInput.xaml`，生成操作同为 `Page`。同时把 `VERSION` 和 `AGENTS.md` 里的版本号改成 `design-v1.1.1`。新版规范还没有在 Windows 上编译过，这里是第一次；编译不过或显示不对时，把问题报告给仓库所有者，不要改这个文件夹里的文件。
- [ ] 换完以后，删掉程序里为 `design-v1.1.0` 临时写的东西，改用规范里的同等样式。界面应当和换之前一样。

  | 现在（程序里临时写的） | 换成（`design-v1.1.1` 自带） |
  | --- | --- |
  | `App.xaml` 里的 `AppPrimaryFill…`、`AppOnPrimaryFill…` 资源，以及对 `AccentButton…`、`ToggleSwitch…On…` 的覆盖 | 整段删除，规范已经把主按钮和开关的“开”改成中灰 |
  | `App.xaml` 的 `ToolbarButtonStyle` | `KrToolbarButtonStyle` |
  | `App.xaml` 的 `ToolbarIconButtonStyle` | `KrToolbarIconButtonStyle` |
  | `App.xaml` 的 `RowTextButtonStyle` | `KrRowTextButtonStyle` |
  | `App.xaml` 的 `SegmentButtonStyle` | `KrSegmentButtonStyle` |
  | `Styles/FlushInput.xaml` | `Assets/Keepraw/KeeprawFlushInput.xaml`，原文件删除 |
  | `ComposeView.xaml` 的 `ComposeRowStyle` | `KrFlushRowStyle` |
  | `ComposeView.xaml` 的 `AttachmentChipStyle` | `KrChipStyle` |
  | `SettingsPage.xaml` 的 `SettingsRowStyle` | `KrSettingsRowStyle` |
  | `SettingsPage.xaml` 的 `SettingsGroupHeaderStyle` | `KrGroupHeaderStyle` |
  | `SettingsPage.xaml` 的 `SettingsPageIntroStyle` | 基于 `KrSecondaryTextStyle`，只保留 `Margin` |

  其余本地样式（`ComposeRowLabelStyle`、`SettingsHintStyle`、`ReaderTabHostStyle`、`TitleBarButtonStyle` 等）规范里没有对应项，保留。

  要特别看的三处，都是规范这一版改了行为：无边框下拉框（搜索范围、发件账号）鼠标悬停时不再有底色；普通下拉框悬停底色和输入框相同；危险按钮按住时比原来略深。

## 写邮件

- [ ] 格式工具栏：加粗、斜体、下划线、项目列表、编号列表、引用、链接、清除格式。无边框图标，放在“发送”和添加附件的回形针之后。现在正文区没有任何格式按钮。

## 主窗口

- [ ] 标签页开得多时（6 个起），最新打开的标签在可见范围之外，要点标签栏的滚动箭头才看得到。新开或切换到的标签应当自动滚动到可见。
- [ ] 关掉唯一的读信标签后，再点邮件列表里仍处于选中状态的那封邮件，不会重新打开。

## 同步

- [ ] QQ 邮箱服务器上有文件夹没有同步下来，原因未查明。本地模拟服务器上的多层文件夹能正常同步；需要真实账号同步一次后的诊断日志（里面有服务器返回的文件夹列表）才能继续查。
