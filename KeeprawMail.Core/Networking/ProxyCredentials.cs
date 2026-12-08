using System.Text;
using System.Text.Json;
using KeeprawMail.Core.Security;

namespace KeeprawMail.Core.Networking;

/// <summary>代理认证信息。用户名也放入凭据存储，和密码作为同一个值原子读写。</summary>
public sealed record ProxyCredentials(string Username, string Password)
{
    public bool IsEmpty => Username.Length == 0 && Password.Length == 0;

    public string Serialize()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("username", Username);
            w.WriteString("password", Password);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static ProxyCredentials Deserialize(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var u = root.TryGetProperty("username", out var un) ? un.GetString() ?? "" : "";
        var p = root.TryGetProperty("password", out var pw) ? pw.GetString() ?? "" : "";
        return new ProxyCredentials(u, p);
    }
}

/// <summary>代理用户名 / 密码读写。只用现有 ICredentialStore，不把密码写进 SQLite；备份时随加密凭据区一起导出。</summary>
public sealed class ProxyCredentialService(ICredentialStore store)
{
    public async Task<ProxyCredentials?> GetGlobalAsync(CancellationToken ct = default) => await ReadAsync(CredentialKeys.GlobalProxyAuth, ct).ConfigureAwait(false);
    public async Task<ProxyCredentials?> GetAccountAsync(string accountId, CancellationToken ct = default) => await ReadAsync(CredentialKeys.AccountProxyAuth(accountId), ct).ConfigureAwait(false);

    public Task SaveGlobalAsync(ProxyCredentials? credentials, CancellationToken ct = default) => WriteAsync(CredentialKeys.GlobalProxyAuth, credentials, ct);
    public Task SaveAccountAsync(string accountId, ProxyCredentials? credentials, CancellationToken ct = default) => WriteAsync(CredentialKeys.AccountProxyAuth(accountId), credentials, ct);
    public Task DeleteAccountAsync(string accountId, CancellationToken ct = default) => store.DeleteAsync(CredentialKeys.AccountProxyAuth(accountId), ct);

    public async Task<ProxyEndpoint> ApplyGlobalAsync(ProxyEndpoint endpoint, CancellationToken ct = default) => Apply(endpoint, await GetGlobalAsync(ct).ConfigureAwait(false));
    public async Task<ProxyEndpoint> ApplyAccountAsync(ProxyEndpoint endpoint, string accountId, CancellationToken ct = default) => Apply(endpoint, await GetAccountAsync(accountId, ct).ConfigureAwait(false));

    public static ProxyEndpoint Apply(ProxyEndpoint endpoint, ProxyCredentials? credentials)
    {
        if (endpoint.IsDirect || credentials is null || credentials.IsEmpty)
            return endpoint with { Username = null, Password = null };
        if (credentials.Username.Length == 0 && credentials.Password.Length > 0)
            throw new ProxyConfigurationException("代理凭据缺少用户名。请在设置中重新填写代理用户名和密码。");
        return endpoint with { Username = credentials.Username, Password = credentials.Password };
    }

    private async Task<ProxyCredentials?> ReadAsync(string key, CancellationToken ct)
    {
        var json = await store.GetAsync(key, ct).ConfigureAwait(false);
        return json is null ? null : ProxyCredentials.Deserialize(json);
    }

    private async Task WriteAsync(string key, ProxyCredentials? credentials, CancellationToken ct)
    {
        if (credentials is null || credentials.IsEmpty)
            await store.DeleteAsync(key, ct).ConfigureAwait(false);
        else
            await store.SetAsync(key, credentials.Serialize(), ct).ConfigureAwait(false);
    }
}
