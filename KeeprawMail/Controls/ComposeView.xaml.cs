using KeeprawMail.Core.Compose;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace KeeprawMail.Controls
{
    /// <summary>
    /// 写信页的界面。只收集输入并报告“要发送 / 要丢弃 / 该存草稿了”；
    /// 组信、存草稿、进发件箱由使用它的页面交给 Core 去做。
    /// </summary>
    public sealed partial class ComposeView : UserControl
    {
        private IReadOnlyList<ComposeAttachment> _attachments = Array.Empty<ComposeAttachment>();
        private IReadOnlyList<string> _knownAddresses = Array.Empty<string>();
        private readonly DispatcherTimer _changeTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
        private readonly DispatcherTimer _periodicTimer = new() { Interval = TimeSpan.FromSeconds(15) };
        private bool _loading;

        /// <summary>用户点了“发送”，并且已经填了收件人和主题。</summary>
        public event EventHandler<ComposeForm>? SendRequested;

        /// <summary>用户点了“丢弃”。</summary>
        public event EventHandler? DiscardRequested;

        /// <summary>内容停止变化 1.5 秒后，以及此后每 15 秒一次：该存草稿了。</summary>
        public event EventHandler<ComposeForm>? AutosaveRequested;

        /// <summary>插件按钮放在这里。</summary>
        public Panel PluginButtons => PluginButtonsPanel;

        public ComposeView()
        {
            InitializeComponent();
            _changeTimer.Tick += async (_, _) => { _changeTimer.Stop(); await RaiseAutosaveAsync(); };
            _periodicTimer.Tick += async (_, _) => await RaiseAutosaveAsync();
            ActualThemeChanged += async (_, _) =>
            {
                if (BodyView.CoreWebView2 != null)
                    await BodyView.ExecuteScriptAsync(ActualTheme == ElementTheme.Dark ? "setDark(true)" : "setDark(false)");
            };
            // 切到别的标签页时控件会被卸下，切回来再装上
            Unloaded += (_, _) => { _changeTimer.Stop(); _periodicTimer.Stop(); };
            Loaded += (_, _) => { if (BodyView.CoreWebView2 != null) _periodicTimer.Start(); };
        }

        /// <summary>填入初始内容并加载正文编辑区。必须在控件已经放进界面之后调用。</summary>
        public async Task LoadAsync(string from, ComposeForm form, IReadOnlyList<string> knownAddresses)
        {
            _loading = true;
            FromText.Text = from;
            ToBox.Text = form.To;
            CcBox.Text = form.Cc;
            BccBox.Text = form.Bcc;
            SubjectBox.Text = form.Subject;
            _attachments = form.Attachments;
            _knownAddresses = knownAddresses;
            if (form.Cc.Length > 0) ShowCcRow();
            if (form.Bcc.Length > 0) ShowBccRow();
            RenderAttachments();
            _loading = false;

            await BodyView.EnsureCoreWebView2Async();
            var ready = new TaskCompletionSource<bool>();
            BodyView.NavigationCompleted += (_, args) => ready.TrySetResult(args.IsSuccess);
            BodyView.WebMessageReceived += (_, _) => ScheduleAutosave();
            BodyView.Source = new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "ComposeBody.html"));
            if (!await ready.Task) throw new InvalidOperationException("正文编辑区页面没有加载成功。");
            BodyView.CoreWebView2.PostWebMessageAsJson(new JsonObject
            {
                ["type"] = "init",
                ["body"] = form.BodyHtml,
                ["dark"] = ActualTheme == ElementTheme.Dark,
            }.ToJsonString());
            _periodicTimer.Start();
        }

        /// <summary>读出界面上现在的全部内容。</summary>
        public async Task<ComposeForm> ReadAsync()
        {
            var encoded = await BodyView.ExecuteScriptAsync("getBody()");
            var body = JsonNode.Parse(encoded)?.GetValue<string>() ?? throw new InvalidOperationException("正文编辑区没有返回内容。");
            return new ComposeForm(ToBox.Text, CcBox.Text, BccBox.Text, SubjectBox.Text, body, _attachments);
        }

        /// <summary>在写信页顶部显示错误（发送失败、附件读不了等）。</summary>
        public void ShowError(string title, string message)
        {
            ErrorBar.Title = title;
            ErrorBar.Message = message;
            ErrorBar.IsOpen = true;
        }

        /// <summary>发送进行中：显示进度条，按钮不能再点。</summary>
        public void SetSending(bool sending)
        {
            SendingBar.Visibility = sending ? Visibility.Visible : Visibility.Collapsed;
            SendButton.IsEnabled = !sending;
            DiscardButton.IsEnabled = !sending;
        }

        private void ScheduleAutosave()
        {
            if (_loading) return;
            _changeTimer.Stop();
            _changeTimer.Start();
        }

        private async Task RaiseAutosaveAsync()
        {
            if (BodyView.CoreWebView2 == null || AutosaveRequested == null) return;
            AutosaveRequested.Invoke(this, await ReadAsync());
        }

        private async void SendButton_Click(object sender, RoutedEventArgs e)
        {
            var form = await ReadAsync();
            if (form.SendBlocker is string reason)
            {
                ShowError("还不能发送", reason);
                return;
            }
            ErrorBar.IsOpen = false;
            SendRequested?.Invoke(this, form);
        }

        private void DiscardButton_Click(object sender, RoutedEventArgs e) => DiscardRequested?.Invoke(this, EventArgs.Empty);

        private void ShowCcButton_Click(object sender, RoutedEventArgs e)
        {
            ShowCcRow();
            CcBox.Focus(FocusState.Programmatic);
        }

        private void ShowBccButton_Click(object sender, RoutedEventArgs e)
        {
            ShowBccRow();
            BccBox.Focus(FocusState.Programmatic);
        }

        /// <summary>抄送、密送两行默认不显示：点收件人那一行右边的“抄送”“密送”，或者草稿里本来就填了，才显示。</summary>
        private void ShowCcRow()
        {
            CcRow.Visibility = Visibility.Visible;
            ShowCcButton.Visibility = Visibility.Collapsed;
        }

        private void ShowBccRow()
        {
            BccRow.Visibility = Visibility.Visible;
            ShowBccButton.Visibility = Visibility.Collapsed;
        }

        private void AddressBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                sender.ItemsSource = ComposeForm.SuggestAddresses(_knownAddresses, sender.Text);
            ScheduleAutosave();
        }

        private void AddressBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            if (args.ChosenSuggestion is not string chosen) return;
            sender.Text = ComposeForm.ApplyAddressSuggestion(sender.Text, chosen);
            sender.ItemsSource = null;
        }

        private void SubjectBox_TextChanged(object sender, TextChangedEventArgs e) => ScheduleAutosave();

        private async void AttachButton_Click(object sender, RoutedEventArgs e)
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker { SettingsIdentifier = "keepraw-compose-attach" };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowInstance != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance));
            var files = await picker.PickMultipleFilesAsync();
            await AddFilesAsync(files);
        }

        private void HeaderPanel_DragOver(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "添加为附件";
        }

        private async void HeaderPanel_Drop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            var deferral = e.GetDeferral();
            var items = await e.DataView.GetStorageItemsAsync();
            deferral.Complete();
            await AddFilesAsync(items.OfType<Windows.Storage.StorageFile>().ToList());
        }

        private async Task AddFilesAsync(IReadOnlyList<Windows.Storage.StorageFile> files)
        {
            foreach (var file in files)
            {
                try
                {
                    var bytes = await System.IO.File.ReadAllBytesAsync(file.Path);
                    var type = string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType;
                    _attachments = ComposeForm.AddAttachment(_attachments, new ComposeAttachment(file.Name, type, bytes));
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    ShowError("附件没有加上", $"{file.Name}：{ex.Message}");
                }
            }
            RenderAttachments();
            ScheduleAutosave();
        }

        private void RenderAttachments()
        {
            AttachmentPanel.Children.Clear();
            foreach (var attachment in _attachments)
            {
                var remove = new Button
                {
                    Content = new FontIcon { Glyph = "\uE711", FontSize = (double)Microsoft.UI.Xaml.Application.Current.Resources["KrCaptionFontSize"] },
                    Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["InlineButtonStyle"],
                    Padding = new Thickness(4),
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                ToolTipService.SetToolTip(remove, "移除附件");
                remove.Click += (_, _) =>
                {
                    _attachments = _attachments.Where(a => !ReferenceEquals(a, attachment)).ToList();
                    RenderAttachments();
                    ScheduleAutosave();
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(new FontIcon { Glyph = "\uE723", FontSize = (double)Microsoft.UI.Xaml.Application.Current.Resources["KrBodyFontSize"], VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock { Text = attachment.FileName, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock { Text = ComposeForm.FormatSize(attachment.Content.LongLength), Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(remove);
                AttachmentPanel.Children.Add(new Border { Child = row, Style = (Style)Resources["AttachmentChipStyle"] });
            }
            AttachmentScroller.Visibility = _attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
