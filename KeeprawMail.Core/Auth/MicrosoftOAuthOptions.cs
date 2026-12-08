namespace KeeprawMail.Core.Auth;

/// <summary>
/// Microsoft / Outlook OAuth 配置。ClientId 由用户自己在 Microsoft Entra 创建，
/// 通过环境变量或本地配置文件提供；本项目不内置、也不得借用任何其他项目的 Client ID。
/// 详见 docs/HowToGetMicrosoftClientId.md。
/// </summary>
public sealed class MicrosoftOAuthOptions
{
    public required string ClientId { get; init; }

    /// <summary>公共桌面客户端不使用 client secret；保留该字段只为本地测试或特殊部署。</summary>
    public string? ClientSecret { get; init; }

    /// <summary>common 同时支持个人 Outlook/Hotmail 与 Microsoft 365 工作/学校账号。</summary>
    public Uri AuthorizationEndpoint { get; init; } = new("https://login.microsoftonline.com/common/oauth2/v2.0/authorize");
    public Uri TokenEndpoint { get; init; } = new("https://login.microsoftonline.com/common/oauth2/v2.0/token");

    /// <summary>
    /// 邮件权限使用 Microsoft 要求的完整 Outlook 资源 scope；openid/email/profile 只用于确认浏览器里登录的是哪个邮箱。
    /// </summary>
    public string Scopes { get; init; } =
        "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access openid email profile";

    /// <summary>刷新只需要邮件资源与 offline_access；不带 openid/email/profile，避免多资源 / OIDC scope 干扰 access token 资源选择。</summary>
    public string RefreshScopes { get; init; } =
        "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access";

    /// <summary>生产默认 localhost（Microsoft 桌面注册值）；测试可改 127.0.0.1 保证跨平台 HttpListener 行为一致。</summary>
    public string LoopbackHost { get; init; } = "localhost";

    public TimeSpan LoginTimeout { get; init; } = TimeSpan.FromMinutes(5);
}
