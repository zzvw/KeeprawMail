using KeeprawMail.Core.Plugins;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace KeeprawMail.Services
{
    /// <summary>发送 / 删除的原生确认框。窗口不存在或两分钟无操作时明确拒绝，绝不默认确认。</summary>
    public sealed class PluginConfirmationPrompt : IPluginConfirmationPrompt
    {
        public Task<bool> ConfirmSendAsync(PluginSendConfirmation confirmation, CancellationToken ct)
        {
            var text = $"插件：{confirmation.PluginName}\n账号：{confirmation.AccountEmail}\n收件人：{confirmation.To}\n抄送：{confirmation.Cc}\n密送：{confirmation.Bcc}\n主题：{confirmation.Subject}\n附件数量：{confirmation.AttachmentCount}\n\n正文开头：\n{confirmation.TextPreview}";
            return ShowAsync("允许插件发送这封邮件吗？", text, "发送", ct);
        }

        public Task<bool> ConfirmDeleteAsync(PluginDeleteConfirmation confirmation, CancellationToken ct)
        {
            var subjects = string.Join("\n", confirmation.Subjects);
            if (confirmation.Count > confirmation.Subjects.Count) subjects += $"\n……共 {confirmation.Count} 封";
            var text = $"插件：{confirmation.PluginName}\n账号：{string.Join("、", confirmation.AccountEmails)}\n数量：{confirmation.Count}\n来源文件夹：{string.Join("、", confirmation.SourceMailboxes)}\n删除方式：按现有服务器规则执行；服务器有废纸篓时先移入废纸篓，已经在废纸篓里的邮件会永久删除。\n\n前几封主题：\n{subjects}";
            return ShowAsync("允许插件删除这些邮件吗？", text, "删除", ct);
        }

        private static Task<bool> ShowAsync(string title, string text, string primaryText, CancellationToken ct)
        {
            var window = App.MainWindowInstance as MainWindow;
            if (window?.Content?.XamlRoot == null) return Task.FromResult(false);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!window.DispatcherQueue.TryEnqueue(async () =>
            {
                window.RestoreFromTray();
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = new ScrollViewer
                    {
                        MaxHeight = 420,
                        Content = new TextBlock { Text = text, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
                    },
                    PrimaryButtonText = primaryText,
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = window.Content.XamlRoot,
                    RequestedTheme = ((Microsoft.UI.Xaml.FrameworkElement)window.Content).ActualTheme,
                };
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                var closed = false;
                linked.Token.Register(() =>
                {
                    if (closed) return;
                    closed = true;
                    try { dialog.Hide(); } catch { }
                    tcs.TrySetResult(false);
                });
                ContentDialogResult result;
                try
                {
                    result = await dialog.ShowAsync();
                }
                catch
                {
                    if (!closed)
                    {
                        closed = true;
                        tcs.TrySetResult(false);
                    }
                    return;
                }
                if (!closed)
                {
                    closed = true;
                    tcs.TrySetResult(result == ContentDialogResult.Primary);
                }
            }))
                return Task.FromResult(false);
            return tcs.Task;
        }
    }
}
