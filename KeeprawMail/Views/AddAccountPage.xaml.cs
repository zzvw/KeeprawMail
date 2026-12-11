using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using KeeprawMail.Core.Networking;
using KeeprawMail.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace KeeprawMail.Views
{
    public sealed partial class AddAccountPage : Page
    {
        // 预置的邮箱服务商配置
        private static readonly Dictionary<string, (string imap, int imapPort, string smtp, int smtpPort)> ProviderConfigs = new()
        {
            ["Gmail"] = ("imap.gmail.com", 993, "smtp.gmail.com", 587),
            ["Outlook"] = ("outlook.office365.com", 993, "smtp.office365.com", 587),
            ["QQ"] = ("imap.qq.com", 993, "smtp.qq.com", 465),
            ["Netease163"] = ("imap.163.com", 993, "smtp.163.com", 465),
            ["Netease126"] = ("imap.126.com", 993, "smtp.126.com", 465),
            ["iCloud"] = ("imap.mail.me.com", 993, "smtp.mail.me.com", 587),
            ["Yahoo"] = ("imap.mail.yahoo.com", 993, "smtp.mail.yahoo.com", 465),
            ["Yandex"] = ("imap.yandex.com", 993, "smtp.yandex.com", 465),
            ["Sina"] = ("imap.sina.com", 993, "smtp.sina.com", 465)
        };

        private readonly Data.DatabaseContext _dbContext;

        public AddAccountPage()
        {
            this.InitializeComponent();
            _dbContext = new Data.DatabaseContext();
        }

        /// <summary>选中某种邮箱后，怎么拿到要填的那串密码：标题、步骤、要打开的网页。</summary>
        private sealed record SignInHelp(string PasswordHeader, string Title, string[] Steps, (string Text, string Url)[] Links);

        private static readonly Dictionary<string, SignInHelp> SignInHelps = new()
        {
            ["QQ"] = new("授权码", "QQ 邮箱要填“授权码”，不是 QQ 密码",
                new[]
                {
                    "1. 用浏览器打开 QQ 邮箱网页版并登录。",
                    "2. 点 设置 → 账号，找到“IMAP/SMTP 服务”，点“开启”。",
                    "3. 按提示用手机验证后会得到一串授权码，粘贴到上面。",
                },
                new[] { ("打开 QQ 邮箱网页版", "https://mail.qq.com/") }),
            ["Netease163"] = new("授权码", "163 邮箱要填“授权码”，不是登录密码",
                new[]
                {
                    "1. 用浏览器打开 163 邮箱网页版并登录。",
                    "2. 点 设置 → POP3/SMTP/IMAP，开启“IMAP/SMTP 服务”。",
                    "3. 按提示用手机验证后会得到一串授权码，粘贴到上面。",
                },
                new[] { ("打开 163 邮箱网页版", "https://mail.163.com/") }),
            ["Netease126"] = new("授权码", "126 邮箱要填“授权码”，不是登录密码",
                new[]
                {
                    "1. 用浏览器打开 126 邮箱网页版并登录。",
                    "2. 点 设置 → POP3/SMTP/IMAP，开启“IMAP/SMTP 服务”。",
                    "3. 按提示用手机验证后会得到一串授权码，粘贴到上面。",
                },
                new[] { ("打开 126 邮箱网页版", "https://mail.126.com/") }),
            ["Gmail"] = new("应用专用密码（16 个字母）", "Gmail 要填“应用专用密码”，不是 Google 账号密码",
                new[]
                {
                    "1. 给 Google 账号开启“两步验证”。已经开了就跳过。",
                    "2. 打开“应用专用密码”页面，名字随便填（比如 Keepraw Mail），点“创建”。",
                    "3. 把页面上出现的 16 个字母粘贴到上面，带不带空格都可以。",
                },
                new[]
                {
                    ("第 1 步：开启两步验证", "https://myaccount.google.com/signinoptions/two-step-verification"),
                    ("第 2 步：创建应用专用密码", "https://myaccount.google.com/apppasswords"),
                }),
            ["iCloud"] = new("App 专用密码", "iCloud 要填“App 专用密码”，不是 Apple 账户密码",
                new[]
                {
                    "1. 用浏览器打开 Apple 账户网站并登录。",
                    "2. 点 登录与安全 → App 专用密码，新建一个。",
                    "3. 把生成的密码粘贴到上面。",
                },
                new[] { ("打开 Apple 账户网站", "https://account.apple.com/") }),
            ["Yahoo"] = new("应用密码", "Yahoo 要填“应用密码”，不是登录密码",
                new[]
                {
                    "1. 用浏览器打开 Yahoo 账号安全页面并登录。",
                    "2. 点“生成应用密码”，名字随便填。",
                    "3. 把生成的密码粘贴到上面。",
                },
                new[] { ("打开 Yahoo 账号安全页面", "https://login.yahoo.com/account/security") }),
        };

        /// <summary>
        /// 选了哪种邮箱，就只显示这种邮箱要填的东西：
        /// Outlook 只能网页登录；Gmail 默认填应用专用密码，配置了 Google 登录凭据时才多一个“使用 Google 登录”；
        /// 其余都是邮箱地址加密码 / 授权码。服务器和代理收在“高级设置”里，只有“其他邮箱”默认展开。
        /// </summary>
        private void ProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ProviderComboBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;

            var isOutlook = tag == "Outlook";
            var webLogin = isOutlook
                ? KeeprawMail.Services.OAuthCredentials.IsMicrosoftConfigured
                : tag == "Gmail" && KeeprawMail.Services.OAuthCredentials.IsConfigured;
            var unavailable = isOutlook && !webLogin;

            SignInCard.Visibility = Visibility.Visible;
            AdvancedExpander.Visibility = unavailable ? Visibility.Collapsed : Visibility.Visible;
            AdvancedExpander.IsExpanded = tag == "Custom";
            AdvancedTitle.Text = tag == "Custom" ? "服务器和代理" : "高级设置";
            AdvancedCaption.Text = tag == "Custom" ? "收信、发信服务器必须填。" : "服务器地址已经自动填好；需要改服务器或单独设代理时再点开。";

            UnavailableText.Text = "Outlook 邮箱只能用 Microsoft 网页登录，这个版本还没有配置好，暂时不能添加。";
            UnavailableText.Visibility = unavailable ? Visibility.Visible : Visibility.Collapsed;
            EmailTextBox.Visibility = unavailable ? Visibility.Collapsed : Visibility.Visible;
            EmailTextBox.Header = isOutlook ? "邮箱地址（可以不填）" : "邮箱地址";

            PasswordPanel.Visibility = isOutlook ? Visibility.Collapsed : Visibility.Visible;
            SaveButton.Visibility = isOutlook ? Visibility.Collapsed : Visibility.Visible;

            var hasHelp = SignInHelps.TryGetValue(tag, out var help);
            PasswordBox.Header = hasHelp ? help!.PasswordHeader : "密码";
            PasswordCaption.Text = hasHelp
                ? "加密保存在这台电脑上。"
                : "加密保存在这台电脑上。有些邮箱要先在网页版的设置里开启 IMAP，并且要填单独的“授权码”或“应用密码”，而不是登录密码。";
            HelpPanel.Visibility = hasHelp ? Visibility.Visible : Visibility.Collapsed;
            HelpSteps.Children.Clear();
            HelpLinks.Children.Clear();
            if (hasHelp)
            {
                HelpTitle.Text = help!.Title;
                foreach (var step in help.Steps)
                    HelpSteps.Children.Add(new TextBlock
                    {
                        Text = step,
                        Style = (Style)Application.Current.Resources["KrCaptionStyle"],
                        TextWrapping = TextWrapping.Wrap,
                    });
                foreach (var (text, url) in help.Links)
                    HelpLinks.Children.Add(new HyperlinkButton
                    {
                        Content = text,
                        NavigateUri = new Uri(url),
                        Padding = new Thickness(0, 4, 0, 4),
                    });
            }

            OAuthPanel.Visibility = webLogin ? Visibility.Visible : Visibility.Collapsed;
            OAuthLoginButton.Content = isOutlook ? "使用 Microsoft 登录" : "使用 Google 登录";
            OAuthLoginButton.Style = (Style)Application.Current.Resources[isOutlook ? "KrPrimaryButtonStyle" : "KrButtonStyle"];
            OAuthCaption.Text = isOutlook
                ? "点下面的按钮，会在浏览器里打开 Microsoft 的登录页面，登录完自动回到这里。"
                : "也可以不填密码，直接在浏览器里登录 Google：";

            // “其他邮箱”没有预置服务器：清空，不留上一个选项填进去的地址
            (string imap, int imapPort, string smtp, int smtpPort) config = ProviderConfigs.TryGetValue(tag, out var known) ? known : ("", 993, "", 465);
            ImapServerTextBox.Text = config.imap;
            ImapPortNumberBox.Value = config.imapPort;
            SmtpServerTextBox.Text = config.smtp;
            SmtpPortNumberBox.Value = config.smtpPort;
        }

        /// <summary>
        /// 邮箱地址输入改变事件（自动识别服务商）
        /// </summary>
        private void EmailTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var email = EmailTextBox.Text.ToLower();
            
            if (email.EndsWith("@gmail.com"))
                SelectProvider("Gmail");
            else if (email.EndsWith("@outlook.com") || email.EndsWith("@hotmail.com") || email.EndsWith("@live.com") || email.EndsWith("@msn.com"))
                SelectProvider("Outlook");
            else if (email.EndsWith("@qq.com"))
                SelectProvider("QQ");
            else if (email.EndsWith("@163.com"))
                SelectProvider("Netease163");
            else if (email.EndsWith("@126.com"))
                SelectProvider("Netease126");
            else if (email.EndsWith("@icloud.com") || email.EndsWith("@me.com"))
                SelectProvider("iCloud");
            else if (email.EndsWith("@yahoo.com"))
                SelectProvider("Yahoo");
            else if (email.EndsWith("@yandex.com"))
                SelectProvider("Yandex");
            else if (email.EndsWith("@sina.com"))
                SelectProvider("Sina");
        }

        private void SelectProvider(string providerTag)
        {
            foreach (ComboBoxItem item in ProviderComboBox.Items)
            {
                if (item.Tag as string == providerTag)
                {
                    ProviderComboBox.SelectedItem = item;
                    break;
                }
            }
        }

        /// <summary>只有自己填代理（HTTP / SOCKS5）时才显示地址、端口这些输入框。</summary>
        private void AccountProxyType_Changed(object sender, SelectionChangedEventArgs e)
        {
            // 页面还在加载时这个事件就会来一次，那时输入框还没建好
            if (AccountProxyFields == null) return;
            var tag = (AccountProxyTypeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            AccountProxyFields.Visibility = tag is "HTTP" or "SOCKS5" ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 保存按钮点击事件
        /// </summary>
        private async void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            // 验证输入
            if (string.IsNullOrWhiteSpace(EmailTextBox.Text))
            {
                await ShowErrorDialog("请输入邮箱地址");
                return;
            }

            var selectedProviderTag = (ProviderComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Custom";
            if (string.IsNullOrWhiteSpace(PasswordBox.Password))
            {
                await ShowErrorDialog($"请输入{PasswordBox.Header}");
                return;
            }

            if (string.IsNullOrWhiteSpace(ImapServerTextBox.Text) || string.IsNullOrWhiteSpace(SmtpServerTextBox.Text))
            {
                AdvancedExpander.IsExpanded = true;
                await ShowErrorDialog("请填写收信和发信服务器");
                return;
            }

            try
            {
                // 检查邮箱是否已存在
                var existingAccounts = await _dbContext.GetAccountsAsync();
                if (existingAccounts.Any(a => a.Email.Equals(EmailTextBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    await ShowErrorDialog("该邮箱账号已存在，请勿重复添加");
                    return;
                }

                // 创建账号对象
                var providerTag = selectedProviderTag;
                
                var account = new AccountProfile
                {
                    Id = Guid.NewGuid().ToString(),
                    Email = EmailTextBox.Text.Trim(),
                    Provider = ParseProvider(providerTag),
                    ImapServer = ImapServerTextBox.Text.Trim(),
                    ImapPort = (int)ImapPortNumberBox.Value,
                    SmtpServer = SmtpServerTextBox.Text.Trim(),
                    SmtpPort = (int)SmtpPortNumberBox.Value,
                    AuthType = KeeprawMail.Core.Storage.AccountAuthTypes.Password,
                    // Google 页面上的应用专用密码每 4 个字母带一个空格，粘贴过来时去掉
                    Password = providerTag == "Gmail" ? PasswordBox.Password.Replace(" ", "") : PasswordBox.Password
                };

                // 处理代理配置
                var accountProxy = BuildAccountProxySettings();
                var proxyCredentials = BuildAccountProxyCredentials();
                if (!ValidateProxyCredentials(accountProxy, proxyCredentials, out var proxyError))
                {
                    await ShowErrorDialog(proxyError);
                    return;
                }
                ApplyProxySettings(account, accountProxy);

                // 保存（密码和代理密码进入安全存储）
                await _dbContext.SaveAccountAsync(account);
                if (accountProxy.Mode == KeeprawMail.Core.Networking.AccountProxyMode.Override)
                    await KeeprawMail.Services.AppServices.ProxyCredentials.SaveAccountAsync(account.Id, proxyCredentials);

                FinishAdd(account);
            }
            catch (Exception ex)
            {
                await ShowErrorDialog($"保存失败：{ex.Message}");
            }
        }

        /// <summary>账号存好后回到上一页并马上收一次信：账号和文件夹立刻出现在左边，连不上的原因显示在状态栏。</summary>
        private async void FinishAdd(AccountProfile account)
        {
            if (Frame.CanGoBack) Frame.GoBack();
            await App.MainViewModel.SyncSingleAccountAsync(account.Id);
        }

        /// <summary>
        /// 正在进行的 OAuth 登录（用于取消）。
        /// </summary>
        private System.Threading.CancellationTokenSource? _loginCts;

        /// <summary>
        /// OAuth 登录按钮点击事件。
        /// 浏览器授权由系统默认浏览器完成（浏览器使用它自己的代理设置）；
        /// Token 交换与用户信息请求走本页选择的代理（继承全局 / 直连 / 自定义）。
        /// </summary>
        private async void OAuthLoginButton_Click(object sender, RoutedEventArgs e)
        {
            if (_loginCts != null)
            {
                return; // 已在登录中
            }

            _loginCts = new System.Threading.CancellationTokenSource();
            OAuthLoginButton.IsEnabled = false;
            try
            {
                var selectedProvider = (ProviderComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Custom";
                var isMicrosoft = selectedProvider == "Outlook";

                // 1. 账号代理设置（GLOBAL 为真正的继承，不再拷贝快照）；自定义代理认证先只在内存中使用
                var accountProxy = BuildAccountProxySettings();
                var proxyCredentials = BuildAccountProxyCredentials();
                if (!ValidateProxyCredentials(accountProxy, proxyCredentials, out var proxyError))
                {
                    await ShowErrorDialog(proxyError);
                    return;
                }
                var effectiveProxy = await KeeprawMail.Services.AppServices.ResolveProxyForNewAccountAsync(accountProxy, proxyCredentials);

                // 2. 浏览器授权 + Token 交换
                var oauthService = new KeeprawMail.Services.OAuthService();
                var loginHint = string.IsNullOrWhiteSpace(EmailTextBox.Text) ? null : EmailTextBox.Text.Trim();
                var login = isMicrosoft
                    ? await oauthService.LoginMicrosoftAsync(effectiveProxy, loginHint, _loginCts.Token)
                    : await oauthService.LoginGmailAsync(effectiveProxy, loginHint, cancellationToken: _loginCts.Token);

                // 3. 检查是否已存在
                var existingAccounts = await _dbContext.GetAccountsAsync();
                var existing = existingAccounts.FirstOrDefault(a => a.Email.Equals(login.Email, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    var expectedProvider = isMicrosoft ? EmailProvider.Outlook : EmailProvider.Gmail;
                    if (existing.Provider != expectedProvider)
                    {
                        await ShowErrorDialog("该邮箱账号已存在");
                        return;
                    }

                    // 已存在的 OAuth 账号：这是一次重新授权。授权返回的邮箱与该账号一致（上面按邮箱匹配），
                    // 新 Token 写入原 AccountId；账号 ID、代理设置、本地邮件与草稿保持不变。
                    await KeeprawMail.Services.AppServices.Tokens.SaveAsync(existing.Id, login.Tokens);
                    if (!existing.IsOAuth)
                    {
                        existing.AuthType = KeeprawMail.Core.Storage.AccountAuthTypes.OAuth2;
                        await _dbContext.SaveAccountAsync(existing);
                    }
                    await ShowInfoDialog("已重新授权", $"该 {(isMicrosoft ? "Outlook" : "Gmail")} 账号已存在，已用本次授权更新它的登录凭据（账号、代理设置和本地邮件均保留）。");
                    if (Frame.CanGoBack)
                    {
                        Frame.GoBack();
                    }
                    return;
                }

                // 4. 保存：Token 交给安全存储，数据库只存非敏感信息
                var account = new AccountProfile
                {
                    Id = Guid.NewGuid().ToString(),
                    Email = login.Email,
                    Provider = isMicrosoft ? EmailProvider.Outlook : EmailProvider.Gmail,
                    ImapServer = isMicrosoft ? "outlook.office365.com" : "imap.gmail.com",
                    ImapPort = 993,
                    SmtpServer = isMicrosoft ? "smtp.office365.com" : "smtp.gmail.com",
                    SmtpPort = 587,
                    AuthType = KeeprawMail.Core.Storage.AccountAuthTypes.OAuth2,
                    OAuthToken = login.Tokens.AccessToken,
                    RefreshToken = login.Tokens.RefreshToken,
                    TokenExpiration = login.Tokens.AccessTokenExpiresAt,
                };
                ApplyProxySettings(account, accountProxy);

                await _dbContext.SaveAccountAsync(account);
                if (accountProxy.Mode == KeeprawMail.Core.Networking.AccountProxyMode.Override)
                    await KeeprawMail.Services.AppServices.ProxyCredentials.SaveAccountAsync(account.Id, proxyCredentials);

                FinishAdd(account);
            }
            catch (OperationCanceledException)
            {
                // 用户点了取消/返回，静默结束
            }
            catch (KeeprawMail.Core.Auth.OAuthUserCancelledException ex)
            {
                await ShowErrorDialog(ex.Message);
            }
            catch (Exception ex)
            {
                await ShowErrorDialog($"登录失败：{ex.Message}");
            }
            finally
            {
                _loginCts?.Dispose();
                _loginCts = null;
                OAuthLoginButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// 取消按钮点击事件
        /// </summary>
        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            _loginCts?.Cancel();
            if (Frame.CanGoBack)
            {
                Frame.GoBack();
            }
        }

        private EmailProvider ParseProvider(string tag)
        {
            return tag switch
            {
                "Gmail" => EmailProvider.Gmail,
                "Outlook" => EmailProvider.Outlook,
                "QQ" => EmailProvider.QQ,
                "Netease163" => EmailProvider.Netease163,
                "Netease126" => EmailProvider.Netease126,
                "iCloud" => EmailProvider.iCloud,
                "Yahoo" => EmailProvider.Yahoo,
                "Yandex" => EmailProvider.Yandex,
                "Sina" => EmailProvider.Sina,
                _ => EmailProvider.Custom
            };
        }

        private async System.Threading.Tasks.Task ShowInfoDialog(string title, string message)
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

        private async System.Threading.Tasks.Task ShowErrorDialog(string message)
        {
            var dialog = new ContentDialog
            {
                Title = "没有添加成功",
                Content = message,
                CloseButtonText = "确定",
                XamlRoot = this.Content.XamlRoot,
                RequestedTheme = ActualTheme,
            };
            await dialog.ShowAsync();
        }

        /// <summary>
        /// 读取本页的账号代理选择。
        /// GLOBAL = 继承全局（全局改了账号跟着变）；NONE = 强制直连；HTTP / SOCKS5 = 覆盖全局。
        /// </summary>
        private AccountProxySettings BuildAccountProxySettings()
        {
            var selectedProxyItem = AccountProxyTypeComboBox.SelectedItem as ComboBoxItem;
            var tag = selectedProxyItem?.Tag as string ?? AccountProxySettings.StoredInherit;
            var settings = AccountProxySettings.FromStored(tag, AccountProxyHostTextBox.Text, (int)AccountProxyPortNumberBox.Value);
            settings.Override?.Validate();
            return settings;
        }

        private ProxyCredentials? BuildAccountProxyCredentials()
        {
            if (AccountProxyUsernameTextBox == null || AccountProxyPasswordBox == null)
                return null;
            return new ProxyCredentials(AccountProxyUsernameTextBox.Text.Trim(), AccountProxyPasswordBox.Password);
        }

        private static bool ValidateProxyCredentials(AccountProxySettings settings, ProxyCredentials? credentials, out string error)
        {
            error = string.Empty;
            if (settings.Mode == AccountProxyMode.Override && credentials is { Password.Length: > 0 } && credentials.Username.Length == 0)
            {
                error = "填写代理密码时必须同时填写代理用户名";
                return false;
            }
            return true;
        }

        private static void ApplyProxySettings(AccountProfile account, AccountProxySettings settings)
        {
            account.ProxyType = settings.StoredType;
            account.ProxyHost = settings.Override?.Host ?? string.Empty;
            account.ProxyPort = settings.Override?.Port ?? 0;
        }
    }
}
