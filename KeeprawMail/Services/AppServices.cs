using KeeprawMail.Core.Auth;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Plugins;
using KeeprawMail.Core.Storage;
using KeeprawMail.Models;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace KeeprawMail.Services
{
    /// <summary>
    /// 进程级共享服务（单例）。
    /// 所有 IMAP / SMTP / OAuth 请求都经由这里拿到同一个代理解析、网络工厂、凭据存储和 Token 管理器。
    /// </summary>
    public static class AppServices
    {
        private static readonly Lazy<ICredentialStore> LazyStore = new(() =>
            new ProtectedFileCredentialStore(ProtectedFileCredentialStore.DefaultDirectory, new DpapiSecretProtector()));

        private static readonly Lazy<NetworkClientFactory> LazyNetwork = new(() => new NetworkClientFactory());
        private static readonly Lazy<ProxyCredentialService> LazyProxyCredentials = new(() => new ProxyCredentialService(CredentialStore));

        private static readonly Lazy<GmailOAuthClient> LazyGmail = new(() =>
        {
            OAuthCredentials.EnsureConfigured();
            return new GmailOAuthClient(
                new GmailOAuthOptions
                {
                    ClientId = OAuthCredentials.ClientId,
                    ClientSecret = OAuthCredentials.ClientSecret.Length > 0 ? OAuthCredentials.ClientSecret : null,
                },
                Network.CreateHttpClient,
                new SystemBrowserLauncher());
        });

        private static readonly Lazy<MicrosoftOAuthClient> LazyMicrosoft = new(() =>
        {
            OAuthCredentials.EnsureMicrosoftConfigured();
            return new MicrosoftOAuthClient(
                new MicrosoftOAuthOptions
                {
                    ClientId = OAuthCredentials.MicrosoftClientId,
                    ClientSecret = OAuthCredentials.MicrosoftClientSecret.Length > 0 ? OAuthCredentials.MicrosoftClientSecret : null,
                },
                Network.CreateHttpClient,
                new SystemBrowserLauncher());
        });

        private static readonly Lazy<AccountSecretsService> LazySecrets = new(() =>
            new AccountSecretsService(CredentialStore, SelectRefresher));

        private static readonly Lazy<PluginHostManager> LazyPlugins = new(() =>
        {
            var db = new Data.DatabaseContext();
            return new PluginHostManager(
                db.ConnectionString,
                Data.AppPaths.Root,
                CredentialStore,
                Network,
                async ct =>
                {
                    var global = (await GetGlobalProxyAsync()).Global;
                    return global.IsDirect ? global : await ProxyCredentials.ApplyGlobalAsync(global);
                },
                async (accountId, ct) =>
                {
                    var account = (await db.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId)
                        ?? throw new InvalidOperationException("找不到插件请求使用的账号。");
                    return await ImapService.OpenSessionAsync(account, ct);
                },
                new PluginConfirmationPrompt());
        });

        /// <summary>DPAPI(CurrentUser) 加密的凭据存储。</summary>
        public static ICredentialStore CredentialStore => LazyStore.Value;

        public static NetworkClientFactory Network => LazyNetwork.Value;
        public static KeeprawMail.Core.Reading.RemoteImageFetcher RemoteImages { get; } = new(endpoint => Network.CreateHttpClient(endpoint));

        /// <summary>代理用户名 / 密码的凭据存储入口。</summary>
        public static ProxyCredentialService ProxyCredentials => LazyProxyCredentials.Value;

        /// <summary>未配置 Client ID 时访问会抛出带操作指引的异常。</summary>
        public static GmailOAuthClient Gmail => LazyGmail.Value;
        public static MicrosoftOAuthClient Microsoft => LazyMicrosoft.Value;

        /// <summary>
        /// 账号凭据服务（进程单例）：密码、OAuth Token、迁移、删除共用同一个存储；
        /// 其中的 TokenManager 是全应用唯一的 Token 管理服务（按账号加锁、刷新去重）。
        /// </summary>
        public static AccountSecretsService Secrets => LazySecrets.Value;

        /// <summary>唯一的 Token 管理服务。</summary>
        public static TokenManager Tokens => Secrets.Tokens;

        /// <summary>进程级插件宿主；插件只按需启动，不在应用启动时自动运行。</summary>
        public static PluginHostManager Plugins => LazyPlugins.Value;

        private static ITokenRefresher SelectRefresher(string? provider) => provider switch
        {
            null or "" or OAuthProviders.Google => Gmail, // 旧数据没有 provider 字段，全部是本任务之前的 Google 授权
            OAuthProviders.Microsoft => Microsoft,
            _ => throw new InvalidOperationException($"未知的 OAuth 服务商：{provider}"),
        };

        /// <summary>解析账号最终生效的代理（全局 + 账号继承/直连/覆盖），并补上凭据存储里的代理认证。</summary>
        public static async Task<ProxyEndpoint> ResolveProxyAsync(AccountProfile account)
        {
            var global = await GetGlobalProxyAsync();
            var accountSettings = AccountProxySettings.FromStored(account.ProxyType, account.ProxyHost, account.ProxyPort);
            var endpoint = ProxyResolver.Resolve(global, accountSettings);
            if (endpoint.IsDirect)
                return endpoint;
            return accountSettings.Mode == AccountProxyMode.Override
                ? await ProxyCredentials.ApplyAccountAsync(endpoint, account.Id)
                : await ProxyCredentials.ApplyGlobalAsync(endpoint);
        }

        /// <summary>
        /// 添加账号时的代理解析：账号还没有凭据记录，自定义代理的用户名/密码直接从表单传入；
        /// 继承全局时仍从凭据存储读取全局代理认证。
        /// </summary>
        public static async Task<ProxyEndpoint> ResolveProxyForNewAccountAsync(AccountProxySettings accountSettings, ProxyCredentials? unsavedAccountCredentials)
        {
            var global = await GetGlobalProxyAsync();
            var endpoint = ProxyResolver.Resolve(global, accountSettings);
            if (endpoint.IsDirect)
                return endpoint;
            return accountSettings.Mode == AccountProxyMode.Override
                ? ProxyCredentialService.Apply(endpoint, unsavedAccountCredentials)
                : await ProxyCredentials.ApplyGlobalAsync(endpoint);
        }

        public static async Task<ProxySettings> GetGlobalProxyAsync()
        {
            var settings = App.SettingsService ?? new SettingsService(new Data.DatabaseContext());
            return await settings.GetProxySettingsAsync();
        }

        /// <summary>
        /// 重新授权现有 OAuth 账号：浏览器登录 → 校验邮箱一致 → 新 Token 写入原 AccountId。
        /// 账号 ID、代理设置、本地邮件与草稿均保持不变。
        /// </summary>
        public static async Task ReauthorizeOAuthAsync(AccountProfile account, CancellationToken ct = default)
        {
            var proxy = await ResolveProxyAsync(account);
            var login = account.Provider == EmailProvider.Outlook ? (IInteractiveOAuthLogin)Microsoft : Gmail;
            await AccountReauthorizer.ReauthorizeAsync(login, Tokens, account.Id, account.Email, proxy, ct);
        }

        /// <summary>IMAP / SMTP 统一认证入口。</summary>
        public static async Task AuthenticateAsync(MailKit.IMailService client, AccountProfile account, ProxyEndpoint proxy, CancellationToken ct = default)
        {
            if (account.IsOAuth)
            {
                // 旧版本数据库里尚未迁移成功的 OAuth 账号：先把内存中的 Token 交给安全存储
                if (!string.IsNullOrEmpty(account.RefreshToken) && !await Tokens.HasTokensAsync(account.Id, ct))
                {
                    await Tokens.SaveAsync(account.Id,
                        new OAuthTokenSet(
                            account.RefreshToken!,
                            account.OAuthToken,
                            account.TokenExpiration,
                            account.Provider == EmailProvider.Outlook ? OAuthProviders.Microsoft : OAuthProviders.Google), ct);
                }
            }
            else if (account.CredentialUnreadable)
            {
                throw new MailKit.Security.AuthenticationException(
                    $"账号 {account.Email} 保存的密码无法在当前 Windows 用户下解密（可能更换了用户或重装了系统）。请删除该账号后重新添加。");
            }

            await MailAuthenticator.AuthenticateAsync(client, Tokens, account.Id, account.Email, account.IsOAuth, account.Password, proxy, ct);
        }
    }

    /// <summary>
    /// 用系统默认浏览器打开授权页。
    /// 外部浏览器使用它自己的（系统）代理设置，本应用的代理配置无法控制它。
    /// </summary>
    public sealed class SystemBrowserLauncher : IBrowserLauncher
    {
        public void Open(Uri url) => Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
    }
}
