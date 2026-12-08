using KeeprawMail.Core.Networking;

namespace KeeprawMail.Core.Auth;

/// <summary>
/// Microsoft / Outlook / Hotmail / Microsoft 365 OAuth 登录。
/// 与 Gmail 共用 LoopbackOAuthClient；这里只有 Microsoft 的端点、scope、localhost 回调和 id_token 身份提取配置。
/// </summary>
public sealed class MicrosoftOAuthClient : ITokenRefresher, IInteractiveOAuthLogin
{
    private readonly LoopbackOAuthClient _inner;

    public MicrosoftOAuthClient(MicrosoftOAuthOptions options, Func<ProxyEndpoint, HttpClient> httpClientFactory, IBrowserLauncher browser, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _inner = new LoopbackOAuthClient(ToLoopbackOptions(options), httpClientFactory, browser, time);
    }

    internal static OAuthLoopbackOptions ToLoopbackOptions(MicrosoftOAuthOptions options) => new()
    {
        ClientId = options.ClientId,
        ClientSecret = options.ClientSecret,
        AuthorizationEndpoint = options.AuthorizationEndpoint,
        TokenEndpoint = options.TokenEndpoint,
        UserInfoEndpoint = null,
        Scopes = options.Scopes,
        LoginTimeout = options.LoginTimeout,
        ProviderKey = OAuthProviders.Microsoft,
        ProviderDisplayName = "Microsoft",
        // Microsoft 桌面应用注册值是 http://localhost；回环端口可按 OAuth loopback 规则变化。
        LoopbackHost = options.LoopbackHost,
        ExtraAuthorizationParameters = new Dictionary<string, string>
        {
            // 浏览器常同时登录个人与工作账号；明确让用户选择，重新授权时再由邮箱一致性校验兜底。
            ["prompt"] = "select_account",
        },
        IncludeScopesInTokenExchange = true,
        IncludeScopesInRefresh = true,
        RefreshScopes = options.RefreshScopes,
        IdentityMode = OAuthIdentityMode.IdTokenClaims,
        MissingRefreshTokenMessage = "Microsoft 没有返回 Refresh Token。请在 Microsoft 账号的应用权限中移除本应用后重试。",
    };

    public Task<OAuthLoginResult> LoginAsync(ProxyEndpoint proxy, string? loginHint = null, CancellationToken cancellationToken = default) =>
        _inner.LoginAsync(proxy, loginHint, cancellationToken);

    public Task<TokenRefreshResult> RefreshAsync(string refreshToken, ProxyEndpoint proxy, CancellationToken cancellationToken) =>
        _inner.RefreshAsync(refreshToken, proxy, cancellationToken);
}
