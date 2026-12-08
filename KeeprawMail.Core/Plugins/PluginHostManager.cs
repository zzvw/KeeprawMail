using System.Text.Json.Nodes;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Security;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Plugins;

public sealed record PluginRuntimeInfo(
    InstalledPlugin Plugin,
    bool PrincipalEnabled,
    bool Running,
    PluginHostState State,
    string LastError,
    bool HasErrorOutput);

/// <summary>
/// 插件安装与按需进程宿主。不会在应用启动时自动运行插件；只有用户点击插件功能或在设置里启动时才创建进程。
/// </summary>
public sealed class PluginHostManager : IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly string _dataRoot;
    private readonly ICredentialStore _credentials;
    private readonly NetworkClientFactory _clients;
    private readonly Func<CancellationToken, Task<ProxyEndpoint>> _globalProxy;
    private readonly Func<string, CancellationToken, Task<IImapMailSession>> _imapSessionFactory;
    private readonly IPluginConfirmationPrompt _confirmationPrompt;
    private readonly IPluginProcessFactory _processFactory;
    private readonly Dictionary<string, PluginHost> _hosts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PluginHostManager(
        string connectionString,
        string dataRoot,
        ICredentialStore credentials,
        NetworkClientFactory clients,
        Func<CancellationToken, Task<ProxyEndpoint>> globalProxy,
        Func<string, CancellationToken, Task<IImapMailSession>> imapSessionFactory,
        IPluginConfirmationPrompt confirmationPrompt,
        IPluginProcessFactory? processFactory = null)
    {
        _connectionString = connectionString;
        _dataRoot = dataRoot;
        _credentials = credentials;
        _clients = clients;
        _globalProxy = globalProxy;
        _imapSessionFactory = imapSessionFactory;
        _confirmationPrompt = confirmationPrompt;
        _processFactory = processFactory ?? new DefaultPluginProcessFactory();
    }

    public event Action? Changed;
    public event Action<string, string, JsonObject>? PanelContentReceived;
    public event Action<string>? OutboxEnqueued;

    public PluginInstaller Installer => new(_connectionString, _dataRoot);

    public async Task<IReadOnlyList<PluginRuntimeInfo>> ListAsync(CancellationToken ct = default)
    {
        var installer = Installer;
        var permissions = new ExternalPermissionStore(_connectionString);
        var result = new List<PluginRuntimeInfo>();
        foreach (var plugin in await installer.ListAsync(ct).ConfigureAwait(false))
        {
            var principal = await permissions.GetPrincipalAsync(ExternalPrincipalTypes.Plugin, plugin.Installation.Id, ct).ConfigureAwait(false);
            var host = GetHost(plugin.Installation.Id);
            result.Add(new PluginRuntimeInfo(
                plugin,
                principal?.Enabled == true,
                host?.State is PluginHostState.Running or PluginHostState.Unresponsive,
                host?.State ?? PluginHostState.Stopped,
                host?.LastError ?? plugin.Installation.LastError,
                host?.HasErrorOutput == true));
        }
        return result;
    }

    public async Task<PluginHost> StartAsync(string installationId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_hosts.TryGetValue(installationId, out var existing) && existing.State is PluginHostState.Running or PluginHostState.Unresponsive)
                return existing;
            if (existing != null)
            {
                await existing.DisposeAsync().ConfigureAwait(false);
                _hosts.Remove(installationId);
            }

            var installer = Installer;
            var plugin = await installer.GetAsync(installationId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("找不到这个插件安装实例。");
            var permissions = new ExternalPermissionStore(_connectionString);
            var principal = await permissions.GetPrincipalAsync(ExternalPrincipalTypes.Plugin, installationId, ct).ConfigureAwait(false);
            if (principal is not { Enabled: true }) throw new InvalidOperationException("插件还没有启用。");
            if (!await installer.VerifyAsync(plugin.Installation, ct).ConfigureAwait(false))
                throw new InvalidOperationException("插件文件哈希已经变化。请在设置里核对并重新确认后再启动。");
            if (plugin.Installation.Status != PluginInstallationStatuses.Ready)
                throw new InvalidOperationException("插件当前状态不能启动：" + plugin.Installation.Status);

            var backend = CreateBackend(plugin.Manifest);
            var host = new PluginHost(plugin.Installation, plugin.Manifest, _processFactory, backend);
            host.StateChanged += changed =>
            {
                if (changed.State is PluginHostState.Failed or PluginHostState.Unresponsive)
                    _ = new PluginStore(_connectionString).UpdateStatusAsync(installationId, plugin.Installation.Status, changed.LastError);
                Changed?.Invoke();
            };
            _hosts[installationId] = host;
            await host.StartAsync(ct).ConfigureAwait(false);
            Changed?.Invoke();
            return host;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(string installationId, CancellationToken ct = default)
    {
        PluginHost? host;
        lock (_hosts) host = _hosts.TryGetValue(installationId, out var found) ? found : null;
        if (host == null) return;
        await host.StopAsync(ct).ConfigureAwait(false);
        lock (_hosts) _hosts.Remove(installationId);
        Changed?.Invoke();
    }

    public Task<PluginHost> RestartAsync(string installationId, CancellationToken ct = default) =>
        RestartInternalAsync(installationId, ct);

    private async Task<PluginHost> RestartInternalAsync(string installationId, CancellationToken ct)
    {
        await StopAsync(installationId, ct).ConfigureAwait(false);
        return await StartAsync(installationId, ct).ConfigureAwait(false);
    }

    public PluginHost? GetHost(string installationId)
    {
        lock (_hosts) return _hosts.TryGetValue(installationId, out var host) ? host : null;
    }

    /// <summary>用户点击插件按钮 / 菜单时按需启动；启动失败直接抛给界面显示。</summary>
    public async Task<PluginHost> StartOnDemandAsync(string installationId, CancellationToken ct = default) =>
        await StartAsync(installationId, ct).ConfigureAwait(false);

    public async Task UninstallAsync(string installationId, CancellationToken ct = default)
    {
        await StopAsync(installationId, ct).ConfigureAwait(false);
        await Installer.UninstallAsync(
            installationId,
            (_, token) => StopAsync(installationId, token),
            (_, key, token) => _credentials.DeleteAsync(CredentialKeys.PluginSetting(installationId, key), token),
            ct).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task SetPluginSettingAsync(string installationId, string key, string value, bool isSecret, CancellationToken ct = default)
    {
        if (isSecret)
        {
            if (value.Length == 0) await _credentials.DeleteAsync(CredentialKeys.PluginSetting(installationId, key), ct).ConfigureAwait(false);
            else await _credentials.SetAsync(CredentialKeys.PluginSetting(installationId, key), value, ct).ConfigureAwait(false);
        }
        await new PluginStore(_connectionString).SetSettingAsync(installationId, key, isSecret ? "" : value, isSecret, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        List<PluginHost> hosts;
        lock (_hosts) hosts = _hosts.Values.ToList();
        foreach (var host in hosts)
        {
            try { await host.StopAsync().ConfigureAwait(false); } catch { }
        }
        lock (_hosts) _hosts.Clear();
        _gate.Dispose();
    }

    private PluginBackend CreateBackend(PluginManifest manifest)
    {
        var permissions = new ExternalPermissionStore(_connectionString);
        var mail = new ExternalMailAccessService(_connectionString, _dataRoot, permissions, _imapSessionFactory);
        var network = new NetworkFetchService(_clients, permissions, _credentials, _globalProxy);
        var writes = new ExternalMailWriteService(_connectionString, _dataRoot, permissions, _imapSessionFactory);
        return new PluginBackend(
            manifest,
            mail,
            new PluginStore(_connectionString),
            _credentials,
            network,
            (installationId, panelId, content, _) =>
            {
                PanelContentReceived?.Invoke(installationId, panelId, (JsonObject)content.DeepClone());
                return Task.CompletedTask;
            },
            writes,
            _confirmationPrompt,
            accountId => OutboxEnqueued?.Invoke(accountId));
    }
}
