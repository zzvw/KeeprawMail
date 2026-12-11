using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Linq;

namespace KeeprawMail.Views
{
    public sealed partial class SettingsPage : Page, ITitleBarContent
    {
        private bool _loadingConversationSetting;
        private bool _loadingGeneralSettings;
        private bool _loadingMcpSettings;

        private static readonly (string Capability, string Title, string Description)[] McpCapabilities =
        {
            (KeeprawMail.Core.ExternalAccess.ExternalCapabilities.MailListRead, "读邮件列表", "可以读取授权账号的邮件主题、收发件人、时间、已读 / 星标 / 附件标记，不含摘要和正文。"),
            (KeeprawMail.Core.ExternalAccess.ExternalCapabilities.MailSearch, "搜索邮件", "可以使用本地全文索引搜索邮件。注意：搜索结果能间接探测正文内容。"),
            (KeeprawMail.Core.ExternalAccess.ExternalCapabilities.MailBodyRead, "读邮件正文", "可以读取已经完整下载到本机的正文和附件名。MCP 不会因为读取而悄悄联网下载缺失正文。"),
            (KeeprawMail.Core.ExternalAccess.ExternalCapabilities.MailDraftCreate, "创建草稿", "可以连接邮箱服务器，在 Drafts 文件夹创建草稿；不会直接发送。"),
        };

        public SettingsPage()
        {
            this.InitializeComponent();
            CategoryList.SelectedIndex = 0;
            ShowAboutLogo();
            ActualThemeChanged += (_, _) => ShowAboutLogo();
        }

        private void ShowAboutLogo() =>
            AboutLogo.Source = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri(
                ActualTheme == ElementTheme.Dark
                    ? "ms-appx:///Assets/Keepraw/keepraw-lockup-dark.svg"
                    : "ms-appx:///Assets/Keepraw/keepraw-lockup-light.svg"));

        /// <summary>窗口最上面可拖动的那一条里，只有“← 设置”要点。</summary>
        public IEnumerable<Windows.Foundation.Rect> TitleBarClickableRects()
        {
            yield return BackButton.TransformToVisual(null)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, BackButton.ActualWidth, BackButton.ActualHeight));
        }

        private void BackButton_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(MailPage));

        private void AddAccount_Click(object sender, RoutedEventArgs e)
        {
            if (App.MainWindowInstance is MainWindow window) window.ShowAddAccount();
        }

        /// <summary>左侧选一个分类，右侧只显示这个分类的设置。</summary>
        private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var tag = (CategoryList.SelectedItem as ListViewItem)?.Tag as string;
            GeneralSection.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
            AccountsSection.Visibility = tag == "Accounts" ? Visibility.Visible : Visibility.Collapsed;
            ProxySection.Visibility = tag == "Proxy" ? Visibility.Visible : Visibility.Collapsed;
            PluginsSection.Visibility = tag == "Plugins" ? Visibility.Visible : Visibility.Collapsed;
            DataSection.Visibility = tag == "Data" ? Visibility.Visible : Visibility.Collapsed;
            AboutSection.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 页面导航进入时加载当前设置
        /// </summary>
        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            try
            {
                // 确保控件已初始化
                if (DarkModeToggle == null || ProxyTypeComboBox == null || 
                    ProxyHostTextBox == null || ProxyPortNumberBox == null ||
                    ProxyUsernameTextBox == null || ProxyPasswordBox == null)
                {
                    System.Diagnostics.Debug.WriteLine("⚠️ 设置页面控件未初始化，跳过加载");
                    return;
                }

                // 加载主题设置
                var theme = await App.SettingsService.GetThemeAsync();
                DarkModeToggle.IsOn = (theme == ElementTheme.Dark);

                _loadingConversationSetting = true;
                _loadingGeneralSettings = true;
                try
                {
                    ConversationGroupingToggle.IsOn = await App.SettingsService.GetConversationGroupingEnabledAsync();
                    NotificationsToggle.IsOn = await App.SettingsService.GetNotificationsEnabledAsync();
                    CloseToTrayToggle.IsOn = await App.SettingsService.GetCloseToTrayAsync();
                    StartupToggle.IsOn = Services.StartupRegistration.IsEnabled();
                    // 分类栏和邮件页的导航栏一样宽
                    CategoryColumn.Width = new GridLength((await App.SettingsService.GetPaneLayoutAsync()).NavWidth);
                    // 收信间隔：常用的几档；以前存过别的分钟数就把它也列出来
                    var pollMinutes = await App.SettingsService.GetAutoReceivePollMinutesAsync();
                    PollMinutesComboBox.Items.Clear();
                    foreach (var minutes in PollMinuteChoices.Append(pollMinutes).Distinct().Order())
                        PollMinutesComboBox.Items.Add(new ComboBoxItem { Content = $"{minutes} 分钟", Tag = minutes });
                    PollMinutesComboBox.SelectedItem = PollMinutesComboBox.Items.Cast<ComboBoxItem>().First(x => (int)x.Tag == pollMinutes);
                    McpToggle.IsOn = await App.SettingsService.GetMcpEnabledAsync();
                    NotificationErrorText.Text = App.NotificationRegistrationError ?? "";
                    NotificationErrorText.Visibility = string.IsNullOrEmpty(App.NotificationRegistrationError) ? Visibility.Collapsed : Visibility.Visible;
                }
                finally
                {
                    _loadingConversationSetting = false;
                    _loadingGeneralSettings = false;
                }

                // 加载账号列表和 MCP profiles
                await LoadAccountsAsync();
                await LoadMcpProfilesAsync();
                await LoadPluginsAsync();

                // 加载全局代理设置
                var proxy = await App.SettingsService.GetGlobalProxyAsync();
                
                // 设置代理类型
                foreach (ComboBoxItem item in ProxyTypeComboBox.Items)
                {
                    if (item.Tag?.ToString() == proxy.Type)
                    {
                        ProxyTypeComboBox.SelectedItem = item;
                        break;
                    }
                }

                // 设置代理主机、端口和认证（认证只来自安全凭据存储）
                ProxyHostTextBox.Text = proxy.Host;
                ProxyPortNumberBox.Value = proxy.Port > 0 ? proxy.Port : 7890;
                var proxyAuth = await Services.AppServices.ProxyCredentials.GetGlobalAsync();
                ProxyUsernameTextBox.Text = proxyAuth?.Username ?? "";
                ProxyPasswordBox.Password = proxyAuth?.Password ?? "";
                DataDirectoryText.Text = "当前数据目录：" + Data.AppPaths.Root + (Data.AppPaths.Location.IsPortable ? "（便携模式）" : "");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"加载设置失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 加载账号列表
        /// </summary>
        private async System.Threading.Tasks.Task LoadAccountsAsync()
        {
            try
            {
                // 检查控件是否初始化
                if (AccountsListView == null)
                {
                    System.Diagnostics.Debug.WriteLine("⚠️ AccountsListView 未初始化，跳过加载账号");
                    return;
                }

                var dbContext = new Data.DatabaseContext();
                var accounts = await dbContext.GetAccountsAsync();
                
                System.Diagnostics.Debug.WriteLine($"==> 加载了 {accounts.Count} 个账号");
                
                // 手动添加到 ListView（Native AOT 兼容）
                AccountsListView.Items.Clear();
                AccountsEmptyState.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                AccountsListView.Visibility = accounts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                AccountsCountText.Text = accounts.Count == 0 ? "还没有添加邮箱。" : $"已添加 {accounts.Count} 个邮箱。";
                foreach (var account in accounts)
                {
                    AccountsListView.Items.Add(account);
                    System.Diagnostics.Debug.WriteLine($"  - {account.Email} (Proxy: {account.ProxyType})");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"❌ 加载账号列表失败: {ex.Message}");
                System.Diagnostics.Debug.WriteLine($"   堆栈: {ex.StackTrace}");
            }
        }

        /// <summary>
        /// Dark Mode 开关切换事件
        /// </summary>
        private async void DarkModeToggle_Toggled(object sender, RoutedEventArgs e)
        {
            try
            {
                // 确定新主题
                var newTheme = DarkModeToggle.IsOn ? ElementTheme.Dark : ElementTheme.Light;

                // 保存到数据库
                await App.SettingsService.SaveThemeAsync(newTheme);

                // 应用到整个应用的根元素
                // 获取主窗口的根 Grid
                if (this.XamlRoot != null && this.XamlRoot.Content is FrameworkElement rootElement)
                {
                    rootElement.RequestedTheme = newTheme;
                    System.Diagnostics.Debug.WriteLine($"主题已切换为: {newTheme}");
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("⚠️ 无法获取根元素以应用主题");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"主题切换失败: {ex.Message}");
                await ShowErrorDialog("主题切换失败", ex.Message);
            }
        }

        private async void NotificationsToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_loadingGeneralSettings) return;
            try
            {
                await App.SettingsService.SaveNotificationsEnabledAsync(NotificationsToggle.IsOn);
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("通知设置保存失败", ex.Message);
            }
        }

        private async void CloseToTrayToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_loadingGeneralSettings) return;
            try
            {
                await App.SettingsService.SaveCloseToTrayAsync(CloseToTrayToggle.IsOn);
                if (App.MainWindowInstance is MainWindow window) window.SetCloseToTray(CloseToTrayToggle.IsOn);
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("托盘设置保存失败", ex.Message);
            }
        }

        private async void StartupToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_loadingGeneralSettings) return;
            try
            {
                Services.StartupRegistration.SetEnabled(StartupToggle.IsOn);
            }
            catch (Exception ex)
            {
                _loadingGeneralSettings = true;
                try { StartupToggle.IsOn = Services.StartupRegistration.IsEnabled(); }
                finally { _loadingGeneralSettings = false; }
                await ShowErrorDialog("开机自启设置失败", ex.Message);
            }
        }

        private static readonly int[] PollMinuteChoices = { 1, 2, 5, 10, 15, 30, 60 };

        /// <summary>收信间隔：选了就保存，并让自动收信按新的间隔重新开始。</summary>
        private async void PollMinutesComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingGeneralSettings || PollMinutesComboBox.SelectedItem is not ComboBoxItem { Tag: int minutes }) return;
            try
            {
                await App.SettingsService.SaveAutoReceivePollMinutesAsync(minutes);
                await App.MainViewModel.RestartAutoReceiveAsync();
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("收信间隔保存失败", ex.Message);
            }
        }

        /// <summary>会话归并开关：保存后立刻重算当前列表，不需要重启。</summary>
        private async void ConversationGroupingToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_loadingConversationSetting) return;
            try
            {
                var enabled = ConversationGroupingToggle.IsOn;
                await App.SettingsService.SaveConversationGroupingEnabledAsync(enabled);
                App.MainViewModel.SetConversationGroupingEnabled(enabled);
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("会话设置保存失败", ex.Message);
            }
        }

        private async void McpToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_loadingGeneralSettings || _loadingMcpSettings) return;
            var enabled = McpToggle.IsOn;
            try
            {
                await App.SettingsService.SaveMcpEnabledAsync(enabled);
                await Services.McpHostService.ReloadAsync();
            }
            catch (Exception ex)
            {
                _loadingMcpSettings = true;
                try { McpToggle.IsOn = !enabled; }
                finally { _loadingMcpSettings = false; }
                await ShowErrorDialog("MCP 设置保存失败", ex.Message);
            }
        }

        private async void CreateMcpProfile_Click(object sender, RoutedEventArgs e)
        {
            var nameBox = new TextBox { PlaceholderText = "例如 claude-desktop 或 cursor" };
            var dialog = new ContentDialog
            {
                Title = "新建 MCP profile",
                Content = nameBox,
                PrimaryButtonText = "创建",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.Content.XamlRoot,
                RequestedTheme = ActualTheme,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var name = nameBox.Text.Trim();
            if (name.Length == 0)
            {
                await ShowErrorDialog("验证失败", "profile 名称不能为空。");
                return;
            }
            try
            {
                var db = new Data.DatabaseContext();
                var store = new KeeprawMail.Core.ExternalAccess.ExternalPermissionStore(db.ConnectionString);
                await store.CreatePrincipalAsync(KeeprawMail.Core.ExternalAccess.ExternalPrincipalTypes.Mcp, name);
                await LoadMcpProfilesAsync();
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("创建 MCP profile 失败", ex.Message);
            }
        }

        private async System.Threading.Tasks.Task LoadMcpProfilesAsync()
        {
            if (McpProfilesPanel == null) return;
            _loadingMcpSettings = true;
            try
            {
                McpProfilesPanel.Children.Clear();
                var db = new Data.DatabaseContext();
                var store = new KeeprawMail.Core.ExternalAccess.ExternalPermissionStore(db.ConnectionString);
                var profiles = await store.GetPrincipalsAsync(KeeprawMail.Core.ExternalAccess.ExternalPrincipalTypes.Mcp);
                var accounts = await db.GetAccountsAsync();

                if (profiles.Count == 0)
                {
                    McpProfilesPanel.Children.Add(new TextBlock
                    {
                        Text = "还没有 MCP profile。新建后把连接命令复制到 Claude Desktop、Cursor 等外部客户端；profile 默认停用且没有任何授权。",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["KrTextSecondaryBrush"],
                    });
                    return;
                }

                foreach (var profile in profiles)
                {
                    var grants = await store.GetGrantsAsync(profile.Type, profile.Id);
                    var content = new StackPanel { Spacing = 12 };

                    var enabledToggle = new ToggleSwitch
                    {
                        Header = "启用这个 profile",
                        IsOn = profile.Enabled,
                        OffContent = "停用",
                        OnContent = "启用",
                    };
                    enabledToggle.Toggled += async (_, _) =>
                    {
                        if (_loadingMcpSettings) return;
                        try
                        {
                            await store.SetEnabledAsync(profile.Type, profile.Id, enabledToggle.IsOn);
                            await Services.McpHostService.ReloadAsync();
                            await LoadMcpProfilesAsync();
                        }
                        catch (Exception ex)
                        {
                            await ShowErrorDialog("profile 状态保存失败", ex.Message);
                            await LoadMcpProfilesAsync();
                        }
                    };
                    content.Children.Add(enabledToggle);

                    var command = Services.McpHostService.BridgeCommandFor(profile.Id);
                    content.Children.Add(new TextBlock { Text = "连接命令（复制到外部 AI 客户端的 MCP 配置）：", TextWrapping = TextWrapping.Wrap });
                    var commandBox = new TextBox { Text = command, IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
                    content.Children.Add(commandBox);
                    var copyButton = new Button { Content = "复制连接命令" };
                    copyButton.Click += (_, _) =>
                    {
                        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        package.SetText(command);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    };
                    content.Children.Add(copyButton);
                    content.Children.Add(new TextBlock
                    {
                        Text = "命名管道：" + Services.McpHostService.PipeNameFor(profile.Id) + "（只允许当前 Windows 用户连接，不监听 TCP/HTTP 端口）",
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = (double)Microsoft.UI.Xaml.Application.Current.Resources["KrCaptionFontSize"],
                    });

                    foreach (var capability in McpCapabilities)
                    {
                        content.Children.Add(BuildCapabilityEditor(store, profile.Id, capability, grants, accounts));
                    }

                    var deleteButton = new Button { Content = "删除 profile" };
                    deleteButton.Click += async (_, _) =>
                    {
                        var confirm = new ContentDialog
                        {
                            Title = "删除 MCP profile",
                            Content = "会删除这个 profile 的全部授权，并断开它正在使用的 MCP 连接。外部客户端里的配置也要手动删除。",
                            PrimaryButtonText = "删除",
                            CloseButtonText = "取消",
                            DefaultButton = ContentDialogButton.Close,
                            XamlRoot = this.Content.XamlRoot,
                            RequestedTheme = ActualTheme,
                        };
                        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                        try
                        {
                            await store.DeletePrincipalAsync(profile.Type, profile.Id);
                            await Services.McpHostService.ReloadAsync();
                            await LoadMcpProfilesAsync();
                        }
                        catch (Exception ex)
                        {
                            await ShowErrorDialog("删除 MCP profile 失败", ex.Message);
                        }
                    };
                    content.Children.Add(deleteButton);

                    McpProfilesPanel.Children.Add(new Expander
                    {
                        Header = profile.DisplayName + (profile.Enabled ? "（已启用）" : "（已停用，无任何权限）"),
                        Content = content,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                    });
                }
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("加载 MCP 设置失败", ex.Message);
            }
            finally
            {
                _loadingMcpSettings = false;
            }
        }

        private UIElement BuildCapabilityEditor(
            KeeprawMail.Core.ExternalAccess.ExternalPermissionStore store,
            string profileId,
            (string Capability, string Title, string Description) capability,
            System.Collections.Generic.List<KeeprawMail.Core.ExternalAccess.ExternalPermissionGrant> grants,
            System.Collections.Generic.List<Models.AccountProfile> accounts)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = capability.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = capability.Description, TextWrapping = TextWrapping.Wrap, FontSize = (double)Microsoft.UI.Xaml.Application.Current.Resources["KrCaptionFontSize"] });

            var wildcard = new ToggleSwitch
            {
                Header = "允许全部账号",
                IsOn = grants.Any(g => g.Capability == capability.Capability && g.AccountId == null),
            };
            wildcard.Toggled += async (_, _) =>
            {
                if (_loadingMcpSettings) return;
                try
                {
                    await store.SetGrantAsync(KeeprawMail.Core.ExternalAccess.ExternalPrincipalTypes.Mcp, profileId, capability.Capability, null, wildcard.IsOn);
                }
                catch (Exception ex)
                {
                    await ShowErrorDialog("授权保存失败", ex.Message);
                    await LoadMcpProfilesAsync();
                }
            };
            panel.Children.Add(wildcard);

            foreach (var account in accounts)
            {
                var accountToggle = new ToggleSwitch
                {
                    Header = account.Email,
                    IsOn = grants.Any(g => g.Capability == capability.Capability && g.AccountId == account.Id),
                };
                accountToggle.Toggled += async (_, _) =>
                {
                    if (_loadingMcpSettings) return;
                    try
                    {
                        await store.SetGrantAsync(KeeprawMail.Core.ExternalAccess.ExternalPrincipalTypes.Mcp, profileId, capability.Capability, account.Id, accountToggle.IsOn);
                    }
                    catch (Exception ex)
                    {
                        await ShowErrorDialog("授权保存失败", ex.Message);
                        await LoadMcpProfilesAsync();
                    }
                };
                panel.Children.Add(accountToggle);
            }
            return panel;
        }

        /// <summary>
        /// 代理类型选择变更事件
        /// </summary>
        private void ProxyType_Changed(object sender, SelectionChangedEventArgs e)
        {
            // 确保控件已初始化
            if (ProxyHostTextBox == null || ProxyPortNumberBox == null || ProxyUsernameTextBox == null || ProxyPasswordBox == null)
            {
                return;
            }

            // 如果选择 NONE，禁用主机和端口输入
            if (ProxyTypeComboBox.SelectedItem is ComboBoxItem item)
            {
                var isProxyEnabled = item.Tag?.ToString() != "NONE";
                ProxyHostTextBox.IsEnabled = isProxyEnabled;
                ProxyPortNumberBox.IsEnabled = isProxyEnabled;
                ProxyUsernameTextBox.IsEnabled = isProxyEnabled;
                ProxyPasswordBox.IsEnabled = isProxyEnabled;
            }
        }

        /// <summary>
        /// 保存代理设置按钮点击事件
        /// </summary>
        private async void SaveProxy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 获取选中的代理类型
                var selectedItem = ProxyTypeComboBox.SelectedItem as ComboBoxItem;
                var proxyType = selectedItem?.Tag?.ToString() ?? "NONE";

                // 验证输入
                if (proxyType != "NONE")
                {
                    if (string.IsNullOrWhiteSpace(ProxyHostTextBox.Text))
                    {
                        await ShowErrorDialog("验证失败", "代理主机不能为空");
                        return;
                    }

                    if (ProxyPortNumberBox.Value < 1 || ProxyPortNumberBox.Value > 65535)
                    {
                        await ShowErrorDialog("验证失败", "代理端口必须在 1-65535 之间");
                        return;
                    }
                }

                // 创建代理配置对象
                var proxyConfig = new Services.ProxyConfig
                {
                    Type = proxyType,
                    Host = ProxyHostTextBox.Text.Trim(),
                    Port = (int)ProxyPortNumberBox.Value
                };

                if ((proxyType == "HTTP" || proxyType == "SOCKS5") && ProxyPasswordBox.Password.Length > 0 && ProxyUsernameTextBox.Text.Trim().Length == 0)
                {
                    await ShowErrorDialog("验证失败", "填写代理密码时必须同时填写代理用户名");
                    return;
                }

                // 保存到数据库；代理用户名 / 密码进入安全凭据存储，不写 SQLite
                await App.SettingsService.SaveGlobalProxyAsync(proxyConfig);
                await Services.AppServices.ProxyCredentials.SaveGlobalAsync(
                    new KeeprawMail.Core.Networking.ProxyCredentials(ProxyUsernameTextBox.Text.Trim(), ProxyPasswordBox.Password));
                await App.MainViewModel.RestartAutoReceiveAsync();

                // 显示成功提示
                await ShowSuccessDialog("保存成功", "全局代理设置已保存，所有选择“Use Global Settings”的账号会立即使用此配置");

                System.Diagnostics.Debug.WriteLine($"全局代理已保存: {proxyType} {proxyConfig.Host}:{proxyConfig.Port}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"保存代理设置失败: {ex.Message}");
                await ShowErrorDialog("保存失败", ex.Message);
            }
        }

        /// <summary>
        /// 显示错误对话框
        /// </summary>
        private async System.Threading.Tasks.Task ShowErrorDialog(string title, string message)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "确定",
                XamlRoot = this.Content.XamlRoot,
                RequestedTheme = ActualTheme,
            };
            await dialog.ShowAsync();
        }

        /// <summary>
        /// 显示成功对话框
        /// </summary>
        private async System.Threading.Tasks.Task ShowSuccessDialog(string title, string message)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "确定",
                XamlRoot = this.Content.XamlRoot,
                RequestedTheme = ActualTheme,
            };
            await dialog.ShowAsync();
        }

        /// <summary>编辑某账号的完整下载策略（默认下载全部；保存后重启动该账号下载，已完成 .eml 不重复下载）。</summary>
        private async void EditDownloadPolicy_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string accountId) return;
            try
            {
                var dbContext = new Data.DatabaseContext();
                var account = (await dbContext.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId);
                if (account == null)
                {
                    await ShowErrorDialog("账号不存在", "这个账号可能已被删除。");
                    return;
                }
                var policy = await dbContext.GetDownloadPolicyAsync(accountId);

                var scope = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                scope.Items.Add(new ComboBoxItem { Content = "下载全部邮件", Tag = "all" });
                scope.Items.Add(new ComboBoxItem { Content = "只下载最近 N 天", Tag = "recent" });
                scope.SelectedIndex = policy.Scope == KeeprawMail.Core.Sync.FullDownloadScope.RecentDays ? 1 : 0;

                var days = new NumberBox
                {
                    Header = "最近天数",
                    Minimum = 1,
                    Maximum = 3650,
                    Value = policy.RecentDays,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                };
                var maxMb = new NumberBox
                {
                    Header = "单封超过 N MB 先只下邮件头（0 表示不限制）",
                    Minimum = 0,
                    Maximum = 102400,
                    Value = policy.MaxMessageBytes / 1024.0 / 1024.0,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
                };
                var panel = new StackPanel { Spacing = 12, MinWidth = 360 };
                panel.Children.Add(new TextBlock
                {
                    Text = "完整下载会把原始邮件保存成本地 .eml；超过大小限制的邮件先只保留邮件头，打开时会优先下载该封完整邮件。",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["KrTextSecondaryBrush"],
                });
                panel.Children.Add(scope);
                panel.Children.Add(days);
                panel.Children.Add(maxMb);
                var includeGmailAllMail = new CheckBox
                {
                    Content = "同步 Gmail 的 [Gmail]/All Mail（同一邮件可能多占一份本地空间）",
                    IsChecked = await App.SettingsService.GetIncludeGmailAllMailAsync(accountId),
                };
                panel.Children.Add(includeGmailAllMail);

                var dialog = new ContentDialog
                {
                    Title = $"下载设置：{account.Email}",
                    Content = panel,
                    PrimaryButtonText = "保存",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

                var selectedScope = scope.SelectedItem is ComboBoxItem item && item.Tag?.ToString() == "recent"
                    ? KeeprawMail.Core.Sync.FullDownloadScope.RecentDays
                    : KeeprawMail.Core.Sync.FullDownloadScope.All;
                var recentDays = double.IsNaN(days.Value) ? 30 : Math.Max(1, (int)days.Value);
                var maxBytes = double.IsNaN(maxMb.Value) || maxMb.Value <= 0 ? 0 : (long)maxMb.Value * 1024L * 1024L;
                await dbContext.SaveDownloadPolicyAsync(accountId, new KeeprawMail.Core.Sync.RawDownloadPolicy(selectedScope, recentDays, maxBytes));
                await App.SettingsService.SaveIncludeGmailAllMailAsync(accountId, includeGmailAllMail.IsChecked == true);
                App.MainViewModel.RestartFullDownload(accountId);
                await ShowSuccessDialog("保存成功", "此账号的下载设置已保存，后台完整下载会按新设置继续；Gmail All Mail 开关从下一次同步开始生效。");
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("保存下载设置失败", ex.Message);
            }
        }

        /// <summary>编辑发件人显示名和签名；只更新账号资料，不碰凭据。</summary>
        private async void EditIdentity_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string accountId) return;
            var dbContext = new Data.DatabaseContext();
            var account = (await dbContext.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId);
            if (account == null) return;

            var displayName = new TextBox { Header = "发件人显示名（可为空）", Text = account.DisplayName };
            var signature = new TextBox
            {
                Header = "签名（纯文本，发送时追加在正文末尾）",
                Text = account.Signature,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 100,
            };
            var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
            panel.Children.Add(displayName);
            panel.Children.Add(signature);
            var dialog = new ContentDialog
            {
                Title = $"写信资料：{account.Email}",
                Content = panel,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot,
                RequestedTheme = ActualTheme,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            account.DisplayName = displayName.Text.Trim();
            account.Signature = signature.Text;
            await dbContext.SaveAccountAsync(account);
            await LoadAccountsAsync();
            await ShowSuccessDialog("保存成功", "发件人显示名和签名已保存。");
        }

        /// <summary>
        /// 编辑账号代理按钮点击事件
        /// </summary>
        private async void EditAccountProxy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 获取账号 ID
                if (sender is Button button && button.Tag is string accountId)
                {
                    var dbContext = new Data.DatabaseContext();
                    var accounts = await dbContext.GetAccountsAsync();
                    var account = accounts.FirstOrDefault(a => a.Id == accountId);
                    
                    if (account == null)
                    {
                        await ShowErrorDialog("错误", "找不到该账号");
                        return;
                    }

                    // 创建编辑对话框
                    var dialog = new ContentDialog
                    {
                        Title = $"编辑代理设置 - {account.Email}",
                        PrimaryButtonText = "保存",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = this.Content.XamlRoot,
                        RequestedTheme = ActualTheme,
                    };

                    // 创建对话框内容
                    var panel = new StackPanel { Spacing = 12 };
                    
                    var proxyTypeCombo = new ComboBox  
                    {
                        Header = "代理类型",
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    proxyTypeCombo.Items.Add(new ComboBoxItem { Content = "跟随全局代理", Tag = "GLOBAL" });
                    proxyTypeCombo.Items.Add(new ComboBoxItem { Content = "不使用代理（直接连接）", Tag = "NONE" });
                    proxyTypeCombo.Items.Add(new ComboBoxItem { Content = "HTTP", Tag = "HTTP" });
                    proxyTypeCombo.Items.Add(new ComboBoxItem { Content = "SOCKS5", Tag = "SOCKS5" });
                    
                    // 设置当前值
                    foreach (ComboBoxItem item in proxyTypeCombo.Items)
                    {
                        if (item.Tag?.ToString() == account.ProxyType)
                        {
                            proxyTypeCombo.SelectedItem = item;
                            break;
                        }
                    }
                    
                    var proxyHostBox = new TextBox
                    {
                        Header = "代理地址",
                        PlaceholderText = "127.0.0.1",
                        Text = account.ProxyHost
                    };
                    
                    var proxyPortBox = new NumberBox
                    {
                        Header = "代理端口",
                        Value = account.ProxyPort > 0 ? account.ProxyPort : 7890,
                        Minimum = 1,
                        Maximum = 65535,
                        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
                    };
                    var existingProxyAuth = await Services.AppServices.ProxyCredentials.GetAccountAsync(account.Id);
                    var proxyUsernameBox = new TextBox
                    {
                        Header = "代理用户名（可空）",
                        Text = existingProxyAuth?.Username ?? ""
                    };
                    var proxyPasswordBox = new PasswordBox
                    {
                        Header = "代理密码（可空，保存在安全凭据存储）",
                        Password = existingProxyAuth?.Password ?? ""
                    };
                    
                    // 根据代理类型启用/禁用输入框
                    void UpdateInputState()
                    {
                        var tag = (proxyTypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                        var isEnabled = tag == "HTTP" || tag == "SOCKS5";
                        proxyHostBox.IsEnabled = isEnabled;
                        proxyPortBox.IsEnabled = isEnabled;
                        proxyUsernameBox.IsEnabled = isEnabled;
                        proxyPasswordBox.IsEnabled = isEnabled;
                    }
                    
                    proxyTypeCombo.SelectionChanged += (s, e) => UpdateInputState();
                    UpdateInputState();
                    
                    panel.Children.Add(proxyTypeCombo);
                    panel.Children.Add(proxyHostBox);
                    panel.Children.Add(proxyPortBox);
                    panel.Children.Add(proxyUsernameBox);
                    panel.Children.Add(proxyPasswordBox);
                    
                    dialog.Content = panel;

                    var result = await dialog.ShowAsync();
                    
                    if (result == ContentDialogResult.Primary)
                    {
                        var selectedItem = proxyTypeCombo.SelectedItem as ComboBoxItem;
                        var newProxyType = selectedItem?.Tag?.ToString() ?? "GLOBAL";
                        var newProxyHost = proxyHostBox.Text.Trim();
                        var newProxyPort = (int)proxyPortBox.Value;

                        // 验证输入（HTTP / SOCKS5 必须有合法主机和端口）
                        if (newProxyType == "HTTP" || newProxyType == "SOCKS5")
                        {
                            try
                            {
                                KeeprawMail.Core.Networking.AccountProxySettings
                                    .FromStored(newProxyType, newProxyHost, newProxyPort).Override!.Validate();
                            }
                            catch (KeeprawMail.Core.Networking.ProxyConfigurationException ex)
                            {
                                await ShowErrorDialog("验证失败", ex.Message);
                                return;
                            }
                        }
                        else
                        {
                            newProxyHost = string.Empty;
                            newProxyPort = 0;
                        }

                        if ((newProxyType == "HTTP" || newProxyType == "SOCKS5") && proxyPasswordBox.Password.Length > 0 && proxyUsernameBox.Text.Trim().Length == 0)
                        {
                            await ShowErrorDialog("验证失败", "填写代理密码时必须同时填写代理用户名");
                            return;
                        }

                        // 更新账号代理设置
                        account.ProxyType = newProxyType;
                        account.ProxyHost = newProxyHost;
                        account.ProxyPort = newProxyPort;
                        
                        // 保存到数据库；代理用户名 / 密码只进入安全凭据存储
                        await dbContext.SaveAccountAsync(account);
                        if (newProxyType == "HTTP" || newProxyType == "SOCKS5")
                            await Services.AppServices.ProxyCredentials.SaveAccountAsync(account.Id,
                                new KeeprawMail.Core.Networking.ProxyCredentials(proxyUsernameBox.Text.Trim(), proxyPasswordBox.Password));
                        else
                            await Services.AppServices.ProxyCredentials.DeleteAccountAsync(account.Id);
                        await App.MainViewModel.RestartAutoReceiveAccountAsync(account.Id, account.Email);
                        
                        // 重新加载账号列表
                        await LoadAccountsAsync();
                        
                        await ShowSuccessDialog("成功", "代理设置已更新");
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"编辑账号代理失败: {ex.Message}");
                await ShowErrorDialog("失败", ex.Message);
            }
        }
        /// <summary>
        /// 重新授权按钮点击事件：Refresh Token 失效时，不删除账号即可重新完成 OAuth 授权。
        /// 授权返回的邮箱必须与该账号一致，否则拒绝保存。
        /// </summary>
        private async void ReauthorizeAccount_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string accountId)
                return;

            button.IsEnabled = false;
            try
            {
                var dbContext = new Data.DatabaseContext();
                var account = (await dbContext.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId);
                if (account == null)
                {
                    await ShowErrorDialog("错误", "找不到该账号");
                    return;
                }

                await Services.AppServices.ReauthorizeOAuthAsync(account);
                await App.MainViewModel.RestartAutoReceiveAccountAsync(account.Id, account.Email);

                // 重新授权只证明新 Token 已获取并保存，不代表已经能收信：提示并让用户立即做一次受控同步
                var next = new ContentDialog
                {
                    Title = "授权已更新",
                    Content = $"{account.Email} 的新授权已保存（账号、代理设置和本地邮件均保留）。\n\n" +
                              "这一步还没有连接邮箱服务器。是否立即同步该账号，验证能否正常收信？",
                    PrimaryButtonText = "立即同步",
                    CloseButtonText = "稍后",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.Content.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await next.ShowAsync() == ContentDialogResult.Primary)
                {
                    var report = await App.MainViewModel.SyncSingleAccountAsync(account.Id);
                    if (report.Status == KeeprawMail.Core.Sync.AccountSyncStatus.Failed)
                        await ShowErrorDialog("同步失败", report.Describe());
                    else
                        await ShowSuccessDialog(report.Status == KeeprawMail.Core.Sync.AccountSyncStatus.Success ? "同步成功" : "部分成功", report.Describe());
                }
            }
            catch (KeeprawMail.Core.Auth.OAuthAccountMismatchException ex)
            {
                await ShowErrorDialog("账号不一致", ex.Message);
            }
            catch (KeeprawMail.Core.Auth.OAuthUserCancelledException ex)
            {
                await ShowErrorDialog("已取消", ex.Message);
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("重新授权失败", ex.Message);
            }
            finally
            {
                button.IsEnabled = true;
            }
        }

        /// <summary>
        /// 删除账号按钮点击事件
        /// </summary>
        private async void DeleteAccount_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button button && button.Tag is string accountId)
                {
                    // 确认对话框
                    var dialog = new ContentDialog
                    {
                        Title = "确认删除",
                        Content = "确定要删除此账号吗？此操作将删除该账号的所有本地邮件数据。",
                        PrimaryButtonText = "删除",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = this.Content.XamlRoot,
                        RequestedTheme = ActualTheme,
                    };

                    var result = await dialog.ShowAsync();
                    if (result == ContentDialogResult.Primary)
                    {
                        var dbContext = new Data.DatabaseContext();
                        // 事务内删除本地邮件与账号；失败会抛出并回滚，账号与凭据保持可用
                        var deletion = await dbContext.DeleteAccountAsync(accountId);

                        // 刷新设置页账号列表与主界面账号 / 邮件列表
                        await LoadAccountsAsync();
                        await App.MainViewModel.LoadLocalEmailsAsync();

                        if (deletion.FullyCleaned)
                            await ShowSuccessDialog("成功", $"账号已删除，同时删除了 {deletion.EmailsDeleted} 封本地邮件（服务器上的邮件不受影响）。");
                        else
                            await ShowErrorDialog("账号已删除，但清理未全部完成",
                                $"账号和 {deletion.EmailsDeleted} 封本地邮件已从数据库删除；" +
                                (deletion.CredentialsDeleted ? "" : "保存的凭据暂未删除；") +
                                $"{deletion.PendingCleanup.Count} 项本地清理未完成，下次启动会自动重试。");
                    }
                }
            }
            catch (Exception ex)
            {
                KeeprawMail.Core.Sync.DiagnosticLog.Write("account", $"delete failed: {ex.GetType().Name}: {ex.Message}");
                await ShowErrorDialog("删除失败", $"数据库操作已回滚，账号、本地邮件和凭据均保持可用。\n{ex.Message}");
            }
        }
    }
}
