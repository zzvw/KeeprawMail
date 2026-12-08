namespace KeeprawMail.Core.ExternalAccess;

public static class ExternalPrincipalTypes
{
    public const string Plugin = "plugin";
    public const string Mcp = "mcp";
}

public static class ExternalCapabilities
{
    public const string MailListRead = "mail.list.read";
    public const string MailBodyRead = "mail.body.read";
    public const string MailSearch = "mail.search";
    public const string MailDraftCreate = "mail.draft.create";
    public const string MailSend = "mail.send";
    public const string MailModifyDelete = "mail.modify_delete";
    public const string NetworkFetch = "network.fetch";

    public static readonly IReadOnlyList<string> All = new[]
    {
        MailListRead,
        MailBodyRead,
        MailSearch,
        MailDraftCreate,
        MailSend,
        MailModifyDelete,
        NetworkFetch,
    };

    public static bool IsKnown(string capability) => All.Contains(capability, StringComparer.Ordinal);
}

public sealed record ExternalPrincipal(string Type, string Id, string DisplayName, bool Enabled, DateTimeOffset CreatedAt);

public sealed record ExternalPermissionGrant(string PrincipalType, string PrincipalId, string Capability, string? AccountId, DateTimeOffset CreatedAt)
{
    public bool AppliesToAllAccounts => AccountId == null;
}

public sealed class ExternalAccessException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string? BodyState { get; init; }

    public static ExternalAccessException PermissionDenied(string capability) =>
        new("permission_denied", $"没有授权 {capability}。请在 KeeprawMail 的 MCP 权限设置中授权后重试。");

    public static ExternalAccessException Disabled() =>
        new("principal_disabled", "这个 MCP profile 已停用。请在 KeeprawMail 设置中启用后重试。");

    public static ExternalAccessException NotFound(string what) =>
        new("not_found", $"没有找到{what}。");

    public static ExternalAccessException BodyNotDownloaded(string state) =>
        new("body_not_downloaded", "这封邮件的完整正文还没有下载到本机。请先在 KeeprawMail 中打开它或等待完整下载完成；MCP 不会替你联网下载。") { BodyState = state };
}
