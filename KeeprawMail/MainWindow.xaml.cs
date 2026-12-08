using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using KeeprawMail.ViewModels;
using System;

namespace KeeprawMail
{
    public sealed partial class MainWindow : Window
    {
        private readonly AppWindow _appWindow;
        private readonly Microsoft.UI.Input.InputNonClientPointerSource _nonClientInput;
        private Services.TrayIconService? _tray;
        private int _trayUnreadCount;
        private bool _closeToTray = App.InitialCloseToTray;
        private bool _forceClose;

        public MainViewModel ViewModel => App.MainViewModel;

        public MainWindow()
        {
            System.Diagnostics.Debug.WriteLine("==> MainWindow 构造函数开始");

            // 设置 WebView2 用户数据文件夹环境变量，避免权限问题；必须在创建任何 WebView2 控件之前设置
            var userDataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KeeprawMail_WebView2");
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", userDataFolder);
            System.Diagnostics.Debug.WriteLine($"==> 设置 WEBVIEW2_USER_DATA_FOLDER: {userDataFolder}");

            this.InitializeComponent();

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);
            _nonClientInput = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(windowId);

            // 内容延伸进标题栏；系统支持 Mica 时用 Mica 作窗口背景，不支持时用普通的纯色页面背景
            Title = "Keepraw Mail";
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
                SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
            RootGrid.ActualThemeChanged += (_, _) => { ApplyFallbackBackground(); ApplyCaptionButtonColors(); };
            AppTitleBar.Loaded += (_, _) => { ApplyFallbackBackground(); ApplyCaptionButtonColors(); UpdateTitleBarClickableRegions(); };
            AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarClickableRegions();
            TitleBarButtons.SizeChanged += (_, _) => UpdateTitleBarClickableRegions();
            SearchHost.SizeChanged += (_, _) => UpdateTitleBarClickableRegions();

            ContentFrame.Navigate(typeof(Views.MailPage));
            _appWindow.Closing += OnAppWindowClosing;
            Closed += OnWindowClosed;
            ViewModel.UnreadTotalChanged += OnUnreadTotalChanged;
        }

        public void SetCloseToTray(bool closeToTray) => _closeToTray = closeToTray;

        private void OnUnreadTotalChanged(object? sender, int count)
        {
            _trayUnreadCount = count;
            if (_tray == null) return;
            try
            {
                _tray.UpdateUnreadCount(count);
            }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = "更新托盘未读数失败：" + ex.Message;
            }
        }

        private void EnsureTray()
        {
            if (_tray != null) return;
            try
            {
                var tray = new Services.TrayIconService();
                tray.RestoreRequested += (_, _) => DispatcherQueue.TryEnqueue(RestoreFromTray);
                tray.ExitRequested += (_, _) => DispatcherQueue.TryEnqueue(() =>
                {
                    _forceClose = true;
                    Close();
                });
                tray.Initialize();
                tray.UpdateUnreadCount(_trayUnreadCount);
                _tray = tray;
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(async () =>
                {
                    var dialog = new ContentDialog
                    {
                        Title = "系统托盘不可用",
                        Content = "不能把窗口最小化到系统托盘：" + ex.Message,
                        PrimaryButtonText = "直接退出",
                        CloseButtonText = "返回",
                        DefaultButton = ContentDialogButton.Close,
                        XamlRoot = Content.XamlRoot,
                    };
                    if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                    {
                        _forceClose = true;
                        Close();
                    }
                });
            }
        }

        private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (_forceClose || !_closeToTray) return;
            args.Cancel = true;
            EnsureTray();
            if (_tray != null) sender.Hide();
        }

        public void RestoreFromTray()
        {
            _appWindow.Show();
            Activate();
        }

        public async System.Threading.Tasks.Task ShowEmailByIdAsync(string emailId)
        {
            RestoreFromTray();
            if (ContentFrame.Content is not Views.MailPage)
                ContentFrame.Navigate(typeof(Views.MailPage));
            if (ContentFrame.Content is Views.MailPage page)
                await page.OpenEmailByIdAsync(emailId);
        }

        private void OnWindowClosed(object sender, WindowEventArgs args)
        {
            ViewModel.UnreadTotalChanged -= OnUnreadTotalChanged;
            _tray?.Dispose();
            _tray = null;
            Services.McpHostService.ShutdownAsync().GetAwaiter().GetResult();
            App.MainViewModel.ShutdownAsync().GetAwaiter().GetResult();
        }

        public void ShowAddAccount() => ContentFrame.Navigate(typeof(Views.AddAccountPage));

        public void ShowSettings() => ContentFrame.Navigate(typeof(Views.SettingsPage));

        /// <summary>没有 Mica 时窗口用纯色背景；颜色跟着程序里选的深浅色主题换，不能只在启动时取一次。</summary>
        private void ApplyFallbackBackground()
        {
            if (SystemBackdrop != null) return;
            RootGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(RootGrid.ActualTheme == ElementTheme.Dark
                ? Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20)
                : Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3));
        }

        /// <summary>系统的最小化 / 最大化 / 关闭按钮画在我们的标题栏上，图标颜色要跟着深浅色主题换。</summary>
        private void ApplyCaptionButtonColors()
        {
            var dark = RootGrid.ActualTheme == ElementTheme.Dark;
            var foreground = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            var titleBar = _appWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonForegroundColor = foreground;
            titleBar.ButtonHoverForegroundColor = foreground;
            titleBar.ButtonHoverBackgroundColor = dark
                ? Windows.UI.Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x14, 0x00, 0x00, 0x00);
        }

        /// <summary>
        /// 整条标题栏默认是拖动窗口的区域，里面的按钮和搜索框点不到。
        /// 这里把它们所在的矩形告诉系统：这两块照常接收鼠标和键盘。
        /// </summary>
        private void UpdateTitleBarClickableRegions()
        {
            if (AppTitleBar.XamlRoot is not { } root) return;
            var scale = root.RasterizationScale;
            var rects = new List<Windows.Graphics.RectInt32>();
            foreach (var element in new FrameworkElement[] { TitleBarButtons, SearchHost })
            {
                if (element.Visibility != Visibility.Visible || element.ActualWidth == 0) continue;
                var bounds = element.TransformToVisual(null)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                rects.Add(new Windows.Graphics.RectInt32(
                    (int)Math.Round(bounds.X * scale),
                    (int)Math.Round(bounds.Y * scale),
                    (int)Math.Round(bounds.Width * scale),
                    (int)Math.Round(bounds.Height * scale)));
            }
            _nonClientInput.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, rects.ToArray());
        }

        /// <summary>搜索框和分栏按钮只在邮件页有意义；设置页、添加账号页显示返回按钮。</summary>
        private void ContentFrame_Navigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            var onMailPage = ContentFrame.Content is Views.MailPage;
            var mailOnly = onMailPage ? Visibility.Visible : Visibility.Collapsed;
            SearchHost.Visibility = mailOnly;
            NavToggleButton.Visibility = mailOnly;
            ListToggleButton.Visibility = mailOnly;
            BackButton.Visibility = onMailPage ? Visibility.Collapsed : Visibility.Visible;
        }

        private void BackButton_Click(object sender, RoutedEventArgs e) =>
            ContentFrame.Navigate(typeof(Views.MailPage));

        private async void NavToggleButton_Click(object sender, RoutedEventArgs e)
        {
            if (ContentFrame.Content is Views.MailPage page) await page.ToggleNavPaneAsync();
        }

        private async void ListToggleButton_Click(object sender, RoutedEventArgs e)
        {
            if (ContentFrame.Content is Views.MailPage page) await page.ToggleListPaneAsync();
        }

        /// <summary>按 Enter 或点击搜索图标：在本地数据库中搜索（不连接邮件服务器）。</summary>
        private async void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            try
            {
                await ViewModel.SubmitSearchAsync(args.QueryText);
            }
            catch (Exception ex)
            {
                // ViewModel 已处理所有已知错误；这里只是保底，避免 async void 让应用崩溃
                Core.Sync.DiagnosticLog.Write("search", "submit crashed: " + ex.GetType().Name);
                ViewModel.StatusMessage = "搜索失败，请重试。";
            }
        }

        /// <summary>Ctrl+E：聚焦搜索框。</summary>
        private void FocusSearch_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
        {
            if (SearchHost.Visibility != Visibility.Visible) return;
            args.Handled = true;
            SearchBox.Focus(FocusState.Keyboard);
        }
    }
}
