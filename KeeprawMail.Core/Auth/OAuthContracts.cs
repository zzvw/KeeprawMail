using KeeprawMail.Core.Networking;

namespace KeeprawMail.Core.Auth;

/// <summary>交互式 OAuth 登录结果。Email 是授权页实际登录的邮箱，用于防止换账号后误保存。</summary>
public sealed record OAuthLoginResult(string Email, OAuthTokenSet Tokens);

/// <summary>刷新结果。服务商可能轮换 refresh_token，此时 NewRefreshToken 非空。</summary>
public sealed record TokenRefreshResult(string AccessToken, DateTimeOffset ExpiresAt, string? NewRefreshToken);

/// <summary>Token 刷新抽象（便于 TokenManager 测试与接入多个服务商）。</summary>
public interface ITokenRefresher
{
    Task<TokenRefreshResult> RefreshAsync(string refreshToken, ProxyEndpoint proxy, CancellationToken cancellationToken);
}

/// <summary>交互式（浏览器）OAuth 登录抽象。</summary>
public interface IInteractiveOAuthLogin
{
    Task<OAuthLoginResult> LoginAsync(ProxyEndpoint proxy, string? loginHint = null, CancellationToken cancellationToken = default);
}

/// <summary>保存在 OAuthTokenSet 里的服务商键。旧数据没有该字段时按 Google 处理。</summary>
public static class OAuthProviders
{
    public const string Google = "google";
    public const string Microsoft = "microsoft";
}
