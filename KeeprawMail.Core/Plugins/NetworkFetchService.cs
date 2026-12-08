using System.Net;
using System.Text;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Security;

namespace KeeprawMail.Core.Plugins;

public sealed record PluginNetworkFetchInput(
    string Method,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    string Body);

public sealed record PluginNetworkFetchResult(int Status, string ContentType, string Body);

/// <summary>
/// 插件唯一可用的代理内网络出口。它只按用户授权的精确 URL 发 GET/POST，不走重定向；
/// secret 占位符只在请求头替换，响应与错误中的秘密原文会被掩掉。
/// </summary>
public sealed class NetworkFetchService
{
    public const int MaxRequestBodyBytes = 2 * 1024 * 1024;
    public const int MaxResponseBodyBytes = 4 * 1024 * 1024;

    private static readonly string[] SecretQueryKeys = ["key", "api_key", "apikey", "access_token"];

    private readonly NetworkClientFactory _clients;
    private readonly ExternalPermissionStore _permissions;
    private readonly ICredentialStore _credentials;
    private readonly Func<CancellationToken, Task<ProxyEndpoint>> _globalProxy;

    public NetworkFetchService(
        NetworkClientFactory clients,
        ExternalPermissionStore permissions,
        ICredentialStore credentials,
        Func<CancellationToken, Task<ProxyEndpoint>> globalProxy)
    {
        _clients = clients;
        _permissions = permissions;
        _credentials = credentials;
        _globalProxy = globalProxy;
    }

    public static string NormalizeAndValidateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new ExternalAccessException("invalid_arguments", "URL 不是完整地址。");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new ExternalAccessException("invalid_arguments", "URL 不允许包含用户名或密码。");
        if (!string.IsNullOrEmpty(uri.Fragment))
            throw new ExternalAccessException("invalid_arguments", "URL 不允许包含 # 片段。");
        var loopback = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1";
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && loopback))
            throw new ExternalAccessException("invalid_arguments", "network.fetch 只允许 HTTPS；本机 AI 服务只允许明确填写 http://localhost 或 http://127.0.0.1。");

        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = pair.Split('=', 2)[0];
            var decoded = Uri.UnescapeDataString(key.Replace('+', ' '));
            if (SecretQueryKeys.Contains(decoded, StringComparer.OrdinalIgnoreCase))
                throw new ExternalAccessException("invalid_arguments", "不要把 API Key 放在 URL query 里；请使用 secret 请求头占位符。");
        }

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
        };
        if ((builder.Scheme == "https" && builder.Port == 443) || (builder.Scheme == "http" && builder.Port == 80)) builder.Port = -1;
        return builder.Uri.GetLeftPart(UriPartial.Query);
    }

    public async Task<PluginNetworkFetchResult> FetchAsync(
        string installationId,
        PluginNetworkFetchInput input,
        CancellationToken ct = default)
    {
        if (input.Method is not ("GET" or "POST"))
            throw new ExternalAccessException("invalid_arguments", "network.fetch 只允许 GET 或 POST。");
        var normalized = NormalizeAndValidateUrl(input.Url);
        if (!await _permissions.IsNetworkGrantedAsync(ExternalPrincipalTypes.Plugin, installationId, normalized, ct).ConfigureAwait(false))
            throw ExternalAccessException.PermissionDenied(ExternalCapabilities.NetworkFetch);
        if (Encoding.UTF8.GetByteCount(input.Body) > MaxRequestBodyBytes)
            throw new ExternalAccessException("message_too_large", "network.fetch 请求体超过 2 MiB。");
        if (normalized.Contains("{{secret:", StringComparison.OrdinalIgnoreCase))
            throw new ExternalAccessException("invalid_arguments", "secret 占位符只允许出现在请求头，不允许出现在 URL。");

        var usedSecrets = new List<string>();
        using var request = new HttpRequestMessage(new HttpMethod(input.Method), normalized);
        if (input.Method == "POST") request.Content = new StringContent(input.Body, Encoding.UTF8);
        foreach (var (name, value) in input.Headers)
        {
            var replaced = await ReplaceHeaderSecretsAsync(installationId, value, usedSecrets, ct).ConfigureAwait(false);
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                throw new ExternalAccessException("invalid_arguments", "Content-Length 由主程序计算，插件不能伪造。");
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && request.Content != null)
            {
                request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(replaced);
                continue;
            }
            if (!request.Headers.TryAddWithoutValidation(name, replaced))
            {
                request.Content ??= new StringContent("", Encoding.UTF8);
                if (!request.Content.Headers.TryAddWithoutValidation(name, replaced))
                    throw new ExternalAccessException("invalid_arguments", $"请求头 {name} 不被允许。");
            }
        }
        if (input.Method == "POST")
        {
            request.Content!.Headers.ContentLength = Encoding.UTF8.GetByteCount(input.Body);
        }
        else if (input.Body.Length != 0)
        {
            throw new ExternalAccessException("invalid_arguments", "GET 请求不允许带 body。");
        }

        var proxy = await _globalProxy(ct).ConfigureAwait(false);
        using var client = _clients.CreateHttpClient(proxy, allowRedirects: false);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new ExternalAccessException("redirect_rejected", "network.fetch 不自动跟随重定向。");
            var bytes = await ReadLimitedAsync(response, ct).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "";
            var body = Encoding.UTF8.GetString(bytes);
            foreach (var secret in usedSecrets)
                body = body.Replace(secret, "***", StringComparison.Ordinal);
            return new PluginNetworkFetchResult((int)response.StatusCode, contentType, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            var message = ex.Message;
            foreach (var secret in usedSecrets) message = message.Replace(secret, "***", StringComparison.Ordinal);
            throw new ExternalAccessException("network_error", "network.fetch 网络失败：" + message);
        }
    }

    private async Task<string> ReplaceHeaderSecretsAsync(string installationId, string value, List<string> usedSecrets, CancellationToken ct)
    {
        var result = value;
        while (true)
        {
            var start = result.IndexOf("{{secret:", StringComparison.Ordinal);
            if (start < 0) return result;
            var end = result.IndexOf("}}", start + 9, StringComparison.Ordinal);
            if (end < 0) throw new ExternalAccessException("invalid_arguments", "secret 占位符格式不完整。");
            var key = result.Substring(start + 9, end - start - 9);
            if (key.Length == 0 || key.Any(ch => char.IsWhiteSpace(ch) || ch == '/' || ch == '\\'))
                throw new ExternalAccessException("invalid_arguments", "secret 占位符 key 无效。");
            var secret = await _credentials.GetAsync(CredentialKeys.PluginSetting(installationId, key), ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(secret))
                throw new ExternalAccessException("missing_secret", $"插件 secret 设置 {key} 还没有填写。");
            usedSecrets.Add(secret);
            result = result[..start] + secret + result[(end + 2)..];
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxResponseBodyBytes)
                throw new ExternalAccessException("message_too_large", "network.fetch 响应体超过 4 MiB。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
