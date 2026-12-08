using KeeprawMail.Core.Plugins;
using KeeprawMail.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace KeeprawMail.Views
{
    public sealed partial class MailPage
    {
        private string? _activePluginInstallationId;
        private string? _activePluginPanelId;

        private void InitializePluginUi()
        {
            Services.AppServices.Plugins.PanelContentReceived += OnPluginPanelContentReceived;
            Services.AppServices.Plugins.Changed += OnPluginHostsChanged;
        }

        private void UninitializePluginUi()
        {
            Services.AppServices.Plugins.PanelContentReceived -= OnPluginPanelContentReceived;
            Services.AppServices.Plugins.Changed -= OnPluginHostsChanged;
        }

        /// <summary>阅读页插件按钮。按钮事件只带邮件 id；插件要读正文仍需 mail.body.read 授权。</summary>
        private async Task AddReadingPluginBarAsync(EmailMessage email, Grid host)
        {
            var plugins = await EnabledPluginsWithUiAsync();
            var buttons = plugins.SelectMany(p => p.Plugin.Manifest.ReadingButtons.Select(b => (Plugin: p, Button: b))).ToList();
            if (buttons.Count == 0) return;
            var bar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(8),
                Padding = new Thickness(6),
                Background = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemControlBackgroundChromeMediumLowBrush"],
            };
            foreach (var item in buttons)
            {
                var button = new Button { Content = item.Button.Title, Padding = new Thickness(10, 4, 10, 4) };
                button.Click += async (_, _) => await InvokeReadingPluginAsync(item.Plugin, item.Button, email);
                bar.Children.Add(button);
            }
            host.Children.Add(bar);
        }

        private async Task InvokeReadingPluginAsync(PluginRuntimeInfo runtime, PluginUiButton button, EmailMessage email)
        {
            try
            {
                var host = await Services.AppServices.Plugins.StartOnDemandAsync(runtime.Plugin.Installation.Id);
                if (!string.IsNullOrEmpty(button.Panel))
                    OpenPluginPanel(runtime.Plugin.Installation.Id, button.Panel, PanelTitle(runtime.Plugin.Manifest, button.Panel));
                await host.NotifyReadingButtonAsync(button.Id, email.Id, button.Panel);
                if (!string.IsNullOrEmpty(button.Panel))
                {
                    await host.NotifyPanelOpenedAsync(button.Panel, email.Id);
                }
                else
                {
                    ViewModel.StatusMessage = runtime.Plugin.Manifest.Name + " 已开始处理。";
                }
            }
            catch (Exception ex)
            {
                if (_activePluginInstallationId == runtime.Plugin.Installation.Id && _activePluginPanelId == button.Panel)
                {
                    PluginPanelContent.Children.Clear();
                    PluginPanelContent.Children.Add(new TextBlock { Text = "插件操作失败：" + ex.Message, TextWrapping = TextWrapping.Wrap });
                }
                ViewModel.StatusMessage = $"插件操作失败：{ex.Message}";
            }
        }

        /// <summary>写信页按钮。只有清单声明 readsComposeContext 的按钮，点击这一次才读取当前草稿快照。</summary>
        private async Task AddComposePluginBarAsync(WebView2 webView, Grid tabContent)
        {
            var plugins = await EnabledPluginsWithUiAsync();
            var buttons = plugins.SelectMany(p => p.Plugin.Manifest.ComposeButtons.Select(b => (Plugin: p, Button: b))).ToList();
            if (buttons.Count == 0) return;
            var bar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(8),
                Padding = new Thickness(6),
                Background = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemControlBackgroundChromeMediumLowBrush"],
            };
            foreach (var item in buttons)
            {
                var button = new Button { Content = item.Button.Title, Padding = new Thickness(10, 4, 10, 4) };
                button.Click += async (_, _) => await InvokeComposePluginAsync(item.Plugin, item.Button, webView);
                bar.Children.Add(button);
            }
            Grid.SetRow(bar, 0);
            tabContent.Children.Add(bar);
        }

        private async Task InvokeComposePluginAsync(PluginRuntimeInfo runtime, PluginUiButton button, WebView2 webView)
        {
            try
            {
                JsonObject? snapshot = null;
                if (button.ReadsComposeContext) snapshot = await ReadComposeSnapshotAsync(webView);
                var host = await Services.AppServices.Plugins.StartOnDemandAsync(runtime.Plugin.Installation.Id);
                if (!string.IsNullOrEmpty(button.Panel))
                    OpenPluginPanel(runtime.Plugin.Installation.Id, button.Panel, PanelTitle(runtime.Plugin.Manifest, button.Panel));
                await host.NotifyComposeButtonAsync(button.Id, button.Panel, snapshot);
                if (!string.IsNullOrEmpty(button.Panel))
                {
                    await host.NotifyPanelOpenedAsync(button.Panel, null);
                }
                else
                {
                    ViewModel.StatusMessage = runtime.Plugin.Manifest.Name + " 已开始处理。";
                }
            }
            catch (Exception ex)
            {
                if (_activePluginInstallationId == runtime.Plugin.Installation.Id && _activePluginPanelId == button.Panel)
                {
                    PluginPanelContent.Children.Clear();
                    PluginPanelContent.Children.Add(new TextBlock { Text = "插件操作失败：" + ex.Message, TextWrapping = TextWrapping.Wrap });
                }
                ViewModel.StatusMessage = $"插件操作失败：{ex.Message}";
            }
        }

        private static async Task<JsonObject> ReadComposeSnapshotAsync(WebView2 webView)
        {
            var outer = await webView.ExecuteScriptAsync("JSON.stringify(getContent())");
            var encoded = JsonNode.Parse(outer)?.GetValue<string>() ?? throw new InvalidOperationException("写信编辑器没有返回草稿快照。");
            if (JsonNode.Parse(encoded) is not JsonObject content) throw new InvalidOperationException("写信编辑器返回了无效草稿快照。");
            var attachments = new JsonArray();
            if (content["attachments"] is JsonArray array)
            {
                foreach (var item in array.OfType<JsonObject>())
                {
                    attachments.Add((JsonNode)new JsonObject
                    {
                        ["name"] = item["name"]?.GetValue<string>() ?? "",
                        ["type"] = item["type"]?.GetValue<string>() ?? "",
                    });
                }
            }
            return new JsonObject
            {
                ["to"] = content["to"]?.GetValue<string>() ?? "",
                ["cc"] = content["cc"]?.GetValue<string>() ?? "",
                ["bcc"] = content["bcc"]?.GetValue<string>() ?? "",
                ["subject"] = content["subject"]?.GetValue<string>() ?? "",
                ["bodyHtml"] = content["body"]?.GetValue<string>() ?? "",
                ["attachments"] = attachments,
            };
        }

        /// <summary>邮件列表右键菜单：只带选中的邮件 id，不带正文。</summary>
        private async void EmailListView_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
        {
            var source = e.OriginalSource as FrameworkElement;
            var email = source?.DataContext as EmailMessage;
            var selected = SelectedEmails();
            if (email != null && !selected.Any(x => x.Id == email.Id)) selected = new List<EmailMessage> { email };
            if (selected.Count == 0) return;
            var plugins = await EnabledPluginsWithUiAsync();
            var menuItems = plugins.SelectMany(p => p.Plugin.Manifest.ContextMenus.Select(m => (Plugin: p, Menu: m))).ToList();
            if (menuItems.Count == 0) return;
            var flyout = new MenuFlyout();
            foreach (var item in menuItems)
            {
                var menuItem = new MenuFlyoutItem { Text = item.Plugin.Plugin.Manifest.Name + "：" + item.Menu.Title };
                var ids = selected.Select(x => x.Id).ToList();
                menuItem.Click += async (_, _) =>
                {
                    try
                    {
                        var host = await Services.AppServices.Plugins.StartOnDemandAsync(item.Plugin.Plugin.Installation.Id);
                        await host.NotifyContextMenuAsync(item.Menu.Id, ids);
                    }
                    catch (Exception ex)
                    {
                        ViewModel.StatusMessage = $"插件菜单失败：{ex.Message}";
                    }
                };
                flyout.Items.Add(menuItem);
            }
            flyout.ShowAt(EmailListView, e.GetPosition(EmailListView));
            e.Handled = true;
        }

        private async Task<IReadOnlyList<PluginRuntimeInfo>> EnabledPluginsWithUiAsync()
        {
            try
            {
                return (await Services.AppServices.Plugins.ListAsync()).Where(x => x.PrincipalEnabled).ToList();
            }
            catch (Exception ex)
            {
                ViewModel.StatusMessage = "读取插件列表失败：" + ex.Message;
                return Array.Empty<PluginRuntimeInfo>();
            }
        }

        private void OpenPluginPanel(string installationId, string panelId, string title)
        {
            _activePluginInstallationId = installationId;
            _activePluginPanelId = panelId;
            PluginPanelTitle.Text = title;
            PluginPanelContent.Children.Clear();
            PluginPanelContent.Children.Add(new TextBlock { Text = "等待插件返回内容…", TextWrapping = TextWrapping.Wrap });
            PluginSidePanel.Visibility = Visibility.Visible;
        }

        private void PluginPanelCloseButton_Click(object sender, RoutedEventArgs e)
        {
            PluginSidePanel.Visibility = Visibility.Collapsed;
            _activePluginInstallationId = null;
            _activePluginPanelId = null;
            PluginPanelContent.Children.Clear();
        }

        private void OnPluginPanelContentReceived(string installationId, string panelId, JsonObject content)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_activePluginInstallationId != installationId || _activePluginPanelId != panelId) return;
                RenderPluginPanel(content);
            });
        }

        private void OnPluginHostsChanged()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_activePluginInstallationId == null || PluginSidePanel.Visibility != Visibility.Visible) return;
                var host = Services.AppServices.Plugins.GetHost(_activePluginInstallationId);
                if (host is { State: PluginHostState.Running or PluginHostState.Unresponsive }) return;
                PluginPanelContent.Children.Clear();
                PluginPanelContent.Children.Add(new TextBlock
                {
                    Text = "插件已停止。" + (host?.LastError is { Length: > 0 } error ? "\n" + error : ""),
                    TextWrapping = TextWrapping.Wrap,
                });
            });
        }

        private void RenderPluginPanel(JsonObject content)
        {
            PluginPanelContent.Children.Clear();
            if (content["blocks"] is not JsonArray blocks) return;
            foreach (var node in blocks)
            {
                if (node is not JsonObject block) continue;
                var type = block["type"]?.GetValue<string>();
                switch (type)
                {
                    case "heading":
                        PluginPanelContent.Children.Add(new TextBlock { Text = block["text"]?.GetValue<string>() ?? "", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                        break;
                    case "text":
                        PluginPanelContent.Children.Add(new TextBlock { Text = block["text"]?.GetValue<string>() ?? "", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                        break;
                    case "status":
                        PluginPanelContent.Children.Add(new TextBlock { Text = block["text"]?.GetValue<string>() ?? "", TextWrapping = TextWrapping.Wrap, Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemControlForegroundBaseMediumBrush"] });
                        break;
                    case "progress":
                        var progress = new ProgressBar { Minimum = 0, Maximum = 1, Value = block["value"]?.GetValue<double>() ?? 0 };
                        PluginPanelContent.Children.Add(new TextBlock { Text = block["text"]?.GetValue<string>() ?? "", TextWrapping = TextWrapping.Wrap });
                        PluginPanelContent.Children.Add(progress);
                        break;
                    case "button":
                        var button = new Button { Content = block["title"]?.GetValue<string>() ?? "按钮", HorizontalAlignment = HorizontalAlignment.Left };
                        var buttonId = block["id"]?.GetValue<string>() ?? "";
                        button.Click += async (_, _) =>
                        {
                            try
                            {
                                if (_activePluginInstallationId == null || _activePluginPanelId == null) return;
                                var host = Services.AppServices.Plugins.GetHost(_activePluginInstallationId);
                                if (host != null) await host.NotifyPanelButtonAsync(_activePluginPanelId, buttonId);
                            }
                            catch (Exception ex) { ViewModel.StatusMessage = "插件面板按钮失败：" + ex.Message; }
                        };
                        PluginPanelContent.Children.Add(button);
                        break;
                    case "separator":
                        PluginPanelContent.Children.Add(new Border { Height = 1, Background = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["SystemControlForegroundBaseLowBrush"] });
                        break;
                }
            }
            if (PluginPanelContent.Children.Count == 0)
                PluginPanelContent.Children.Add(new TextBlock { Text = "插件返回了空面板。", TextWrapping = TextWrapping.Wrap });
        }

        private static string PanelTitle(PluginManifest manifest, string? panelId) =>
            manifest.Panels.FirstOrDefault(x => x.Id == panelId)?.Title ?? manifest.Name;
    }
}
