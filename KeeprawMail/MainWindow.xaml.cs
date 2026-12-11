using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using KeeprawMail.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;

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
        private Windows.Graphics.RectInt32[] _clickableRects = Array.Empty<Windows.Graphics.RectInt32>();
        private readonly Microsoft.UI.Xaml.Media.Imaging.SvgImageSource _lightLogo = new(new Uri("ms-appx:///Assets/Keepraw/keepraw-lockup-light.svg"));
        private readonly Microsoft.UI.Xaml.Media.Imaging.SvgImageSource _darkLogo = new(new Uri("ms-appx:///Assets/Keepraw/keepraw-lockup-dark.svg"));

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

            // 内容延伸进标题栏；窗口用实色背景（RootGrid 的 KrSurfaceBrush），不用 Mica
            Title = "Keepraw Mail";
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            RootGrid.ActualThemeChanged += (_, _) => ApplyTitleBarTheme();
            AppTitleBar.Loaded += (_, _) => ApplyTitleBarTheme();
            RootGrid.LayoutUpdated += (_, _) => UpdateTitleBarClickableRegions();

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
                        RequestedTheme = RootGrid.ActualTheme,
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

        /// <summary>添加账号页顶上的标志和系统的最小化 / 最大化 / 关闭按钮跟着深浅色主题换。</summary>
        private void ApplyTitleBarTheme()
        {
            var dark = RootGrid.ActualTheme == ElementTheme.Dark;
            TitleBarLogo.Source = dark ? _darkLogo : _lightLogo;
            _appWindow.TitleBar.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        }

        /// <summary>
        /// AppTitleBar 那一条（窗口最上面 40 高）默认整条都是拖动窗口的区域，压在它上面的按钮、搜索框、标签点不到。
        /// 当前页面报出自己在这一条里要点的矩形，这里告诉系统：这些矩形照常接收鼠标和键盘，其余部分拖动窗口。
        /// 每次排版后都会走到这里，矩形没变就不重复设置。
        /// </summary>
        private void UpdateTitleBarClickableRegions()
        {
            if (AppTitleBar.XamlRoot is not { } root) return;
            var scale = root.RasterizationScale;
            var bounds = new List<Windows.Foundation.Rect>();
            if (TitleBarChrome.Visibility == Visibility.Visible)
                bounds.Add(BackButton.TransformToVisual(null)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, BackButton.ActualWidth, BackButton.ActualHeight)));
            if (ContentFrame.Content is Views.ITitleBarContent page)
                bounds.AddRange(page.TitleBarClickableRects());
            var rects = bounds.Select(b => new Windows.Graphics.RectInt32(
                (int)Math.Round(b.X * scale),
                (int)Math.Round(b.Y * scale),
                (int)Math.Round(b.Width * scale),
                (int)Math.Round(b.Height * scale))).ToArray();
            if (rects.SequenceEqual(_clickableRects)) return;
            _clickableRects = rects;
            _nonClientInput.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, rects);
        }

        /// <summary>邮件页和设置页自己画顶上那一条；添加账号页没有，给它显示返回按钮和标志，页面往下让 40。</summary>
        private void ContentFrame_Navigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            var ownsTitleBar = ContentFrame.Content is Views.ITitleBarContent;
            TitleBarChrome.Visibility = ownsTitleBar ? Visibility.Collapsed : Visibility.Visible;
            ContentFrame.Margin = new Thickness(0, ownsTitleBar ? 0 : AppTitleBar.Height, 0, 0);
        }

        private void BackButton_Click(object sender, RoutedEventArgs e) =>
            ContentFrame.Navigate(typeof(Views.MailPage));

        /// <summary>Ctrl+E：聚焦搜索框。</summary>
        private void FocusSearch_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
        {
            if (ContentFrame.Content is not Views.MailPage page) return;
            args.Handled = true;
            page.FocusSearch();
        }
    }
}
