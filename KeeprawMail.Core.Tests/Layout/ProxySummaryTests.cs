using KeeprawMail.Core.Layout;
using Xunit;

namespace KeeprawMail.Core.Tests.Layout;

public class ProxySummaryTests
{
    [Theory]
    [InlineData("GLOBAL", "", 0, "跟随全局代理")]
    [InlineData("NONE", "127.0.0.1", 7890, "不使用代理")]
    [InlineData("HTTP", "127.0.0.1", 7890, "HTTP 127.0.0.1:7890")]
    [InlineData("SOCKS5", "proxy.example.test", 1080, "SOCKS5 proxy.example.test:1080")]
    public void For_DescribesTheProxyInPlainWords(string type, string host, int port, string expected)
    {
        Assert.Equal(expected, ProxySummary.For(type, host, port));
    }
}
