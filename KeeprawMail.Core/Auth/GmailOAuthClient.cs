using KeeprawMail.Core.Networking;

namespace KeeprawMail.Core.Auth;

/// <summary>
/// Gmail OAuth 2.0。协议流程完全共用 <see cref="LoopbackOAuthClient"/>；
/// 这里只保留 Google 的端点、scope 与同意页参数，避免复制一份登录/刷新实现。
/// </summary>
public sealed class GmailOAuthClient : ITokenRefresher, IInteractiveOAuthLogin
{
    private readonly LoopbackOAuthClient _inner;

    public GmailOAuthClient(GmailOAuthOptions options, Func<ProxyEndpoint, HttpClient> httpClientFactory, IBrowserLauncher browser, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _inner = new LoopbackOAuthClient(ToLoopbackOptions(options), httpClientFactory, browser, time);
    }

    internal static OAuthLoopbackOptions ToLoopbackOptions(GmailOAuthOptions options) => new()
    {
        ClientId = options.ClientId,
        ClientSecret = options.ClientSecret,
        AuthorizationEndpoint = options.AuthorizationEndpoint,
        TokenEndpoint = options.TokenEndpoint,
        UserInfoEndpoint = options.UserInfoEndpoint,
        Scopes = options.Scopes,
        LoginTimeout = options.LoginTimeout,
        ProviderKey = OAuthProviders.Google,
        ProviderDisplayName = "Google",
        LoopbackHost = "127.0.0.1",
        ExtraAuthorizationParameters = new Dictionary<string, string>
        {
            ["access_type"] = "offline",
            // 强制显示同意页，保证总能拿到 refresh_token（Google 仅在首次同意时返回）
            ["prompt"] = "consent",
        },
        IdentityMode = OAuthIdentityMode.UserInfoEndpoint,
        MissingRefreshTokenMessage = "Google 没有返回 Refresh Token。请在 Google 账号的“第三方应用访问权限”中移除本应用后重试。",
    };

    internal Uri BuildAuthorizationUrl(string redirectUri, string state, string codeChallenge, string? loginHint) =>
        _inner.BuildAuthorizationUrl(redirectUri, state, codeChallenge, loginHint);

    public Task<OAuthLoginResult> LoginAsync(ProxyEndpoint proxy, string? loginHint = null, CancellationToken cancellationToken = default) =>
        _inner.LoginAsync(proxy, loginHint, cancellationToken);

    public Task<TokenRefreshResult> RefreshAsync(string refreshToken, ProxyEndpoint proxy, CancellationToken cancellationToken) =>
        _inner.RefreshAsync(refreshToken, proxy, cancellationToken);
}
