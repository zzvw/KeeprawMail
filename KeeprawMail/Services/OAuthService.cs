using KeeprawMail.Core.Auth;
using KeeprawMail.Core.Networking;
using System.Threading;
using System.Threading.Tasks;

namespace KeeprawMail.Services
{
    /// <summary>
    /// OAuth2 登录入口（界面层使用）。浏览器本身是否走代理由浏览器/系统代理设置决定；
    /// Token 交换与身份确认请求走账号的生效代理。Token 刷新统一由 AppServices.Tokens 负责。
    /// </summary>
    public class OAuthService
    {
        public Task<OAuthLoginResult> LoginGmailAsync(ProxyEndpoint proxy, string? loginHint = null, CancellationToken cancellationToken = default)
        {
            OAuthCredentials.EnsureConfigured();
            return AppServices.Gmail.LoginAsync(proxy, loginHint, cancellationToken);
        }

        public Task<OAuthLoginResult> LoginMicrosoftAsync(ProxyEndpoint proxy, string? loginHint = null, CancellationToken cancellationToken = default)
        {
            OAuthCredentials.EnsureMicrosoftConfigured();
            return AppServices.Microsoft.LoginAsync(proxy, loginHint, cancellationToken);
        }
    }
}
