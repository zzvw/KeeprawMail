using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Linq;

namespace KeeprawMail.Views
{
    public sealed partial class MailPage
    {
        /// <summary>把当前选中的邮件按原始字节导出为标准 .eml；尚未完整下载时不伪造文件。</summary>
        private async void ExportMessage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (EmailListView.SelectedItem is not Models.EmailMessage selected)
                {
                    await ShowExportMessageDialog("导出 .eml", "请先在左侧选择一封邮件。", isError: true);
                    return;
                }

                var invalid = Path.GetInvalidFileNameChars();
                var safeSubject = new string((selected.Subject ?? "message").Select(c => invalid.Contains(c) ? '_' : c).Take(60).ToArray()).Trim();
                if (safeSubject.Length == 0) safeSubject = "message";
                var defaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), safeSubject + ".eml");
                var pathBox = new TextBox { Header = "保存为", Text = defaultPath, MinWidth = 430 };
                var dialog = new ContentDialog
                {
                    Title = "导出这封邮件",
                    Content = new StackPanel
                    {
                        Spacing = 12,
                        Children =
                        {
                            new TextBlock { Text = "导出的是服务器原始邮件字节（标准 .eml），不是提取后的 HTML。", TextWrapping = TextWrapping.Wrap },
                            pathBox,
                        }
                    },
                    PrimaryButtonText = "导出",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (string.IsNullOrWhiteSpace(pathBox.Text))
                {
                    await ShowExportMessageDialog("导出失败", "请填写保存位置。", isError: true);
                    return;
                }
                var db = new Data.DatabaseContext();
                var service = new KeeprawMail.Core.Storage.LocalMailTransferService(db.ConnectionString, Data.AppPaths.RawMessages);
                var target = await service.ExportMessageAsync(selected.Id, pathBox.Text.Trim());
                await ShowExportMessageDialog("导出完成", target, isError: false);
            }
            catch (Exception ex)
            {
                await ShowExportMessageDialog("导出失败", ex.Message, isError: true);
            }
        }

        private async System.Threading.Tasks.Task ShowExportMessageDialog(string title, string message, bool isError)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                CloseButtonText = "确定",
                XamlRoot = this.XamlRoot,
                RequestedTheme = ActualTheme,
            };
            await dialog.ShowAsync();
        }
    }
}
