using System.Net;
using System.Text;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Plugins;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Tests.Fakes;
using KeeprawMail.Core.Tests.Sync;

namespace KeeprawMail.Core.Tests;

/// <summary>network.fetch 的精确 URL 授权、代理路径、secret 替换和不泄露测试。</summary>
public class PluginNetworkFetchTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private readonly InMemoryCredentialStore _credentials = new();
    private readonly NetworkClientFactory _clients = new();

    public async Task InitializeAsync() => await _db.Repo.EnsureSchemaAsync();

    public Task DisposeAsync()
    {
        _clients.Dispose();
        _db.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public void UrlPolicy_RejectsPlainRemoteHttpUserinfoSecretQueryAndFragment()
    {
        Assert.Throws<ExternalAccessException>(() => NetworkFetchService.NormalizeAndValidateUrl("http://example.test/ai"));
        Assert.Throws<ExternalAccessException>(() => NetworkFetchService.NormalizeAndValidateUrl("https://user:pass@example.test/ai"));
        Assert.Throws<ExternalAccessException>(() => NetworkFetchService.NormalizeAndValidateUrl("https://example.test/ai?api_key=abc"));
        Assert.Throws<ExternalAccessException>(() => NetworkFetchService.NormalizeAndValidateUrl("https://example.test/ai#frag"));
        Assert.Equal("https://example.test/ai", NetworkFetchService.NormalizeAndValidateUrl("https://EXAMPLE.TEST:443/ai"));
    }

    [Fact]
    public async Task Fetch_RequiresExactNormalizedUrlGrant()
    {
        await using var server = new SimpleHttpServer("{\"ok\":true}");
        var id = await CreateEnabledPluginAsync();
        var service = CreateService(ProxyEndpoint.Direct);
        var input = new PluginNetworkFetchInput("POST", server.Url + "/v1/chat", new Dictionary<string, string>(), "{}");

        var denied = await Assert.ThrowsAsync<ExternalAccessException>(() => service.FetchAsync(id, input));
        Assert.Contains("network.fetch", denied.Message);

        var permissions = new ExternalPermissionStore(_db.Cs);
        await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, id, NetworkFetchService.NormalizeAndValidateUrl(server.Url + "/v1/other"), true);
        await Assert.ThrowsAsync<ExternalAccessException>(() => service.FetchAsync(id, input));

        await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, id, NetworkFetchService.NormalizeAndValidateUrl(server.Url + "/v1/chat"), true);
        var result = await service.FetchAsync(id, input);
        Assert.Equal(200, result.Status);
        Assert.Equal("{\"ok\":true}", result.Body);
    }

    [Fact]
    public async Task Fetch_ReplacesSecretOnlyInHeader_UsesProxy_AndMasksEchoedSecret()
    {
        await using var server = new SimpleHttpServer(ctx =>
        {
            var key = ctx.Request.Headers["Authorization"] ?? "";
            return "{\"echo\":\"" + key + "\"}";
        });
        await using var proxy = new TestHttpProxy();
        proxy.Map("127.0.0.1", server.Port, server.Port);
        var id = await CreateEnabledPluginAsync();
        var permissions = new ExternalPermissionStore(_db.Cs);
        var url = NetworkFetchService.NormalizeAndValidateUrl(server.Url + "/v1/chat");
        await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, id, url, true);
        await _credentials.SetAsync(CredentialKeys.PluginSetting(id, "apiKey"), "sk-test-secret");
        var service = CreateService(new ProxyEndpoint(ProxyKind.Http, "127.0.0.1", proxy.Port));

        var result = await service.FetchAsync(id, new PluginNetworkFetchInput(
            "POST",
            url,
            new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer {{secret:apiKey}}",
                ["Content-Type"] = "application/json",
            },
            "{\"prompt\":\"hello\"}"));

        Assert.Equal(200, result.Status);
        Assert.Equal("Bearer sk-test-secret", server.LastAuthorization);
        Assert.Equal("application/json", server.LastContentType);
        Assert.Equal("{\"prompt\":\"hello\"}", server.LastBody);
        Assert.DoesNotContain("sk-test-secret", result.Body);
        Assert.Contains("***", result.Body);
        Assert.Contains($"127.0.0.1:{server.Port}", proxy.Targets);
    }

    [Fact]
    public async Task Fetch_RejectsMissingSecretGetBodyRedirectAndOversizedResponse()
    {
        await using var server = new SimpleHttpServer("ok");
        var id = await CreateEnabledPluginAsync();
        var permissions = new ExternalPermissionStore(_db.Cs);
        var url = NetworkFetchService.NormalizeAndValidateUrl(server.Url + "/v1/chat");
        await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, id, url, true);
        var service = CreateService(ProxyEndpoint.Direct);

        var missing = await Assert.ThrowsAsync<ExternalAccessException>(() => service.FetchAsync(id, new PluginNetworkFetchInput(
            "POST", url, new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret:apiKey}}" }, "{}")));
        Assert.Contains("还没有填写", missing.Message);
        Assert.Equal(0, server.RequestCount);

        await Assert.ThrowsAsync<ExternalAccessException>(() => service.FetchAsync(id, new PluginNetworkFetchInput("GET", url, new Dictionary<string, string>(), "body")));
    }

    [Fact]
    public async Task Fetch_DoesNotFollowRedirects_AndLimitsResponseSize()
    {
        await using var redirect = new SimpleHttpServer((int)HttpStatusCode.Redirect, "", headers: new Dictionary<string, string> { ["Location"] = "http://127.0.0.1/other" });
        var id = await CreateEnabledPluginAsync();
        var permissions = new ExternalPermissionStore(_db.Cs);
        var redirectUrl = NetworkFetchService.NormalizeAndValidateUrl(redirect.Url + "/r");
        await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, id, redirectUrl, true);
        var service = CreateService(ProxyEndpoint.Direct);
        var ex = await Assert.ThrowsAsync<ExternalAccessException>(() => service.FetchAsync(id, new PluginNetworkFetchInput("GET", redirectUrl, new Dictionary<string, string>(), "")));
        Assert.Contains("重定向", ex.Message);

        await using var large = new SimpleHttpServer(new string('x', NetworkFetchService.MaxResponseBodyBytes + 1));
        var largeUrl = NetworkFetchService.NormalizeAndValidateUrl(large.Url + "/large");
        await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, id, largeUrl, true);
        var tooLarge = await Assert.ThrowsAsync<ExternalAccessException>(() => service.FetchAsync(id, new PluginNetworkFetchInput("GET", largeUrl, new Dictionary<string, string>(), "")));
        Assert.Contains("4 MiB", tooLarge.Message);
    }

    private async Task<string> CreateEnabledPluginAsync()
    {
        var permissions = new ExternalPermissionStore(_db.Cs);
        var principal = await permissions.CreatePrincipalAsync(ExternalPrincipalTypes.Plugin, "测试插件", id: "plugin-network-test");
        await permissions.SetEnabledAsync(ExternalPrincipalTypes.Plugin, principal.Id, true);
        return principal.Id;
    }

    private NetworkFetchService CreateService(ProxyEndpoint endpoint) =>
        new(_clients, new ExternalPermissionStore(_db.Cs), _credentials, _ => Task.FromResult(endpoint));

    /// <summary>本机 HTTP 服务器：记录最后一次请求头和 body，返回固定或动态文本。</summary>
    private sealed class SimpleHttpServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<HttpListenerContext, string> _body;
        private readonly int _status;
        private readonly IReadOnlyDictionary<string, string> _headers;

        public SimpleHttpServer(string body) : this(_ => body) { }
        public SimpleHttpServer(int status, string body, IReadOnlyDictionary<string, string>? headers = null) : this(_ => body, status, headers) { }

        public SimpleHttpServer(Func<HttpListenerContext, string> body, int status = 200, IReadOnlyDictionary<string, string>? headers = null)
        {
            _body = body;
            _status = status;
            _headers = headers ?? new Dictionary<string, string>();
            Port = FreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(Loop);
        }

        public int Port { get; }
        public string Url => $"http://127.0.0.1:{Port}";
        public string LastAuthorization { get; private set; } = "";
        public string LastContentType { get; private set; } = "";
        public string LastBody { get; private set; } = "";
        public int RequestCount;

        private static int FreePort()
        {
            using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private async Task Loop()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    Interlocked.Increment(ref RequestCount);
                    LastAuthorization = ctx.Request.Headers["Authorization"] ?? "";
                    LastContentType = ctx.Request.ContentType ?? "";
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    LastBody = await reader.ReadToEndAsync();
                    var text = _body(ctx);
                    var bytes = Encoding.UTF8.GetBytes(text);
                    ctx.Response.StatusCode = _status;
                    foreach (var (key, value) in _headers) ctx.Response.Headers[key] = value;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            _listener.Close();
            await Task.CompletedTask;
        }
    }
}
