using KeeprawMail.Core.ExternalAccess;

namespace KeeprawMail.Core.Mcp;

/// <summary>
/// 按设置开关和 profile Enabled 状态启动 / 停止 MCP 命名管道。
/// MCP 全局关闭或没有任何启用 profile 时 ServerCount 为 0：没有管道监听。
/// 权限矩阵变化不用重启连接，因为每次 tools/call 都实时查 SQLite 授权表。
/// </summary>
public sealed class McpHostController : IAsyncDisposable
{
    private readonly ExternalPermissionStore _permissions;
    private readonly Func<ExternalPrincipal, McpProfileServer> _serverFactory;
    private readonly Dictionary<string, McpProfileServer> _servers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public McpHostController(ExternalPermissionStore permissions, Func<ExternalPrincipal, McpProfileServer> serverFactory)
    {
        _permissions = permissions;
        _serverFactory = serverFactory;
    }

    public int ServerCount
    {
        get { lock (_servers) return _servers.Count; }
    }

    public async Task ReloadAsync(bool mcpEnabled, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wanted = new Dictionary<string, ExternalPrincipal>(StringComparer.Ordinal);
            if (mcpEnabled)
            {
                foreach (var profile in await _permissions.GetPrincipalsAsync(ExternalPrincipalTypes.Mcp, ct).ConfigureAwait(false))
                    if (profile.Enabled) wanted[profile.Id] = profile;
            }

            List<McpProfileServer> toStop;
            lock (_servers)
            {
                var removeKeys = _servers.Keys.Where(k => !wanted.ContainsKey(k)).ToList();
                toStop = removeKeys.Select(k => _servers[k]).ToList();
                foreach (var key in removeKeys) _servers.Remove(key);
                foreach (var profile in wanted.Values)
                {
                    if (_servers.ContainsKey(profile.Id)) continue;
                    var server = _serverFactory(profile);
                    server.Start();
                    _servers[profile.Id] = server;
                }
            }
            foreach (var server in toStop) await server.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<McpProfileServer> servers;
        lock (_servers)
        {
            servers = _servers.Values.ToList();
            _servers.Clear();
        }
        foreach (var server in servers) await server.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
