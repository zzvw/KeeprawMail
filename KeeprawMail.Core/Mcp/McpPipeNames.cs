namespace KeeprawMail.Core.Mcp;

public static class McpPipeNames
{
    /// <summary>本机命名管道名。userKey 在 Windows 上是当前用户 SID；profileKey 是随机 GUID，不包含凭据。</summary>
    public static string ForProfile(string userKey, string profileKey)
    {
        if (string.IsNullOrWhiteSpace(userKey) || userKey.Any(c => c is '/' or '\\' or '.'))
            throw new ArgumentException("用户标识不适合用于管道名。", nameof(userKey));
        if (string.IsNullOrWhiteSpace(profileKey) || profileKey.Any(c => !char.IsLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("profile key 不适合用于管道名。", nameof(profileKey));
        return $"KeeprawMail.Mcp.{userKey}.{profileKey}";
    }
}
