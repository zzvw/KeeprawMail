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
            ContentFrame.Navigate(typeof(Views.MailPage));

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);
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

        /// <summary>添加账号按钮点击事件</summary>
        private void AddAccountButton_Click(object sender, RoutedEventArgs e)
        {
            ContentFrame.Navigate(typeof(Views.AddAccountPage));
        }

        /// <summary>设置按钮点击事件</summary>
        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            ContentFrame.Navigate(typeof(Views.SettingsPage));
        }

        /// <summary>用户头像点击事件 (返回邮件页面)</summary>
        private void UserButton_Click(object sender, RoutedEventArgs e)
        {
            ContentFrame.Navigate(typeof(Views.MailPage));
        }
    }
}
