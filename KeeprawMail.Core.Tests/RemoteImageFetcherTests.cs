using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Reading;
using KeeprawMail.Core.Tests.Fakes;

namespace KeeprawMail.Core.Tests;

/// <summary>阅读页远程图片：只走应用代理、只允许 HTTPS、只收图片。</summary>
public class RemoteImageFetcherTests : IDisposable
{
    private readonly TestPki _pki = new();

    public void Dispose() => _pki.Dispose();

    // 与生产相同的 handler（代理设置来自 NetworkClientFactory），只把信任根换成测试 CA。
    private RemoteImageFetcher CreateFetcher() => new(endpoint =>
    {
        var handler = NetworkClientFactory.CreateHandler(endpoint);
        handler.SslOptions.RemoteCertificateValidationCallback =
            TlsPolicy.CreateCallback(new TlsValidationOptions { CustomRoots = _pki.Roots });
        return new HttpClient(handler);
    });

    [Theory]
    [InlineData("https://img.test/a.png", true)]
    [InlineData("http://img.test/a.png", false)]
    [InlineData("https://user:pw@img.test/a.png", false)]
    [InlineData("//img.test/a.png", false)]
    [InlineData("file:///C:/a.png", false)]
    [InlineData(null, false)]
    public void IsAllowedUrl_OnlyHttpsWithoutUserInfo(string? url, bool expected) =>
        Assert.Equal(expected, RemoteImageFetcher.IsAllowedUrl(url));

    [Fact]
    public async Task Fetch_GoesThroughConfiguredProxy()
    {
        using var cert = _pki.IssueServer(["img.test"]);
        await using var server = new TlsHttpServer(cert, "image/png", [1, 2, 3, 4]);
        await using var proxy = new TestHttpProxy();
        proxy.Map("img.test", 443, server.Port);

        // img.test 不存在：没走代理的话域名解析就会失败。
        var image = await CreateFetcher().FetchAsync("https://img.test/logo.png", new ProxyEndpoint(ProxyKind.Http, "127.0.0.1", proxy.Port));

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, image.Bytes);
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal(["img.test:443"], proxy.Targets.ToArray());
        Assert.Equal("/logo.png", server.LastPath);
    }

    [Fact]
    public async Task Fetch_RejectsPlainHttp_WithoutConnecting()
    {
        await using var proxy = new TestHttpProxy();

        var ex = await Assert.ThrowsAsync<RemoteImageException>(() =>
            CreateFetcher().FetchAsync("http://img.test/logo.png", new ProxyEndpoint(ProxyKind.Http, "127.0.0.1", proxy.Port)));

        Assert.Equal("远程图片只允许 HTTPS 地址。", ex.Message);
        Assert.Empty(proxy.Targets);
    }

    [Fact]
    public async Task Fetch_RejectsUntrustedCertificate()
    {
        using var otherPki = new TestPki();
        using var cert = otherPki.IssueServer(["img.test"]);
        await using var server = new TlsHttpServer(cert, "image/png", [1]);
        await using var proxy = new TestHttpProxy();
        proxy.Map("img.test", 443, server.Port);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            CreateFetcher().FetchAsync("https://img.test/logo.png", new ProxyEndpoint(ProxyKind.Http, "127.0.0.1", proxy.Port)));
    }

    [Fact]
    public async Task Fetch_RejectsNonImageAndOversizedResponses()
    {
        using var cert = _pki.IssueServer(["img.test"]);
        await using var html = new TlsHttpServer(cert, "text/html", Encoding.UTF8.GetBytes("<html></html>"));
        await using var big = new TlsHttpServer(cert, "image/png", new byte[RemoteImageFetcher.MaxBytes + 1]);
        await using var missing = new TlsHttpServer(cert, "image/png", [], status: 404);
        await using var proxy = new TestHttpProxy();
        proxy.Map("img.test", 443, html.Port);
        proxy.Map("img.test", 444, big.Port);
        proxy.Map("img.test", 445, missing.Port);
        var endpoint = new ProxyEndpoint(ProxyKind.Http, "127.0.0.1", proxy.Port);
        var fetcher = CreateFetcher();

        Assert.Equal("服务器返回的不是图片。", (await Assert.ThrowsAsync<RemoteImageException>(() => fetcher.FetchAsync("https://img.test/a", endpoint))).Message);
        Assert.Equal("图片超过 10 MB。", (await Assert.ThrowsAsync<RemoteImageException>(() => fetcher.FetchAsync("https://img.test:444/a", endpoint))).Message);
        Assert.Equal("图片服务器返回 404。", (await Assert.ThrowsAsync<RemoteImageException>(() => fetcher.FetchAsync("https://img.test:445/a", endpoint))).Message);
    }

    [Fact]
    public void ReaderPage_WithRemoteImages_OnlyAllowsHttpsImages()
    {
        var page = ReaderDocument.Build("s", "n", "a@b.c", "d", "<img src='https://img.test/a.png'>", true, [], [], true, "T");

        Assert.Contains("img-src data: https:;", page);
        Assert.DoesNotContain("http:;", page);
    }

    /// <summary>本机 HTTPS 服务器：每个连接回一个固定响应。</summary>
    private sealed class TlsHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public int Port { get; }
        public string LastPath { get; private set; } = "";

        public TlsHttpServer(X509Certificate2 cert, string contentType, byte[] body, int status = 200)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                await using var ssl = new SslStream(client.GetStream());
                                await ssl.AuthenticateAsServerAsync(cert);
                                using var reader = new StreamReader(ssl, Encoding.ASCII, false, 1024, leaveOpen: true);
                                var requestLine = await reader.ReadLineAsync();
                                LastPath = requestLine!.Split(' ')[1];
                                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                                var head = $"HTTP/1.1 {status} X\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                                await ssl.WriteAsync(Encoding.ASCII.GetBytes(head));
                                await ssl.WriteAsync(body);
                                await ssl.FlushAsync();
                            }
                            catch { }
                        }
                    });
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await _loop;
        }
    }
}
