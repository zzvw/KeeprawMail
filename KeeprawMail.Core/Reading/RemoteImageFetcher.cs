using KeeprawMail.Core.Networking;

namespace KeeprawMail.Core.Reading;

public sealed record RemoteImage(byte[] Bytes, string ContentType);

public sealed class RemoteImageException(string message) : Exception(message);

/// <summary>
/// 阅读页远程图片的唯一出口：用户点了“显示图片”后，图片由主程序按账号生效的代理下载，再交给阅读页显示，
/// WebView2 自己不联网。只接受 HTTPS，只接受图片类型，限制大小。
/// </summary>
public sealed class RemoteImageFetcher(Func<ProxyEndpoint, HttpClient> clientFactory)
{
    public const int MaxBytes = 10 * 1024 * 1024;

    public static bool IsAllowedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(uri.UserInfo);

    public async Task<RemoteImage> FetchAsync(string url, ProxyEndpoint proxy, CancellationToken ct = default)
    {
        if (!IsAllowedUrl(url))
            throw new RemoteImageException("远程图片只允许 HTTPS 地址。");

        using var client = clientFactory(proxy);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new RemoteImageException($"图片服务器返回 {(int)response.StatusCode}。");

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new RemoteImageException("服务器返回的不是图片。");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxBytes)
                throw new RemoteImageException("图片超过 10 MB。");
            output.Write(buffer, 0, read);
        }
        return new RemoteImage(output.ToArray(), contentType);
    }
}
