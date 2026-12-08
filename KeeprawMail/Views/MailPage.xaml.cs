using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using KeeprawMail.ViewModels;
using KeeprawMail.Models;
using KeeprawMail.Core.Compose;
using KeeprawMail.Core.Reading;
using KeeprawMail.Core.Sync;
using System;
using System.Collections.Generic;
using System.Linq;

namespace KeeprawMail.Views
{
    public sealed partial class MailPage : Page
    {
        public MainViewModel ViewModel => App.MainViewModel;

        // 缓存已打开的标签页 (Key = Email ID)
        private Dictionary<string, TabViewItem> _openTabs = new Dictionary<string, TabViewItem>();

        // 每个标签页当前的加载任务（关闭标签页时取消不再需要的正文下载）
        private readonly Dictionary<TabViewItem, System.Threading.CancellationTokenSource> _tabLoads = new();
        // 每个阅读标签页“按当前选项重新生成页面”的做法：切换深色 / 浅色主题时用它重画已打开的邮件
        private readonly Dictionary<TabViewItem, Func<System.Threading.Tasks.Task>> _tabReloads = new();
        private const int MaxTabCount = 10;

        /// <summary>写信标签页的上下文：账号、回复 / 转发类型、原邮件与正在替换的服务器草稿。</summary>
        private sealed class ComposeTabState
        {
            public required string DraftId { get; init; }
            public required string AccountId { get; init; }
            public ComposeKind Kind { get; init; } = ComposeKind.New;
            public string? OriginalPath { get; init; }
            public MimeKit.MimeMessage? OriginalMessage { get; init; }
            public string? ReplaceDraftMailbox { get; init; }
            public uint? ReplaceDraftUid { get; init; }
            public System.Threading.SemaphoreSlim SaveLock { get; } = new(1, 1);
        }

        private Core.Layout.PaneLayout _layout = Core.Layout.PaneLayout.Default;

        /// <summary>把 _layout 里的宽度和折叠状态套到界面上。</summary>
        private void ApplyPaneLayout()
        {
            NavColumn.Width = new GridLength(_layout.EffectiveNavWidth);
            NavExpandedPanel.Visibility = _layout.NavCollapsed ? Visibility.Collapsed : Visibility.Visible;
            NavCompactPanel.Visibility = _layout.NavCollapsed ? Visibility.Visible : Visibility.Collapsed;
            NavSplitter.Visibility = NavExpandedPanel.Visibility;

            ListColumn.Width = new GridLength(_layout.EffectiveListWidth);
            ListPane.Visibility = _layout.ListCollapsed ? Visibility.Collapsed : Visibility.Visible;
            ListSplitter.Visibility = ListPane.Visibility;
        }

        private async System.Threading.Tasks.Task SavePaneLayoutAsync()
        {
            try
            {
                await App.SettingsService.SavePaneLayoutAsync(_layout);
            }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = "保存分栏宽度失败：" + ex.Message;
            }
        }

        /// <summary>标题栏按钮：导航栏在完整和只剩图标之间切换。</summary>
        public System.Threading.Tasks.Task ToggleNavPaneAsync()
        {
            _layout = _layout with { NavCollapsed = !_layout.NavCollapsed };
            ApplyPaneLayout();
            return SavePaneLayoutAsync();
        }

        /// <summary>标题栏按钮：隐藏 / 显示邮件列表，隐藏后阅读区占满。</summary>
        public System.Threading.Tasks.Task ToggleListPaneAsync()
        {
            _layout = _layout with { ListCollapsed = !_layout.ListCollapsed };
            ApplyPaneLayout();
            return SavePaneLayoutAsync();
        }

        private void NavSplitter_Dragged(object? sender, double delta)
        {
            _layout = _layout.DragNav(delta);
            ApplyPaneLayout();
        }

        private void ListSplitter_Dragged(object? sender, double delta)
        {
            _layout = _layout.DragList(delta);
            ApplyPaneLayout();
        }

        private async void Splitter_DragCompleted(object? sender, EventArgs e) => await SavePaneLayoutAsync();

        private async void MailPage_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                _layout = await App.SettingsService.GetPaneLayoutAsync();
            }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = "读取分栏宽度失败，已使用默认宽度：" + ex.Message;
            }
            ApplyPaneLayout();
        }

        private void AddAccountButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.MainWindowInstance is MainWindow window) window.ShowAddAccount();
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (App.MainWindowInstance is MainWindow window) window.ShowSettings();
        }

        public MailPage()
        {
            this.InitializeComponent();
            InitializePluginUi();
            ActualThemeChanged += (_, _) =>
            {
                foreach (var reload in _tabReloads.Values.ToList())
                    _ = reload();
            };
            EmailListView.Loaded += EmailListView_Loaded;
            
            // 手动同步邮件列表 (绕过 Native AOT ItemsSource 问题)
            SyncEmailList();
            ViewModel.Emails.CollectionChanged += OnEmailsCollectionChanged;
            ViewModel.FolderItems.CollectionChanged += OnFolderItemsCollectionChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ViewModel.SyncFinishedWithProblems += OnSyncFinishedWithProblems;
            ViewModel.MailOperationFailed += OnMailOperationFailed;
            ViewModel.MailEntriesRemoved += OnMailEntriesRemoved;
            this.Loaded += MailPage_Loaded;
            this.Unloaded += (s, e) =>
            {
                UninitializePluginUi();
                ViewModel.SyncFinishedWithProblems -= OnSyncFinishedWithProblems;
                ViewModel.MailOperationFailed -= OnMailOperationFailed;
                ViewModel.MailEntriesRemoved -= OnMailEntriesRemoved;
                ViewModel.FolderItems.CollectionChanged -= OnFolderItemsCollectionChanged;
                ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            };
        }

        /// <summary>同步有失败时弹窗列出失败账号、失败阶段与可操作的说明（状态栏只放得下一行）。</summary>
        private async void OnSyncFinishedWithProblems(object? sender, System.Collections.Generic.IReadOnlyList<AccountSyncReport> reports)
        {
            if (this.XamlRoot == null) return;
            var text = string.Join("\n\n", reports.Where(r => r.Status != AccountSyncStatus.Success).Select(r => r.Describe()));
            var dialog = new ContentDialog
            {
                Title = reports.Any(r => r.Status == AccountSyncStatus.Failed) ? "部分账号同步失败" : "同步部分成功",
                Content = new ScrollViewer { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }, MaxHeight = 400 },
                CloseButtonText = "知道了",
                XamlRoot = this.XamlRoot
            };
            try { await dialog.ShowAsync(); } catch { /* 已有对话框打开时忽略，状态栏仍显示摘要 */ }
        }

        /// <summary>邮件操作失败：逐封列出服务器返回 / 断线 / 本地更新失败原因，不能只写调试日志。</summary>
        private async void OnMailOperationFailed(object? sender, System.Collections.Generic.IReadOnlyList<string> lines)
        {
            if (this.XamlRoot == null || lines.Count == 0) return;
            var dialog = new ContentDialog
            {
                Title = "邮件操作未完成",
                Content = new ScrollViewer { Content = new TextBlock { Text = string.Join("\n", lines), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }, MaxHeight = 400 },
                CloseButtonText = "知道了",
                XamlRoot = this.XamlRoot
            };
            try { await dialog.ShowAsync(); } catch { /* 已有对话框打开时状态栏仍显示摘要 */ }
        }

        /// <summary>删除 / 归档 / 移动成功后，源邮件 ID 已不存在；关闭仍指向旧 ID 的阅读标签页。</summary>
        private void OnMailEntriesRemoved(object? sender, System.Collections.Generic.IReadOnlyList<string> removedIds)
        {
            foreach (var id in removedIds)
            {
                if (_openTabs.Remove(id, out var tab))
                {
                    _tabReloads.Remove(tab);
                    if (_tabLoads.Remove(tab, out var load))
                    {
                        load.Cancel();
                        load.Dispose();
                    }
                    EmailTabView.TabItems.Remove(tab);
                    if (tab.Content is Grid grid) CloseWebViews(grid);
                }
            }
            if (EmailTabView.TabItems.Count == 0)
            {
                EmailTabView.Visibility = Visibility.Collapsed;
                PlaceholderText.Visibility = Visibility.Visible;
            }
        }

        private void OnFolderItemsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            FolderListView.SelectedItem = ViewModel.SelectedFolderItem;
        }

        private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ViewModel.SelectedFolderItem))
                FolderListView.SelectedItem = ViewModel.SelectedFolderItem;
        }

        private async void FolderListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.AddedItems.FirstOrDefault() is not FolderListItem item) return;
            if (item.IsHeader)
            {
                FolderListView.SelectedItem = ViewModel.SelectedFolderItem;
                return;
            }
            await ViewModel.SelectFolderAsync(item);
        }

        private void EmailListView_Loaded(object sender, RoutedEventArgs e)
        {
            if (FindDescendant<ScrollViewer>(EmailListView) is { } scroller)
            {
                scroller.ViewChanged += (_, args) =>
                {
                    if (!args.IsIntermediate && scroller.ExtentHeight > 0
                        && scroller.VerticalOffset + scroller.ViewportHeight >= scroller.ExtentHeight - 160)
                    {
                        _ = ViewModel.LoadNextInboxPageAsync();
                    }
                };
            }
        }

        private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T wanted) return wanted;
                if (FindDescendant<T>(child) is { } nested) return nested;
            }
            return null;
        }

        private async void ListFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            var filter = (sender.SelectedItem?.Tag as string) switch
            {
                "Unread" => Core.Storage.MailListFilter.Unread,
                "Starred" => Core.Storage.MailListFilter.Starred,
                "HasAttachment" => Core.Storage.MailListFilter.HasAttachment,
                _ => Core.Storage.MailListFilter.All,
            };
            await ViewModel.SetListFilterAsync(filter);
        }

        private void SyncEmailList()
        {
            EmailListView.Items.Clear();
            foreach (var email in ViewModel.Emails)
            {
                EmailListView.Items.Add(email);
            }
        }

        /// <summary>
        /// 增量同步列表项：添加 / 删除只改动对应的项（加载 200 封搜索结果时不再每加一封就整表重建），其它变化整表重建。
        /// 任何不一致时回退为整表重建，保证列表与 ViewModel.Emails 完全一致（不会残留旧搜索结果）。
        /// </summary>
        private void OnEmailsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            var items = EmailListView.Items;
            switch (e.Action)
            {
                case System.Collections.Specialized.NotifyCollectionChangedAction.Add
                    when e.NewItems != null && e.NewStartingIndex >= 0 && e.NewStartingIndex <= items.Count:
                    for (var i = 0; i < e.NewItems.Count; i++)
                        items.Insert(e.NewStartingIndex + i, e.NewItems[i]);
                    break;
                case System.Collections.Specialized.NotifyCollectionChangedAction.Remove
                    when e.OldItems != null && e.OldStartingIndex >= 0 && e.OldStartingIndex + e.OldItems.Count <= items.Count:
                    for (var i = 0; i < e.OldItems.Count; i++)
                        items.RemoveAt(e.OldStartingIndex);
                    break;
                default:
                    SyncEmailList();
                    return;
            }
            if (items.Count != ViewModel.Emails.Count)
                SyncEmailList();
        }

        /// <summary>发件箱状态入口：列出未完成的邮件与失败原因，可把所有失败重新放回队列。</summary>
        private async void OutboxButton_Click(object sender, RoutedEventArgs e)
        {
            var items = await ViewModel.GetOutboxItemsAsync();
            var text = items.Count == 0 ? "发件箱是空的。" : string.Join("\n\n", items.Select(item =>
                $"《{item.Subject}》\n状态：{Core.Sending.OutboxService.DescribeState(item.State)}"
                + (item.Error.Length == 0 ? "" : $"\n原因：{item.Error}")));
            var dialog = new ContentDialog
            {
                Title = "发件箱",
                Content = new ScrollViewer { MaxHeight = 420, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } },
                PrimaryButtonText = items.Any(x => x.State == Core.Sending.OutboxState.Failed) ? "全部重试" : null,
                CloseButtonText = "关闭",
                XamlRoot = this.XamlRoot,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary) await ViewModel.RetryFailedOutboxAsync();

            foreach (var item in items.Where(x => x.State == Core.Sending.OutboxState.Unconfirmed))
            {
                var confirm = new ContentDialog
                {
                    Title = "这封邮件不确定是否已发出",
                    Content = new TextBlock { Text = $"《{item.Subject}》\n收件人：{item.ToText}\n\n{item.Error}", TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = "重新发送",
                    SecondaryButtonText = "已发出，不再发送",
                    CloseButtonText = "稍后决定",
                    XamlRoot = this.XamlRoot,
                };
                var choice = await confirm.ShowAsync();
                if (choice == ContentDialogResult.None) continue;
                await ViewModel.ResolveUnconfirmedOutboxAsync(item.Id, resend: choice == ContentDialogResult.Primary);
            }
        }

        /// <summary>
        /// 邮件列表选择变化事件 - 使用 TabView
        /// </summary>
        private async void EmailListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            System.Diagnostics.Debug.WriteLine($"==> EmailListView_SelectionChanged 被调用");
            
            if (EmailListView.SelectedItems.Count == 1 && e.AddedItems.Count == 1 && EmailListView.SelectedItem is EmailMessage selectedEmail)
            {
                System.Diagnostics.Debug.WriteLine($"==> 选中邮件: {selectedEmail.Subject} (ID: {selectedEmail.Id})");
                
                await OpenEmailMessageAsync(selectedEmail);
            }
        }


        /// <summary>通知点击后按本地 Id 打开邮件；邮件不在当前分页里也能打开，因为直接从数据库读该行。</summary>
        public async System.Threading.Tasks.Task OpenEmailByIdAsync(string emailId)
        {
            var db = new Data.DatabaseContext();
            var email = await db.GetEmailByIdAsync(emailId);
            if (email == null)
            {
                ViewModel.StatusMessage = "通知对应的邮件已不在本地（可能已被删除或移出该文件夹）。";
                return;
            }
            var existing = ViewModel.Emails.FirstOrDefault(e => e.Id == emailId);
            if (existing != null) email = existing;
            EmailListView.SelectedItem = existing;
            await OpenEmailMessageAsync(email);
        }

        /// <summary>打开一封邮件（列表主行或展开的会话成员都会走这里）。</summary>
        private async System.Threading.Tasks.Task OpenEmailMessageAsync(EmailMessage selectedEmail)
        {
            // 更新 ViewModel (保持兼容性)
            ViewModel.SelectedEmail = selectedEmail;

            // 标记为已读：服务器失败时邮件保持未读，并弹出原因
            if (!selectedEmail.IsRead)
            {
                _ = ViewModel.MarkAsReadAsync(selectedEmail); // 不阻塞打开本地正文；失败会弹出原因并保持未读
            }

            if (IsDraftMailbox(selectedEmail.Mailbox))
            {
                await OpenServerDraftAsync(selectedEmail);
                return;
            }

            if (_openTabs.ContainsKey(selectedEmail.Id))
            {
                EmailTabView.SelectedItem = _openTabs[selectedEmail.Id];
            }
            else
            {
                await CreateEmailTabAsync(selectedEmail);
            }
        }

        private void ConversationToggleButton_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is EmailMessage email)
                email.ConversationExpanded = !email.ConversationExpanded;
        }

        private async void ConversationChild_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is EmailMessage email)
                await OpenEmailMessageAsync(email);
        }

        private static bool IsDraftMailbox(string mailbox)
        {
            var leaf = mailbox.Split('/').LastOrDefault() ?? mailbox;
            return leaf.Equals("Drafts", StringComparison.OrdinalIgnoreCase) || leaf.Equals("草稿", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>草稿文件夹里的邮件直接回到编辑器；同一份服务器草稿通过 UID 映射替换，不产生多份副本。</summary>
        private async System.Threading.Tasks.Task OpenServerDraftAsync(EmailMessage email)
        {
            var ensure = await ViewModel.EnsureBodyAvailableAsync(email, System.Threading.CancellationToken.None);
            if (!ensure.Success)
            {
                ViewModel.StatusMessage = $"无法打开草稿：完整邮件下载失败：{ensure.Error}";
                return;
            }
            var original = await MimeKit.MimeMessage.LoadAsync(email.BodyLocalPath);
            var local = LocalMailReader.Extract(original);
            var body = local.IsHtml ? local.Body : System.Net.WebUtility.HtmlEncode(local.Body).Replace("\n", "<br/>");
            var draftId = "serverdraft_" + email.AccountId.Replace("-", "") + "_" + (email.ImapUid?.ToString() ?? "local");
            MimeKit.MimeMessage? threadOriginal = null;
            var kind = ComposeKind.New;
            if (!string.IsNullOrEmpty(original.InReplyTo))
            {
                threadOriginal = new MimeKit.MimeMessage { MessageId = original.InReplyTo };
                foreach (var reference in original.References) threadOriginal.References.Add(reference);
                kind = ComposeKind.Reply;
            }
            await CreateComposeTabAsync(
                original.To.ToString(),
                original.Cc.ToString(),
                original.Bcc.ToString(),
                original.Subject,
                body,
                draftId,
                kind,
                originalPath: null,
                initialAttachments: ExtractComposeAttachments(original),
                originalMessage: threadOriginal,
                replaceDraftMailbox: email.Mailbox,
                replaceDraftUid: email.ImapUid,
                accountId: email.AccountId);
        }

        private static IReadOnlyList<ComposeAttachment> ExtractComposeAttachments(MimeKit.MimeMessage message)
        {
            var result = new List<ComposeAttachment>();
            foreach (var entity in message.Attachments)
            {
                if (entity is not MimeKit.MimePart part || part.Content == null) continue;
                using var copy = new MemoryStream();
                part.Content.DecodeTo(copy);
                result.Add(new ComposeAttachment(part.FileName ?? "attachment", part.ContentType.MimeType, copy.ToArray()));
            }
            return result;
        }

        /// <summary>
        /// 创建邮件标签页
        /// </summary>
        private async System.Threading.Tasks.Task CreateEmailTabAsync(EmailMessage email)
        {
            // 限制标签数量
            if (_openTabs.Count >= MaxTabCount && EmailTabView.TabItems.Count > 0)
            {
                if (EmailTabView.TabItems[0] is TabViewItem oldestTab)
                    CloseTab(oldestTab);
            }

            // 标签页内容容器：正常时放 WebView2，出错时放错误提示和“重试”按钮
            var host = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            var tabItem = new TabViewItem
            {
                Header = TruncateString(email.Subject, 30),
                Content = host,
                Tag = email.Id, // 邮件 ID（只用于查找标签页，绝不用作文件名）
                IconSource = new SymbolIconSource { Symbol = Symbol.Mail }
            };

            // 先添加到 TabView（这样 WebView2 才在可视化树中）
            EmailTabView.TabItems.Add(tabItem);
            EmailTabView.SelectedItem = tabItem;
            _openTabs[email.Id] = tabItem;

            PlaceholderText.Visibility = Visibility.Collapsed;
            EmailTabView.Visibility = Visibility.Visible;

            await LoadEmailIntoTabAsync(email, tabItem, host);
        }

        /// <summary>
        /// 在标签页中加载邮件：先读本地正文；纯文本用原生控件，HTML 才初始化 WebView2（关闭脚本、拦截导航）。
        /// 任何一步失败都会在标签页里显示阶段和原因，并提供“重试”。
        /// </summary>
        private async System.Threading.Tasks.Task LoadEmailIntoTabAsync(EmailMessage email, TabViewItem tabItem, Grid host, bool allowRemoteImages = false, bool originalColors = false)
        {
            _tabReloads[tabItem] = () => LoadEmailIntoTabAsync(email, tabItem, host, allowRemoteImages, originalColors);
            CloseWebViews(host);
            host.Children.Clear();
            host.RowDefinitions.Clear();
            host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var contentHost = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Grid.SetRow(contentHost, 1);
            host.Children.Add(contentHost);

            // 取消该标签页上一次尚未完成的加载（例如连续点击“重试”）
            if (_tabLoads.Remove(tabItem, out var previous))
            {
                previous.Cancel();
                previous.Dispose();
            }
            var cts = new System.Threading.CancellationTokenSource();
            _tabLoads[tabItem] = cts;

            // 1. 确保完整 .eml 可用：本地已有时不联网；缺失时按邮件所属账号立即优先下载这一封（含附件）
            contentHost.Children.Add(BuildLoadingPanel());
            Core.Sync.RawMessageResult ensure;
            try
            {
                ensure = await ViewModel.EnsureBodyAvailableAsync(email, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return; // 标签页已关闭或已重新加载
            }
            catch (Exception ex)
            {
                if (cts.IsCancellationRequested) return;
                ensure = Core.Sync.RawMessageResult.Fail(ex.Message);
            }
            if (cts.IsCancellationRequested || !_tabLoads.TryGetValue(tabItem, out var current) || !ReferenceEquals(current, cts))
                return;
            contentHost.Children.Clear();
            if (!ensure.Success)
            {
                // “重试”会再次调用本方法：缓存仍缺失，因此会真正重新下载正文
                ShowTabError(email, tabItem, host, SyncStageNames.Display(ensure.FailedStage ?? SyncStage.FetchBody), ensure.Error ?? "未知错误");
                return;
            }

            var stage = "读取本地正文";
            try
            {
                var load = await ReaderDocument.LoadBodyAsync(email.BodyLocalPath, Data.AppPaths.BodyCache);
                if (!load.Success)
                    DiagnosticLog.Write("reader", $"body unavailable: {load.Error}");

                if (load.Success && !load.IsHtml)
                {
                    ShowPlainTextEmail(email, contentHost, load);
                    await AddReadingPluginBarAsync(email, host);
                    return;
                }

                var rememberedImages = load.Success && await App.SettingsService.GetRemoteImagesAllowedForSenderAsync(email.SenderAddress);
                var showRemoteImages = allowRemoteImages || rememberedImages;
                var actionToken = ReaderDocument.NewActionToken();
                var dark = ActualTheme == ElementTheme.Dark;
                var appearance = !dark ? ReaderAppearance.Light
                    : originalColors ? ReaderAppearance.DarkOriginal
                    : ReaderAppearance.Dark;
                var html = load.Success
                    ? ReaderDocument.Build(email.Subject, email.SenderName, email.SenderAddress, email.FullDateTooltip, load.Content, load.IsHtml, load.Attachments, load.InlineImages, showRemoteImages, actionToken, appearance)
                    : ReaderDocument.BuildError(email.Subject, "无法显示邮件正文", load.Error ?? "未知错误", dark);

                stage = "创建 WebView2";
                var webView = new WebView2
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    // 页面画出来之前的底色跟主题一致，深色下不闪白
                    DefaultBackgroundColor = dark
                        ? Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20)
                        : Microsoft.UI.Colors.White,
                };
                contentHost.Children.Add(webView);
                EmailTabView.UpdateLayout();

                stage = "WebView2 初始化";
                await webView.EnsureCoreWebView2Async();
                var core = webView.CoreWebView2;

                // 外来邮件 HTML 不可信：关闭脚本与一切宿主交互
                var settings = core.Settings;
                settings.IsScriptEnabled = false;
                settings.AreDefaultScriptDialogsEnabled = false;
                settings.IsWebMessageEnabled = false;
                settings.AreHostObjectsAllowed = false;
                settings.AreDevToolsEnabled = false;
                settings.IsStatusBarEnabled = false;
                settings.IsPasswordAutosaveEnabled = false;
                settings.IsGeneralAutofillEnabled = false;

                // 阅读页自己不联网：http/https 请求一律由这里接管。用户允许显示图片时，
                // 图片由主程序按该账号生效的代理下载；其余请求全部拒绝。
                stage = "解析图片代理";
                var imageAccount = ViewModel.Accounts.First(a => a.Id == email.AccountId);
                var imageProxy = showRemoteImages ? await Services.AppServices.ResolveProxyAsync(imageAccount) : null;
                var failedImages = 0;
                core.AddWebResourceRequestedFilter("http://*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("https://*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += async (s, e) =>
                {
                    var deferral = e.GetDeferral();
                    try
                    {
                        if (imageProxy is null || e.ResourceContext != CoreWebView2WebResourceContext.Image)
                        {
                            e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked", "");
                            return;
                        }
                        var image = await Services.AppServices.RemoteImages.FetchAsync(e.Request.Uri, imageProxy);
                        var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                        using (var writer = new Windows.Storage.Streams.DataWriter(stream))
                        {
                            writer.WriteBytes(image.Bytes);
                            await writer.StoreAsync();
                            writer.DetachStream();
                        }
                        stream.Seek(0);
                        e.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: " + image.ContentType);
                    }
                    catch (Exception ex) when (ex is RemoteImageException or System.Net.Http.HttpRequestException or TaskCanceledException or System.IO.IOException)
                    {
                        e.Response = core.Environment.CreateWebResourceResponse(null, 502, "Failed", "");
                        failedImages++;
                        ViewModel.StatusMessage = $"有 {failedImages} 张远程图片没有显示：{ex.Message}";
                    }
                    finally
                    {
                        deferral.Complete();
                    }
                };

                stage = "写入阅读页面";
                var cache = Data.AppPaths.ReaderCache;
                // 文件名 = SHA-256(邮件 ID)；邮件 ID 含 | : / 等 Windows 禁用字符，不能直接用作文件名
                var pagePath = await cache.WriteTextAsync(cache.GetFlatPath(email.Id), html);
                var pageUri = new Uri(pagePath);

                ulong? pageNavigationId = null;
                core.NavigationStarting += (s, e) =>
                {
                    if (IsSameDocument(e.Uri, pageUri))
                    {
                        pageNavigationId ??= e.NavigationId;
                        return;
                    }
                    // 邮件里的链接一律不在阅读器中打开；附件链接从本地 .eml 解码，http/https/mailto 交给系统浏览器 / 邮件程序
                    e.Cancel = true;
                    switch (ReaderDocument.ParseAction(e.Uri, actionToken, out var attachmentIndex))
                    {
                        case ReaderAction.ShowImages:
                            _ = LoadEmailIntoTabAsync(email, tabItem, host, allowRemoteImages: true, originalColors);
                            break;
                        case ReaderAction.ShowImagesAlways:
                            _ = RememberSenderImagesAndReloadAsync(email, tabItem, host, originalColors);
                            break;
                        case ReaderAction.ShowOriginalColors:
                            _ = LoadEmailIntoTabAsync(email, tabItem, host, showRemoteImages, originalColors: true);
                            break;
                        case ReaderAction.ShowDarkColors:
                            _ = LoadEmailIntoTabAsync(email, tabItem, host, showRemoteImages, originalColors: false);
                            break;
                        case ReaderAction.OpenAttachment:
                            _ = OpenAttachmentAsync(email, attachmentIndex, load.Attachments);
                            break;
                        case ReaderAction.SaveAttachment:
                            _ = SaveAttachmentAsAsync(email, attachmentIndex, load.Attachments);
                            break;
                        default:
                            OpenExternally(e.Uri);
                            break;
                    }
                };
                core.FrameNavigationStarting += (s, e) => e.Cancel = true;
                core.NewWindowRequested += (s, e) =>
                {
                    e.Handled = true;
                    OpenExternally(e.Uri);
                };
                core.DownloadStarting += (s, e) => e.Cancel = true;
                core.PermissionRequested += (s, e) => e.State = CoreWebView2PermissionState.Deny;
                core.NavigationCompleted += (s, e) =>
                {
                    if (e.NavigationId != pageNavigationId || e.IsSuccess)
                        return;
                    DiagnosticLog.Write("reader", $"navigation failed: {e.WebErrorStatus}");
                    ShowTabError(email, tabItem, host, "加载阅读页面", $"WebView2 导航失败：{e.WebErrorStatus}");
                };

                stage = "导航到阅读页面";
                core.Navigate(pageUri.AbsoluteUri);
                await AddReadingPluginBarAsync(email, host);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("reader", $"[{stage}] {ex.GetType().Name}: {ex.Message}");
                ShowTabError(email, tabItem, host, stage, ex.Message);
            }
        }

        /// <summary>纯文本邮件使用原生文本控件：不创建 WebView2；附件仍用本机按钮打开或另存。</summary>
        private void ShowPlainTextEmail(EmailMessage email, Grid host, BodyLoadResult load)
        {
            var panel = new StackPanel { Margin = new Thickness(24), Spacing = 10 };
            panel.Children.Add(new TextBlock { Text = email.Subject, FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = $"发件人：{email.SenderName} <{email.SenderAddress}>", Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemControlForegroundBaseMediumBrush"], TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = $"日期：{email.FullDateTooltip}", Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemControlForegroundBaseMediumBrush"] });
            panel.Children.Add(new TextBlock { Text = load.Content, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas") });
            if (load.Attachments.Count > 0)
            {
                panel.Children.Add(new TextBlock { Text = "附件", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) });
                foreach (var attachment in load.Attachments)
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    row.Children.Add(new TextBlock { Text = attachment.FileName, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                    var open = new Button { Content = "打开", Padding = new Thickness(8, 3, 8, 3) };
                    var index = attachment.Index;
                    open.Click += (_, _) => _ = OpenAttachmentAsync(email, index, load.Attachments);
                    var save = new Button { Content = "另存为", Padding = new Thickness(8, 3, 8, 3) };
                    save.Click += (_, _) => _ = SaveAttachmentAsAsync(email, index, load.Attachments);
                    row.Children.Add(open);
                    row.Children.Add(save);
                    panel.Children.Add(row);
                }
            }
            host.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        }

        private async System.Threading.Tasks.Task RememberSenderImagesAndReloadAsync(EmailMessage email, TabViewItem tabItem, Grid host, bool originalColors)
        {
            await App.SettingsService.SaveRemoteImagesAllowedForSenderAsync(email.SenderAddress, true);
            await LoadEmailIntoTabAsync(email, tabItem, host, allowRemoteImages: true, originalColors);
        }

        private static StackPanel BuildLoadingPanel()
        {
            var panel = new StackPanel { Margin = new Thickness(24), Spacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
            panel.Children.Add(new ProgressRing { IsActive = true, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Left });
            panel.Children.Add(new TextBlock { Text = "正在加载正文…", Opacity = 0.7 });
            return panel;
        }

        /// <summary>在标签页内显示错误（阶段 + 原因）和“重试”按钮。</summary>
        private void ShowTabError(EmailMessage email, TabViewItem tabItem, Grid host, string stage, string message)
        {
            CloseWebViews(host);
            host.Children.Clear();

            var retry = new Button { Content = "重试", Margin = new Thickness(0, 12, 0, 0) };
            retry.Click += async (s, e) => await LoadEmailIntoTabAsync(email, tabItem, host);

            var panel = new StackPanel { Margin = new Thickness(24), Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = "无法显示邮件正文", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = $"失败阶段：{stage}", TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            panel.Children.Add(new TextBlock { Text = "点击“重试”会重新从服务器下载正文；也可以关闭此标签页后重新打开邮件。", TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
            panel.Children.Add(retry);
            host.Children.Add(panel);
        }

        private static bool IsSameDocument(string? uri, Uri page)
        {
            if (string.IsNullOrEmpty(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out var u))
                return false;
            return Uri.Compare(u, page, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
        }


        private static string AttachmentCacheTarget(EmailMessage email, int index, string fileName)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(email.Id)))[..16];
            return System.IO.Path.Combine(Data.AppPaths.Root, "Attachments", hash, index.ToString(System.Globalization.CultureInfo.InvariantCulture), fileName);
        }

        private static bool TryGetAttachment(IReadOnlyList<Core.Reading.LocalMailAttachment> attachments, int index, out Core.Reading.LocalMailAttachment attachment)
        {
            var found = attachments.FirstOrDefault(x => x.Index == index);
            attachment = found!;
            return found != null;
        }

        /// <summary>打开附件：只从本地 .eml 解码到应用附件缓存，再交给系统默认程序；不访问网络。</summary>
        private async Task OpenAttachmentAsync(EmailMessage email, int index, IReadOnlyList<Core.Reading.LocalMailAttachment> attachments)
        {
            try
            {
                if (!TryGetAttachment(attachments, index, out var attachment))
                {
                    ViewModel.StatusMessage = "附件序号不存在。";
                    return;
                }
                var fileName = Core.Reading.LocalMailReader.SafeAttachmentFileName(attachment.FileName, index);
                var target = AttachmentCacheTarget(email, index, fileName);
                await Core.Reading.LocalMailReader.SaveAttachmentAsync(email.BodyLocalPath, index, target);
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(target);
                var launched = await Windows.System.Launcher.LaunchFileAsync(file);
                ViewModel.StatusMessage = launched ? $"已打开附件：{fileName}" : $"系统没有打开这个附件：{fileName}";
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("reader", $"attachment open failed: {ex.GetType().Name}: {ex.Message}");
                ViewModel.StatusMessage = $"打开附件失败：{ex.Message}";
            }
        }

        /// <summary>另存附件：先由系统保存对话框选目标，再从本地 .eml 解码写入。</summary>
        private async Task SaveAttachmentAsAsync(EmailMessage email, int index, IReadOnlyList<Core.Reading.LocalMailAttachment> attachments)
        {
            try
            {
                if (!TryGetAttachment(attachments, index, out var attachment))
                {
                    ViewModel.StatusMessage = "附件序号不存在。";
                    return;
                }
                var fileName = Core.Reading.LocalMailReader.SafeAttachmentFileName(attachment.FileName, index);
                var picker = new Windows.Storage.Pickers.FileSavePicker
                {
                    SuggestedFileName = fileName,
                    SettingsIdentifier = "keepraw-attachment-save",
                };
                var extension = System.IO.Path.GetExtension(fileName);
                if (string.IsNullOrEmpty(extension)) extension = ".bin";
                picker.FileTypeChoices.Add(attachment.ContentType, new List<string> { extension });
                if (App.MainWindowInstance != null)
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                }
                var target = await picker.PickSaveFileAsync();
                if (target == null) return;
                await Core.Reading.LocalMailReader.SaveAttachmentAsync(email.BodyLocalPath, index, target.Path);
                ViewModel.StatusMessage = $"附件已保存：{target.Name}";
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("reader", $"attachment save failed: {ex.GetType().Name}: {ex.Message}");
                ViewModel.StatusMessage = $"保存附件失败：{ex.Message}";
            }
        }

        private static void OpenExternally(string? uri)
        {
            if (string.IsNullOrEmpty(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out var u))
                return;
            if (u.Scheme is "http" or "https" or "mailto")
                _ = Windows.System.Launcher.LaunchUriAsync(u);
        }

        private static void CloseWebViews(Grid host)
        {
            foreach (var child in host.Children)
            {
                if (child is WebView2 wv)
                {
                    try { wv.Close(); } catch { }
                }
                else if (child is Grid nested)
                {
                    CloseWebViews(nested);
                }
                else if (child is Panel panel)
                {
                    foreach (var nestedPanelChild in panel.Children.OfType<Grid>()) CloseWebViews(nestedPanelChild);
                }
            }
        }

        private void CloseTab(TabViewItem tabItem)
        {
            _tabReloads.Remove(tabItem);
            if (_tabLoads.Remove(tabItem, out var load))
            {
                load.Cancel(); // 不再需要的正文下载随之取消（同一邮件仍被其它请求等待时不受影响）
                load.Dispose();
            }
            if (tabItem.Tag is string id)
                _openTabs.Remove(id);
            EmailTabView.TabItems.Remove(tabItem);
            if (tabItem.Content is Grid grid)
                CloseWebViews(grid);
        }

        /// <summary>
        /// 启动时清理阅读器页面缓存，以及旧版本写在系统临时目录里的 keepraw_email_*.html（含邮件内容）。
        /// 只删除应用缓存目录内的文件和该固定前缀的临时文件。
        /// </summary>
        public static void CleanupReaderCache()
        {
            var cache = Data.AppPaths.ReaderCache;
            if (System.IO.Directory.Exists(cache.Root))
            {
                foreach (var f in System.IO.Directory.GetFiles(cache.Root, "*.html"))
                    cache.TryDeleteFile(f, out _);
            }
            try
            {
                foreach (var f in System.IO.Directory.GetFiles(System.IO.Path.GetTempPath(), "keepraw_email_*.html"))
                {
                    try { System.IO.File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// 标签页关闭事件：关闭后可重新打开同一封邮件重试。
        /// </summary>
        private void EmailTabView_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
        {
            if (args.Tab is TabViewItem tabItem)
            {
                CloseTab(tabItem);

                if (sender.TabItems.Count == 0)
                {
                    EmailTabView.Visibility = Visibility.Collapsed;
                    PlaceholderText.Visibility = Visibility.Visible;
                }
            }
        }

        /// <summary>
        /// 截断字符串
        /// </summary>
        private string TruncateString(string str, int maxLength)
        {
            if (string.IsNullOrEmpty(str)) return "";
            return str.Length <= maxLength ? str : str.Substring(0, maxLength) + "...";
        }

        private async void NewMailButton_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel.SelectedAccount != null)
            {
                System.Diagnostics.Debug.WriteLine($"[MailPage] 新建邮件");
                await CreateComposeTabAsync();
            }
        }

        private List<EmailMessage> SelectedEmails() => EmailListView.SelectedItems.Cast<EmailMessage>().ToList();

        private async void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.DeleteMessagesAsync(SelectedEmails());
        }

        private async void ArchiveButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.ArchiveMessagesAsync(SelectedEmails());
        }

        private async void MarkReadButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.SetMessagesReadAsync(SelectedEmails(), read: true);
        }

        private async void MarkUnreadButton_Click(object sender, RoutedEventArgs e)
        {
            await ViewModel.SetMessagesReadAsync(SelectedEmails(), read: false);
        }

        /// <summary>移动前先列出该账号真实服务器文件夹；跨账号多选时分账号分别选择目标，避免把 QQ 的文件夹名发到 Gmail。</summary>
        private async void MoveButton_Click(object sender, RoutedEventArgs e)
        {
            var selected = SelectedEmails();
            if (selected.Count == 0)
            {
                ViewModel.StatusMessage = "请先选择要移动的邮件";
                return;
            }
            foreach (var accountGroup in selected.GroupBy(x => x.AccountId))
            {
                var groupEmails = accountGroup.ToList();
                if (groupEmails.All(x => x.IsLocal))
                {
                    await ViewModel.MoveMessagesAsync(groupEmails, "");
                    continue;
                }

                List<Core.Imap.RemoteMailboxInfo> folders;
                try
                {
                    folders = (await ViewModel.GetMailboxesAsync(accountGroup.Key)).ToList();
                }
                catch (Exception ex)
                {
                    ViewModel.StatusMessage = $"读取文件夹列表失败：{ex.Message}";
                    return;
                }
                if (folders.Count == 0)
                {
                    ViewModel.StatusMessage = "服务器没有返回可移动的文件夹";
                    return;
                }

                var list = new ListView
                {
                    ItemsSource = folders.Select(f => f.Name).ToList(),
                    SelectionMode = ListViewSelectionMode.Single,
                    MaxHeight = 360,
                };
                var dialog = new ContentDialog
                {
                    Title = accountGroup.Count() == selected.Count ? "移动到文件夹" : $"移动 {accountGroup.Count()} 封邮件到文件夹",
                    Content = list,
                    PrimaryButtonText = "移动",
                    CloseButtonText = "取消",
                    XamlRoot = this.XamlRoot,
                };
                dialog.PrimaryButtonClick += (s, args) =>
                {
                    if (list.SelectedItem == null) args.Cancel = true;
                };
                var choice = await dialog.ShowAsync();
                if (choice != ContentDialogResult.Primary || list.SelectedItem is not string destination) return;
                await ViewModel.MoveMessagesAsync(accountGroup.ToList(), destination);
            }
        }

        private async void ReplyButton_Click(object sender, RoutedEventArgs e)
        {
            await StartReplyAsync(replyAll: false);
        }

        private async void ReplyAllButton_Click(object sender, RoutedEventArgs e)
        {
            await StartReplyAsync(replyAll: true);
        }

        private async System.Threading.Tasks.Task StartReplyAsync(bool replyAll)
        {
            if (EmailListView.SelectedItem is EmailMessage email && ViewModel.SelectedAccount != null)
            {
                var ensure = await ViewModel.EnsureBodyAvailableAsync(email, System.Threading.CancellationToken.None);
                if (!ensure.Success)
                {
                    ViewModel.StatusMessage = $"无法回复：完整邮件下载失败：{ensure.Error}";
                    return;
                }
                var original = await MimeKit.MimeMessage.LoadAsync(email.BodyLocalPath);
                var local = LocalMailReader.Extract(original);
                var body = local.IsHtml ? local.Body : System.Net.WebUtility.HtmlEncode(local.Body).Replace("\n", "<br/>");
                var quotedBody = $"<br><br><br><hr><p><b>原始邮件</b></p><p><b>发件人:</b> {System.Net.WebUtility.HtmlEncode(email.SenderName)} &lt;{System.Net.WebUtility.HtmlEncode(email.SenderAddress)}&gt;</p><p><b>日期:</b> {System.Net.WebUtility.HtmlEncode(email.FullDateTooltip)}</p><p><b>主题:</b> {System.Net.WebUtility.HtmlEncode(email.Subject)}</p><br>{body}";
                var subject = email.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? email.Subject : "Re: " + email.Subject;
                var (to, cc) = MailComposer.ReplyRecipients(original, ViewModel.SelectedAccount.Email, replyAll);
                await CreateComposeTabAsync(to, cc, "", subject, quotedBody,
                    kind: replyAll ? ComposeKind.ReplyAll : ComposeKind.Reply, originalPath: email.BodyLocalPath);
            }
        }

        private async void ForwardButton_Click(object sender, RoutedEventArgs e)
        {
            if (EmailListView.SelectedItem is EmailMessage email && ViewModel.SelectedAccount != null)
            {
                var ensure = await ViewModel.EnsureBodyAvailableAsync(email, System.Threading.CancellationToken.None);
                if (!ensure.Success)
                {
                    ViewModel.StatusMessage = $"无法转发：完整邮件下载失败：{ensure.Error}";
                    return;
                }
                var local = await LocalMailReader.LoadAsync(email.BodyLocalPath);
                var body = local.IsHtml ? local.Body : System.Net.WebUtility.HtmlEncode(local.Body).Replace("\n", "<br/>");
                var forwardedBody = $"<br><br><br><hr><p><b>转发邮件</b></p><p><b>发件人:</b> {System.Net.WebUtility.HtmlEncode(email.SenderName)} &lt;{System.Net.WebUtility.HtmlEncode(email.SenderAddress)}&gt;</p><p><b>日期:</b> {System.Net.WebUtility.HtmlEncode(email.FullDateTooltip)}</p><p><b>主题:</b> {System.Net.WebUtility.HtmlEncode(email.Subject)}</p><br>{body}";
                var subject = email.Subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) ? email.Subject : "Fwd: " + email.Subject;
                await CreateComposeTabAsync("", "", "", subject, forwardedBody, kind: ComposeKind.Forward, originalPath: email.BodyLocalPath);
            }
        }

        private async void StarButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is EmailMessage email)
                await ViewModel.SetMessagesStarredAsync(new List<EmailMessage> { email }, !email.IsStarred);
        }

        /// <summary>
        /// 创建撰写邮件标签页。编辑器只负责界面；组信、草稿与发件箱逻辑都在 Core。
        /// </summary>
        private async System.Threading.Tasks.Task CreateComposeTabAsync(
            string? to = null,
            string? cc = null,
            string? bcc = null,
            string? subject = null,
            string? body = null,
            string? draftId = null,
            ComposeKind kind = ComposeKind.New,
            string? originalPath = null,
            IReadOnlyList<ComposeAttachment>? initialAttachments = null,
            MimeKit.MimeMessage? originalMessage = null,
            string? replaceDraftMailbox = null,
            uint? replaceDraftUid = null,
            string? accountId = null)
        {
            var account = accountId == null ? ViewModel.SelectedAccount : ViewModel.Accounts.FirstOrDefault(a => a.Id == accountId);
            if (account == null) return;
            draftId ??= "draft_" + Guid.NewGuid().ToString("N");
            foreach (var existing in EmailTabView.TabItems.OfType<TabViewItem>())
            {
                if (ComposeState(existing)?.DraftId == draftId)
                {
                    EmailTabView.SelectedItem = existing;
                    return;
                }
            }
            var state = new ComposeTabState
            {
                DraftId = draftId,
                AccountId = account.Id,
                Kind = kind,
                OriginalPath = originalPath,
                OriginalMessage = originalMessage,
                ReplaceDraftMailbox = replaceDraftMailbox,
                ReplaceDraftUid = replaceDraftUid,
            };

            var webView = new WebView2
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            var tabContent = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                RowDefinitions =
                {
                    new RowDefinition { Height = GridLength.Auto },
                    new RowDefinition { Height = new GridLength(1, GridUnitType.Star) },
                }
            };
            Grid.SetRow(webView, 1);
            tabContent.Children.Add(webView);
            await AddComposePluginBarAsync(webView, tabContent);
            var tabItem = new TabViewItem
            {
                Header = string.IsNullOrEmpty(subject) ? "新邮件" : TruncateString(subject, 30),
                Content = tabContent,
                Tag = state,
                IconSource = new SymbolIconSource { Symbol = Symbol.Edit }
            };
            EmailTabView.TabItems.Add(tabItem);
            EmailTabView.SelectedItem = tabItem;
            PlaceholderText.Visibility = Visibility.Collapsed;
            EmailTabView.Visibility = Visibility.Visible;
            EmailTabView.UpdateLayout();

            try
            {
                await webView.EnsureCoreWebView2Async();
                webView.WebMessageReceived += async (s, e) =>
                {
                    await HandleWebViewMessage(e.WebMessageAsJson, tabItem, webView);
                };
                var htmlPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "ComposeTab.html");
                if (!System.IO.File.Exists(htmlPath))
                {
                    ViewModel.StatusMessage = "写信编辑器文件不存在。";
                    return;
                }
                webView.Source = new Uri(htmlPath);
                webView.NavigationCompleted += async (s, args) =>
                {
                    if (!args.IsSuccess) return;
                    await System.Threading.Tasks.Task.Delay(300);
                    var suggestions = await new Data.DatabaseContext().CreateEmailStore().GetAddressSuggestionsAsync(account.Id);
                    var attachmentArray = new System.Text.Json.Nodes.JsonArray();
                    if (initialAttachments != null)
                    {
                        foreach (var attachment in initialAttachments)
                        {
                            attachmentArray.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                            {
                                ["name"] = attachment.FileName,
                                ["type"] = attachment.ContentType,
                                ["size"] = attachment.Content.LongLength,
                                ["data"] = Convert.ToBase64String(attachment.Content),
                            });
                        }
                    }
                    var suggestionArray = new System.Text.Json.Nodes.JsonArray();
                    foreach (var suggestion in suggestions) suggestionArray.Add((System.Text.Json.Nodes.JsonNode)System.Text.Json.Nodes.JsonValue.Create(suggestion)!);
                    var initData = new System.Text.Json.Nodes.JsonObject
                    {
                        ["type"] = "init",
                        ["data"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["draftId"] = draftId,
                            ["to"] = to ?? "",
                            ["cc"] = cc ?? "",
                            ["bcc"] = bcc ?? "",
                            ["subject"] = subject ?? "",
                            ["body"] = body ?? "",
                            ["attachments"] = attachmentArray,
                            ["addressSuggestions"] = suggestionArray,
                        }
                    };
                    webView.CoreWebView2.PostWebMessageAsJson(initData.ToJsonString());
                };
            }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = $"写信编辑器初始化失败：{ex.Message}";
            }
        }

        private static ComposeTabState? ComposeState(TabViewItem tabItem) => tabItem.Tag as ComposeTabState;

        /// <summary>
        /// 处理来自 WebView2 的消息。发送先入本地发件箱；后台联网失败不会丢掉邮件。
        /// </summary>
        private async System.Threading.Tasks.Task HandleWebViewMessage(string jsonMessage, TabViewItem tabItem, WebView2 webView)
        {
            try
            {
                var message = System.Text.Json.JsonDocument.Parse(jsonMessage);
                var type = message.RootElement.GetProperty("type").GetString();
                var state = ComposeState(tabItem);
                if (state == null) return;

                if (type == "send")
                {
                    var data = message.RootElement.GetProperty("data");
                    try
                    {
                        var (account, mimeMessage) = await BuildMimeMessageAsync(state, data, requireRecipient: true, includeSignature: true);
                        await ViewModel.EnqueueOutgoingAsync(account, mimeMessage);
                        await DeleteComposeDraftAsync(state);
                        await SendResultToWebView(webView, true, "");
                        CloseComposeTab(tabItem);
                    }
                    catch (Exception ex)
                    {
                        await SendResultToWebView(webView, false, ex.Message);
                    }
                }
                else if (type == "cancel")
                {
                    await DeleteComposeDraftAsync(state);
                    CloseComposeTab(tabItem);
                }
                else if (type == "autosave")
                {
                    var data = message.RootElement.GetProperty("data");
                    await SaveServerDraftAsync(state, data);
                }
            }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = $"写信操作失败：{ex.Message}";
                DiagnosticLog.Write("compose", $"webview message failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void CloseComposeTab(TabViewItem tabItem)
        {
            EmailTabView.TabItems.Remove(tabItem);
            if (EmailTabView.TabItems.Count == 0)
            {
                EmailTabView.Visibility = Visibility.Collapsed;
                PlaceholderText.Visibility = Visibility.Visible;
            }
        }

        private AccountProfile? AccountFor(ComposeTabState state) =>
            ViewModel.Accounts.FirstOrDefault(a => a.Id == state.AccountId) ?? ViewModel.SelectedAccount;

        private async System.Threading.Tasks.Task<(AccountProfile Account, MimeKit.MimeMessage Message)> BuildMimeMessageAsync(
            ComposeTabState state,
            System.Text.Json.JsonElement data,
            bool requireRecipient,
            bool includeSignature)
        {
            var account = AccountFor(state) ?? throw new InvalidOperationException("找不到写信账号。");
            MimeKit.MimeMessage? original = state.OriginalMessage;
            if (original == null && !string.IsNullOrEmpty(state.OriginalPath) && System.IO.File.Exists(state.OriginalPath))
                original = await MimeKit.MimeMessage.LoadAsync(state.OriginalPath);

            var message = MailComposer.Build(new ComposeRequest(
                account.Email,
                account.DisplayName,
                includeSignature ? account.Signature : null,
                JsonString(data, "to"),
                JsonString(data, "cc"),
                JsonString(data, "bcc"),
                JsonString(data, "subject"),
                JsonString(data, "body"),
                ReadAttachments(data),
                original,
                state.Kind,
                requireRecipient));
            return (account, message);
        }

        private static string JsonString(System.Text.Json.JsonElement data, string name) =>
            data.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() ?? "" : "";

        private static IReadOnlyList<ComposeAttachment> ReadAttachments(System.Text.Json.JsonElement data)
        {
            if (!data.TryGetProperty("attachments", out var array) || array.ValueKind != System.Text.Json.JsonValueKind.Array)
                return Array.Empty<ComposeAttachment>();
            var result = new List<ComposeAttachment>();
            foreach (var item in array.EnumerateArray())
            {
                var name = JsonString(item, "name");
                var type = JsonString(item, "type");
                var base64 = JsonString(item, "data");
                if (name.Length == 0 || base64.Length == 0) continue;
                result.Add(new ComposeAttachment(name, type.Length == 0 ? "application/octet-stream" : type, Convert.FromBase64String(base64)));
            }
            return result;
        }

        private static bool HtmlHasNoVisibleText(string html)
        {
            return string.IsNullOrWhiteSpace(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", ""));
        }

        /// <summary>草稿先写本机 .eml，再 APPEND 到服务器 Drafts；旧服务器草稿被替换，不是只保留最近一份本机文件。</summary>
        private async System.Threading.Tasks.Task SaveServerDraftAsync(ComposeTabState state, System.Text.Json.JsonElement data)
        {
            if (!await state.SaveLock.WaitAsync(0)) return;
            try
            {
                if (JsonString(data, "to").Length == 0 && JsonString(data, "cc").Length == 0 && JsonString(data, "bcc").Length == 0
                    && JsonString(data, "subject").Length == 0 && HtmlHasNoVisibleText(JsonString(data, "body")) && ReadAttachments(data).Count == 0)
                    return;
                var (account, mimeMessage) = await BuildMimeMessageAsync(state, data, requireRecipient: false, includeSignature: false);
                var service = new ServerDraftService(new ComposeDraftStore(new Data.DatabaseContext().ConnectionString), Data.AppPaths.Root);
                await service.SaveAsync(state.DraftId, account.Id, mimeMessage,
                    ct => Services.ImapService.OpenSessionAsync(account, ct),
                    System.Threading.CancellationToken.None,
                    state.ReplaceDraftMailbox,
                    state.ReplaceDraftUid);
            }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = $"草稿同步失败（本机内容仍在）：{ex.Message}";
                DiagnosticLog.Write("compose", $"draft sync failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                state.SaveLock.Release();
            }
        }

        /// <summary>发送入队或用户明确取消后删除本地草稿映射；若服务器草稿 UID 已知，也永久删除服务器草稿。</summary>
        private async System.Threading.Tasks.Task DeleteComposeDraftAsync(ComposeTabState state)
        {
            var account = AccountFor(state);
            var db = new Data.DatabaseContext();
            var store = new ComposeDraftStore(db.ConnectionString);
            var service = new ServerDraftService(store, Data.AppPaths.Root);
            var record = await store.GetAsync(state.DraftId);
            var mailbox = record?.ServerMailbox ?? state.ReplaceDraftMailbox;
            var uid = record?.ServerUid ?? state.ReplaceDraftUid;
            await service.DeleteLocalAsync(state.DraftId);
            if (account == null || mailbox == null || uid == null) return;
            try
            {
                await using var session = await Services.ImapService.OpenSessionAsync(account);
                await session.PermanentlyDeleteMessagesAsync(mailbox, new[] { uid.Value }, System.Threading.CancellationToken.None);
            }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = $"删除服务器草稿失败：{ex.Message}";
                DiagnosticLog.Write("compose", $"delete server draft failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// 向 WebView2 发送发送结果
        /// </summary>
        private System.Threading.Tasks.Task SendResultToWebView(WebView2 webView, bool success, string error)
        {
            // Native AOT 安全：不使用反射序列化匿名类型
            var resultData = new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "sendResult",
                ["data"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["success"] = success,
                    ["error"] = error
                }
            };

            var json = resultData.ToJsonString();
            webView.CoreWebView2.PostWebMessageAsJson(json);
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }
}
