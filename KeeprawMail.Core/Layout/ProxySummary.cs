namespace KeeprawMail.Core.Layout;

/// <summary>设置页账号卡片上那一行代理说明。</summary>
public static class ProxySummary
{
    public static string For(string proxyType, string proxyHost, int proxyPort) => proxyType switch
    {
        "GLOBAL" => "跟随全局代理",
        "NONE" => "不使用代理",
        _ => $"{proxyType} {proxyHost}:{proxyPort}",
    };
}
