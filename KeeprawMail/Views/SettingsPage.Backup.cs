using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Linq;

namespace KeeprawMail.Views
{
    public sealed partial class SettingsPage
    {
        /// <summary>导出标准 ZIP 备份；凭据默认不导出，只有勾选并输入备份密码才加密导出。</summary>
        private async void ExportBackup_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var defaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "KeeprawMail-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip");
                var pathBox = new TextBox { Header = "备份 ZIP 保存位置", Text = defaultPath, MinWidth = 430 };
                var includeCredentials = new CheckBox { Content = "同时加密导出账号凭据（换电脑可直接使用）" };
                var passwordBox = new PasswordBox { Header = "备份密码（只有勾选导出凭据时才使用）" };
                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(pathBox);
                panel.Children.Add(includeCredentials);
                panel.Children.Add(passwordBox);
                panel.Children.Add(new TextBlock
                {
                    Text = "不勾选时，ZIP 里不会有密码、授权码或 OAuth Token。勾选后凭据用你输入的备份密码加密；忘记密码将无法恢复凭据。",
                    TextWrapping = TextWrapping.Wrap,
                });
                var dialog = new ContentDialog
                {
                    Title = "导出备份",
                    Content = panel,
                    PrimaryButtonText = "导出",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (string.IsNullOrWhiteSpace(pathBox.Text))
                {
                    await ShowErrorDialog("导出失败", "请填写备份 ZIP 保存位置。");
                    return;
                }
                if (includeCredentials.IsChecked == true && passwordBox.Password.Length == 0)
                {
                    await ShowErrorDialog("导出失败", "导出凭据需要输入备份密码。");
                    return;
                }

                var db = new Data.DatabaseContext();
                var service = new KeeprawMail.Core.Backup.MailBackupService(db.ConnectionString, Data.AppPaths.RawMessages, Services.AppServices.Secrets);
                var result = await service.ExportAsync(pathBox.Text.Trim(), includeCredentials.IsChecked == true ? passwordBox.Password : null);
                await ShowSuccessDialog("备份完成", $"已导出 {result.Accounts} 个账号、{result.EmailFiles} 封本地邮件。\n{result.ZipPath}");
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("导出备份失败", ex.Message);
            }
        }

        /// <summary>从标准 ZIP 备份合并恢复；账号、邮件、已读/星标和设置重复导入不会翻倍。</summary>
        private async void ImportBackup_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var pathBox = new TextBox { Header = "备份 ZIP 文件", PlaceholderText = @"D:\backups\KeeprawMail-backup.zip", MinWidth = 430 };
                var passwordBox = new PasswordBox { Header = "备份密码（备份里加密了凭据才填写）" };
                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(pathBox);
                panel.Children.Add(passwordBox);
                panel.Children.Add(new TextBlock
                {
                    Text = "恢复是合并导入，不会删除现有账号或邮件。没有凭据的账号导入后需要在账号列表中重新输入授权码，Gmail / Outlook 则重新授权。",
                    TextWrapping = TextWrapping.Wrap,
                });
                var dialog = new ContentDialog
                {
                    Title = "从备份恢复",
                    Content = panel,
                    PrimaryButtonText = "恢复",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (string.IsNullOrWhiteSpace(pathBox.Text))
                {
                    await ShowErrorDialog("恢复失败", "请填写备份 ZIP 文件位置。");
                    return;
                }

                var db = new Data.DatabaseContext();
                var service = new KeeprawMail.Core.Backup.MailBackupService(db.ConnectionString, Data.AppPaths.RawMessages, Services.AppServices.Secrets);
                var result = await service.ImportAsync(pathBox.Text.Trim(), passwordBox.Password.Length > 0 ? passwordBox.Password : null);
                await LoadAccountsAsync();
                await App.MainViewModel.LoadLocalEmailsAsync();
                var missing = result.AccountsMissingCredentials.Count == 0
                    ? "所有导入账号都已有可用凭据。"
                    : "这些账号还没有凭据，请在账号列表中重新输入授权码或重新授权：\n" + string.Join("\n", result.AccountsMissingCredentials);
                await ShowSuccessDialog("恢复完成", $"已恢复 {result.Accounts} 个账号、{result.Emails} 封邮件、{result.Settings} 项设置；恢复凭据 {result.CredentialsRestored} 条。\n\n{missing}");
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("从备份恢复失败", ex.Message);
            }
        }

        /// <summary>复制并校验完整数据目录后才写新位置指针；当前进程仍使用旧目录，重启后生效。</summary>
        private async void MoveDataDirectory_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (Data.AppPaths.Location.IsPortable)
                {
                    await ShowErrorDialog("便携模式已启用", "便携模式下数据固定在程序目录的 Data 文件夹。要换位置，请移动整个程序目录，或删除 portable 标记文件后重启。");
                    return;
                }
                var box = new TextBox
                {
                    Header = "新的空目录",
                    PlaceholderText = @"D:\MailData\KeeprawMail",
                    MinWidth = 430,
                };
                var contentPanel = new StackPanel { Spacing = 12 };
                contentPanel.Children.Add(new TextBlock { Text = $"当前数据目录：{Data.AppPaths.Root}\n\n程序会复制邮件、数据库、设置和附件，并逐文件校验；全部通过后写入新目录指针。旧目录不会删除。重启应用后才开始使用新目录。", TextWrapping = TextWrapping.Wrap });
                contentPanel.Children.Add(box);
                var dialog = new ContentDialog
                {
                    Title = "更改数据目录",
                    Content = contentPanel,
                    PrimaryButtonText = "复制并切换",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (string.IsNullOrWhiteSpace(box.Text))
                {
                    await ShowErrorDialog("迁移失败", "请填写新的空目录。");
                    return;
                }
                var db = new Data.DatabaseContext();
                var result = await new KeeprawMail.Core.Storage.DataDirectoryMigrator().CopyAndVerifyAsync(
                    Data.AppPaths.Root, box.Text.Trim(), db.ConnectionString);
                KeeprawMail.Core.Storage.DataDirectoryResolver.WritePointer(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), result.TargetRoot);
                await ShowSuccessDialog("数据目录已准备好", $"已复制并校验 {result.FilesCopied} 个文件（{result.BytesCopied / 1024.0 / 1024.0:0.##} MB）。\n请完全退出并重新启动 KeeprawMail，重启后使用：\n{result.TargetRoot}\n\n确认新目录可用前，不要删除旧目录。");
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("更改数据目录失败", ex.Message);
            }
        }

        /// <summary>导入一个或多个 .eml（用英文分号分隔），或一个 Thunderbird mbox。</summary>
        private async void ImportMailFiles_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var db = new Data.DatabaseContext();
                var accounts = await db.GetAccountsAsync();
                if (accounts.Count == 0)
                {
                    await ShowErrorDialog("不能导入", "请先添加一个账号。导入的邮件会放在账号下面，即使它们是本地邮件。");
                    return;
                }
                var accountBox = new ComboBox { Header = "导入到账号", HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var account in accounts) accountBox.Items.Add(new ComboBoxItem { Content = account.Email, Tag = account.Id });
                accountBox.SelectedIndex = 0;
                var folderBox = new TextBox { Header = "目标文件夹", Text = "INBOX" };
                var fileBox = new TextBox
                {
                    Header = ".eml 文件（多个用英文分号分隔）或一个 .mbox 文件",
                    PlaceholderText = @"D:\mail\exported.eml 或 D:\mail\Thunderbird.mbox",
                    MinWidth = 430,
                };
                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(accountBox);
                panel.Children.Add(folderBox);
                panel.Children.Add(fileBox);
                panel.Children.Add(new TextBlock { Text = "导入的是本地邮件：不会上传服务器，也不会因为服务器同步核对而被删除。", TextWrapping = TextWrapping.Wrap });
                var dialog = new ContentDialog
                {
                    Title = "导入 .eml / mbox",
                    Content = panel,
                    PrimaryButtonText = "导入",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (accountBox.SelectedItem is not ComboBoxItem selected || selected.Tag is not string accountId)
                {
                    await ShowErrorDialog("导入失败", "请选择账号。");
                    return;
                }
                if (string.IsNullOrWhiteSpace(folderBox.Text) || string.IsNullOrWhiteSpace(fileBox.Text))
                {
                    await ShowErrorDialog("导入失败", "请填写目标文件夹和文件路径。");
                    return;
                }
                var service = new KeeprawMail.Core.Storage.LocalMailTransferService(db.ConnectionString, Data.AppPaths.RawMessages);
                KeeprawMail.Core.Storage.MailImportResult result;
                if (fileBox.Text.Trim().EndsWith(".mbox", StringComparison.OrdinalIgnoreCase))
                    result = await service.ImportMboxAsync(accountId, folderBox.Text.Trim(), fileBox.Text.Trim());
                else
                    result = await service.ImportEmlFilesAsync(accountId, folderBox.Text.Trim(), fileBox.Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                await App.MainViewModel.LoadLocalEmailsAsync();
                await ShowSuccessDialog("导入完成", $"已导入 {result.Imported} 封本地邮件。");
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("导入失败", ex.Message);
            }
        }

        /// <summary>把某个账号某个文件夹中已经完整落地的邮件导出为标准 .eml。</summary>
        private async void ExportMailbox_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var db = new Data.DatabaseContext();
                var accounts = await db.GetAccountsAsync();
                if (accounts.Count == 0)
                {
                    await ShowErrorDialog("不能导出", "当前没有账号。");
                    return;
                }
                var accountBox = new ComboBox { Header = "账号", HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var account in accounts) accountBox.Items.Add(new ComboBoxItem { Content = account.Email, Tag = account.Id });
                accountBox.SelectedIndex = 0;
                var folderBox = new TextBox { Header = "文件夹", Text = "INBOX" };
                var targetBox = new TextBox { Header = "导出到目录", PlaceholderText = @"D:\mail-export\INBOX", MinWidth = 430 };
                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(accountBox);
                panel.Children.Add(folderBox);
                panel.Children.Add(targetBox);
                var dialog = new ContentDialog
                {
                    Title = "导出文件夹为 .eml",
                    Content = panel,
                    PrimaryButtonText = "导出",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (accountBox.SelectedItem is not ComboBoxItem selected || selected.Tag is not string accountId
                    || string.IsNullOrWhiteSpace(folderBox.Text) || string.IsNullOrWhiteSpace(targetBox.Text))
                {
                    await ShowErrorDialog("导出失败", "请选择账号并填写文件夹、导出目录。");
                    return;
                }
                var service = new KeeprawMail.Core.Storage.LocalMailTransferService(db.ConnectionString, Data.AppPaths.RawMessages);
                var result = await service.ExportMailboxAsync(accountId, folderBox.Text.Trim(), targetBox.Text.Trim());
                var message = $"已导出 {result.Exported} 封邮件。";
                if (result.MissingRawFiles > 0) message += $"另有 {result.MissingRawFiles} 封尚未完整下载到本机，未导出。";
                await ShowSuccessDialog("导出完成", message);
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("导出文件夹失败", ex.Message);
            }
        }

        /// <summary>备份恢复或更换 Windows 用户后，让密码 / 授权码账号不删除重建也能重新保存凭据。</summary>
        private async void EnterCredential_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string accountId) return;
            try
            {
                var db = new Data.DatabaseContext();
                var account = (await db.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId);
                if (account == null)
                {
                    await ShowErrorDialog("账号不存在", "这个账号可能已被删除。");
                    return;
                }
                var password = new PasswordBox { Header = "密码或授权码", MinWidth = 360 };
                var credentialPanel = new StackPanel { Spacing = 12 };
                credentialPanel.Children.Add(new TextBlock { Text = "凭据只会保存到当前 Windows 用户的 DPAPI 加密存储中，不会写入数据库明文。", TextWrapping = TextWrapping.Wrap });
                credentialPanel.Children.Add(password);
                var dialog = new ContentDialog
                {
                    Title = $"重新输入凭据：{account.Email}",
                    Content = credentialPanel,
                    PrimaryButtonText = "保存",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (password.Password.Length == 0)
                {
                    await ShowErrorDialog("保存失败", "密码或授权码不能为空。");
                    return;
                }
                account.Password = password.Password;
                account.CredentialUnreadable = false;
                await db.SaveAccountAsync(account);
                await ShowSuccessDialog("凭据已保存", "下次同步会使用新凭据。");
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("保存凭据失败", ex.Message);
            }
        }
    }
}
