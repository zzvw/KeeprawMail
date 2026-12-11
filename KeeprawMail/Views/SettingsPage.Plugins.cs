using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace KeeprawMail.Views
{
    public sealed partial class SettingsPage
    {
        private bool _loadingPluginSettings;

        private static readonly Dictionary<string, (string Title, string Description)> PluginCapabilityText = new()
        {
            [ExternalCapabilities.MailListRead] = ("读邮件列表", "读取授权账号的邮件主题、收发件人、时间、已读 / 星标 / 附件标记，不含摘要和正文。"),
            [ExternalCapabilities.MailSearch] = ("搜索邮件", "使用本地全文索引搜索邮件。搜索结果能间接探测正文内容。"),
            [ExternalCapabilities.MailBodyRead] = ("读邮件正文", "读取已经完整下载到本机的正文和附件名；不会因为读取而悄悄联网下载缺失正文。"),
            [ExternalCapabilities.MailDraftCreate] = ("创建草稿", "连接邮箱服务器，在 Drafts 文件夹创建草稿；不会直接发送。"),
            [ExternalCapabilities.MailSend] = ("发送邮件", "请求把已有草稿放进发件箱。即使授权，每一次发送仍要主程序弹窗确认。"),
            [ExternalCapabilities.MailModifyDelete] = ("修改 / 删除邮件", "标已读 / 未读、加星 / 去星、移动或删除。删除每一次仍要主程序弹窗确认。"),
            [ExternalCapabilities.NetworkFetch] = ("通过主程序发 HTTP 请求", "按主程序的全局代理和 TLS 策略访问用户逐项认可的具体 URL。插件看不到代理账号密码。"),
        };

        private async void InstallPlugin_Click(object sender, RoutedEventArgs e)
        {
            var pathBox = new TextBox { Header = "插件文件夹", PlaceholderText = @"D:\plugins\ai-summary", MinWidth = 430 };
            var dialog = new ContentDialog
            {
                Title = "安装插件",
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        pathBox,
                        new TextBlock
                        {
                            Text = "插件是独立 exe 进程，不是操作系统沙箱。它能读取自己进程能接触到的普通用户文件；主程序只能限制它通过插件协议拿到什么。请只安装你信任的插件。",
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
                PrimaryButtonText = "我了解风险，安装",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot,
                RequestedTheme = ActualTheme,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (string.IsNullOrWhiteSpace(pathBox.Text))
            {
                await ShowErrorDialog("安装失败", "请填写插件文件夹。");
                return;
            }
            try
            {
                var installed = await Services.AppServices.Plugins.Installer.InstallAsync(pathBox.Text.Trim());
                await LoadPluginsAsync();
                await ShowSuccessDialog("插件已安装", $"{installed.Manifest.Name} 已复制到数据目录。它现在仍是停用状态，而且没有任何授权；请在下方逐项检查后再启用。");
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("安装插件失败", ex.Message);
            }
        }

        private async Task LoadPluginsAsync()
        {
            if (PluginsPanel == null) return;
            _loadingPluginSettings = true;
            try
            {
                PluginsPanel.Children.Clear();
                var db = new Data.DatabaseContext();
                var accounts = await db.GetAccountsAsync();
                var permissions = new ExternalPermissionStore(db.ConnectionString);
                var plugins = await Services.AppServices.Plugins.ListAsync();
                if (plugins.Count == 0)
                {
                    PluginsPanel.Children.Add(new TextBlock
                    {
                        Text = "还没有安装插件。不安装插件时，主程序不会启动插件进程，也不会发任何 AI 请求。",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["KrTextSecondaryBrush"],
                    });
                    return;
                }

                foreach (var runtime in plugins)
                {
                    PluginsPanel.Children.Add(await BuildPluginEditorAsync(runtime, permissions, accounts));
                }
            }
            catch (Exception ex)
            {
                await ShowErrorDialog("加载插件设置失败", ex.Message);
            }
            finally
            {
                _loadingPluginSettings = false;
            }
        }

        private async Task<UIElement> BuildPluginEditorAsync(
            PluginRuntimeInfo runtime,
            ExternalPermissionStore permissions,
            List<Models.AccountProfile> accounts)
        {
            var installation = runtime.Plugin.Installation;
            var manifest = runtime.Plugin.Manifest;
            var panel = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
            panel.Children.Add(new TextBlock
            {
                Text = $"版本 {manifest.Version}；状态：{PluginStateText(runtime)}",
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrEmpty(runtime.LastError))
                panel.Children.Add(new TextBlock { Text = "最近错误：" + runtime.LastError, TextWrapping = TextWrapping.Wrap, Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["KrErrorBrush"] });
            if (runtime.HasErrorOutput)
                panel.Children.Add(new TextBlock { Text = "插件 stderr 有输出。为保护邮件内容和密钥，主程序不展示原文；请查看插件自己的日志。", TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = manifest.Description, TextWrapping = TextWrapping.Wrap });

            var enabledToggle = new ToggleSwitch
            {
                Header = "启用插件（启用不等于授权；下面每一项仍默认拒绝）",
                IsOn = runtime.PrincipalEnabled,
            };
            enabledToggle.Toggled += async (_, _) =>
            {
                if (_loadingPluginSettings) return;
                try
                {
                    if (!enabledToggle.IsOn) await Services.AppServices.Plugins.StopAsync(installation.Id);
                    await Services.AppServices.Plugins.Installer.SetEnabledAsync(installation.Id, enabledToggle.IsOn);
                    await LoadPluginsAsync();
                }
                catch (Exception ex)
                {
                    await ShowErrorDialog("插件启用状态保存失败", ex.Message);
                    await LoadPluginsAsync();
                }
            };
            panel.Children.Add(enabledToggle);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            AddButton(buttons, "启动", async () => await Services.AppServices.Plugins.StartAsync(installation.Id));
            AddButton(buttons, "停止", async () => await Services.AppServices.Plugins.StopAsync(installation.Id));
            AddButton(buttons, "重新启动", async () => await Services.AppServices.Plugins.RestartAsync(installation.Id));
            AddButton(buttons, "重新确认文件哈希", async () => await Services.AppServices.Plugins.Installer.ReconfirmAsync(installation.Id));
            AddButton(buttons, "从文件夹更新", async () => await UpdatePluginAsync(installation.Id));
            panel.Children.Add(buttons);

            if (manifest.Settings.Count > 0)
            {
                panel.Children.Add(new TextBlock { Text = "设置", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                foreach (var setting in manifest.Settings)
                    panel.Children.Add(await BuildPluginSettingEditorAsync(installation.Id, setting));
            }

            if (manifest.Permissions.Count > 0)
            {
                panel.Children.Add(new TextBlock { Text = "逐项授权（默认全部拒绝）", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                var grants = await permissions.GetGrantsAsync(ExternalPrincipalTypes.Plugin, installation.Id);
                foreach (var request in manifest.Permissions)
                {
                    if (!PluginCapabilityText.TryGetValue(request.Capability, out var text)) continue;
                    if (request.Capability == ExternalCapabilities.NetworkFetch)
                        panel.Children.Add(await BuildNetworkGrantEditorAsync(installation.Id, request, permissions));
                    else
                        panel.Children.Add(BuildPluginCapabilityEditor(installation.Id, request, text, grants, accounts, permissions));
                }
            }

            var uninstall = new Button { Content = "卸载插件" };
            uninstall.Click += async (_, _) =>
            {
                var confirm = new ContentDialog
                {
                    Title = "卸载插件",
                    Content = "会停止插件进程，删除插件 package / data、秘密设置和全部授权。这个操作只影响这个插件。",
                    PrimaryButtonText = "卸载",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot,
                    RequestedTheme = ActualTheme,
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                try
                {
                    await Services.AppServices.Plugins.UninstallAsync(installation.Id);
                    await LoadPluginsAsync();
                }
                catch (Exception ex)
                {
                    await ShowErrorDialog("卸载插件失败", ex.Message);
                }
            };
            panel.Children.Add(uninstall);

            return new Expander
            {
                Header = manifest.Name + (runtime.PrincipalEnabled ? "（已启用）" : "（已停用）") + (runtime.Running ? "，进程运行中" : ""),
                Content = panel,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
        }

        private void AddButton(StackPanel parent, string text, Func<Task> action)
        {
            var button = new Button { Content = text };
            button.Click += async (_, _) =>
            {
                try
                {
                    await action();
                    await LoadPluginsAsync();
                }
                catch (Exception ex)
                {
                    await ShowErrorDialog(text + "失败", ex.Message);
                }
            };
            parent.Children.Add(button);
        }

        private async Task UpdatePluginAsync(string installationId)
        {
            var pathBox = new TextBox { Header = "新版本插件文件夹", MinWidth = 430 };
            var dialog = new ContentDialog
            {
                Title = "更新插件",
                Content = pathBox,
                PrimaryButtonText = "停止并更新",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot,
                RequestedTheme = ActualTheme,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await Services.AppServices.Plugins.StopAsync(installationId);
            await Services.AppServices.Plugins.Installer.UpdateAsync(installationId, pathBox.Text.Trim());
        }

        private async Task<UIElement> BuildPluginSettingEditorAsync(string installationId, PluginSettingDefinition setting)
        {
            var row = new StackPanel { Spacing = 6 };
            row.Children.Add(new TextBlock { Text = setting.Title + (setting.Required ? "（必填）" : ""), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var store = new PluginStore(new Data.DatabaseContext().ConnectionString);
            var existing = (await store.GetSettingsAsync(installationId)).FirstOrDefault(x => x.Key == setting.Key);
            string value = existing?.Value ?? "";
            if (setting.Type == "secret")
            {
                var secret = await Services.AppServices.CredentialStore.GetAsync(KeeprawMail.Core.Security.CredentialKeys.PluginSetting(installationId, setting.Key));
                var box = new PasswordBox { Password = "", PlaceholderText = string.IsNullOrEmpty(secret) ? "未填写；输入后保存" : "已填写；输入新值替换，保存空值会删除" };
                var save = new Button { Content = "保存" };
                save.Click += async (_, _) =>
                {
                    try
                    {
                        await Services.AppServices.Plugins.SetPluginSettingAsync(installationId, setting.Key, box.Password, isSecret: true);
                        await LoadPluginsAsync();
                    }
                    catch (Exception ex) { await ShowErrorDialog("保存插件设置失败", ex.Message); }
                };
                row.Children.Add(box);
                row.Children.Add(save);
            }
            else
            {
                var box = new TextBox { Text = value };
                var save = new Button { Content = "保存" };
                save.Click += async (_, _) =>
                {
                    try
                    {
                        if (setting.Type == "url" && box.Text.Trim().Length > 0) NetworkFetchService.NormalizeAndValidateUrl(box.Text.Trim());
                        await Services.AppServices.Plugins.SetPluginSettingAsync(installationId, setting.Key, box.Text.Trim(), isSecret: false);
                        await LoadPluginsAsync();
                    }
                    catch (Exception ex) { await ShowErrorDialog("保存插件设置失败", ex.Message); }
                };
                row.Children.Add(box);
                row.Children.Add(save);
            }
            return row;
        }

        private UIElement BuildPluginCapabilityEditor(
            string installationId,
            PluginPermissionRequest request,
            (string Title, string Description) text,
            List<ExternalPermissionGrant> grants,
            List<Models.AccountProfile> accounts,
            ExternalPermissionStore permissions)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = text.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = text.Description + " 插件申请理由：" + request.Reason, TextWrapping = TextWrapping.Wrap, FontSize = (double)Microsoft.UI.Xaml.Application.Current.Resources["KrCaptionFontSize"] });
            var wildcard = new ToggleSwitch
            {
                Header = "允许全部账号（包括以后添加的账号）",
                IsOn = grants.Any(g => g.Capability == request.Capability && g.AccountId == null),
            };
            wildcard.Toggled += async (_, _) =>
            {
                if (_loadingPluginSettings) return;
                try { await permissions.SetGrantAsync(ExternalPrincipalTypes.Plugin, installationId, request.Capability, null, wildcard.IsOn); }
                catch (Exception ex) { await ShowErrorDialog("授权保存失败", ex.Message); await LoadPluginsAsync(); }
            };
            panel.Children.Add(wildcard);
            foreach (var account in accounts)
            {
                var accountToggle = new ToggleSwitch
                {
                    Header = account.Email,
                    IsOn = grants.Any(g => g.Capability == request.Capability && g.AccountId == account.Id),
                };
                accountToggle.Toggled += async (_, _) =>
                {
                    if (_loadingPluginSettings) return;
                    try { await permissions.SetGrantAsync(ExternalPrincipalTypes.Plugin, installationId, request.Capability, account.Id, accountToggle.IsOn); }
                    catch (Exception ex) { await ShowErrorDialog("授权保存失败", ex.Message); await LoadPluginsAsync(); }
                };
                panel.Children.Add(accountToggle);
            }
            return panel;
        }

        private async Task<UIElement> BuildNetworkGrantEditorAsync(string installationId, PluginPermissionRequest request, ExternalPermissionStore permissions)
        {
            var panel = new StackPanel { Spacing = 6 };
            var text = PluginCapabilityText[ExternalCapabilities.NetworkFetch];
            panel.Children.Add(new TextBlock { Text = text.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = text.Description + " 插件申请理由：" + request.Reason, TextWrapping = TextWrapping.Wrap, FontSize = (double)Microsoft.UI.Xaml.Application.Current.Resources["KrCaptionFontSize"] });
            var grants = await permissions.GetNetworkGrantsAsync(ExternalPrincipalTypes.Plugin, installationId);
            panel.Children.Add(new TextBlock
            {
                Text = grants.Count == 0 ? "当前没有授权任何 URL。" : "已授权的精确 URL：\n" + string.Join("\n", grants),
                TextWrapping = TextWrapping.Wrap,
                FontSize = (double)Microsoft.UI.Xaml.Application.Current.Resources["KrCaptionFontSize"],
            });
            var endpoint = (await new PluginStore(new Data.DatabaseContext().ConnectionString).GetSettingsAsync(installationId)).FirstOrDefault(x => x.Key == "endpoint")?.Value.Trim() ?? "";
            var urlBox = new TextBox { Header = "要授权的精确 URL", Text = endpoint, MinWidth = 360 };
            panel.Children.Add(urlBox);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var authorize = new Button { Content = "授权这个 URL" };
            authorize.Click += async (_, _) =>
            {
                try
                {
                    if (urlBox.Text.Trim().Length == 0) throw new InvalidOperationException("请填写要授权的完整 URL。");
                    var normalized = NetworkFetchService.NormalizeAndValidateUrl(urlBox.Text.Trim());
                    await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, installationId, normalized, true);
                    await LoadPluginsAsync();
                }
                catch (Exception ex) { await ShowErrorDialog("URL 授权失败", ex.Message); }
            };
            var revoke = new Button { Content = "撤销全部 URL 授权" };
            revoke.Click += async (_, _) =>
            {
                try
                {
                    foreach (var url in await permissions.GetNetworkGrantsAsync(ExternalPrincipalTypes.Plugin, installationId))
                        await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, installationId, url, false);
                    await LoadPluginsAsync();
                }
                catch (Exception ex) { await ShowErrorDialog("撤销 URL 授权失败", ex.Message); }
            };
            row.Children.Add(authorize);
            row.Children.Add(revoke);
            panel.Children.Add(row);
            return panel;
        }

        private static string PluginStateText(PluginRuntimeInfo runtime) => runtime.State switch
        {
            PluginHostState.Starting => "正在启动",
            PluginHostState.Running => "运行中",
            PluginHostState.Unresponsive => "无响应",
            PluginHostState.Failed => "协议错误",
            _ when runtime.Plugin.Installation.Status == PluginInstallationStatuses.HashMismatch => "文件已变化，需要重新确认",
            _ when runtime.Plugin.Installation.Status == PluginInstallationStatuses.NeedsReconfirm => "需要重新确认",
            _ => "已停止",
        };
    }
}
