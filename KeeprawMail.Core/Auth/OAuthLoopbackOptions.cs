namespace KeeprawMail.Core.Auth;

/// <summary>从授权码换到 Token 后怎样确认登录者邮箱。</summary>
public enum OAuthIdentityMode
{
    /// <summary>用 access token 调服务商的 UserInfo 端点（Google）。</summary>
    UserInfoEndpoint = 0,
    /// <summary>解析 token 响应里的 OIDC id_token（Microsoft）。Token 直接来自 TLS 保护的 token 端点；服务器认证时仍会自己校验 access token。</summary>
    IdTokenClaims = 1,
}

/// <summary>系统浏览器 + 本机回环地址 + PKCE 的服务商无关配置。</summary>
public sealed class OAuthLoopbackOptions
{
    public required string ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public required Uri AuthorizationEndpoint { get; init; }
    public required Uri TokenEndpoint { get; init; }
    public Uri? UserInfoEndpoint { get; init; }
    public required string Scopes { get; init; }
    public TimeSpan LoginTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>存入 OAuthTokenSet 的服务商键。</summary>
    public required string ProviderKey { get; init; }
    /// <summary>给用户看的服务商名称（Google / Microsoft）。</summary>
    public required string ProviderDisplayName { get; init; }

    /// <summary>回环回调主机。Google 用 127.0.0.1；Microsoft 桌面注册值是 http://localhost。</summary>
    public string LoopbackHost { get; init; } = "127.0.0.1";
    /// <summary>服务商额外授权参数（如 Google access_type=offline）。</summary>
    public IReadOnlyDictionary<string, string> ExtraAuthorizationParameters { get; init; } = new Dictionary<string, string>();
    /// <summary>Microsoft 授权码交换用 scope 明确目标资源；Google 不需要。</summary>
    public bool IncludeScopesInTokenExchange { get; init; }
    /// <summary>刷新时是否带 scope（Microsoft 允许且能保持授权范围；Google 不发送）。</summary>
    public bool IncludeScopesInRefresh { get; init; }
    /// <summary>刷新时发送的 scope；为空时发送 <see cref="Scopes"/>。Microsoft 刷新不需要 openid/email/profile。</summary>
    public string? RefreshScopes { get; init; }
    public OAuthIdentityMode IdentityMode { get; init; } = OAuthIdentityMode.UserInfoEndpoint;
    /// <summary>服务商没有返回 refresh_token 时给用户看的操作指引。</summary>
    public required string MissingRefreshTokenMessage { get; init; }
}
