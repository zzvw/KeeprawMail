using System.Text.Json.Nodes;

namespace KeeprawMail.Core.Plugins;

public enum PluginHostState
{
    Starting,
    Running,
    Unresponsive,
    Stopped,
    Failed,
}

public interface IPluginBackend
{
    Task<JsonObject?> HandleAsync(string installationId, string method, JsonObject? parameters, CancellationToken ct);
}

/// <summary>
/// 一个插件安装实例的 stdio 宿主。宿主不自动无限重启；崩溃 / 断管 / 协议错误只改变该插件状态，不影响邮件界面。
/// </summary>
public sealed class PluginHost : IAsyncDisposable
{
    public static readonly TimeSpan InitializeTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(2);

    private readonly PluginInstallation _installation;
    private readonly PluginManifest _manifest;
    private readonly IPluginProcessFactory _processFactory;
    private readonly IPluginBackend _backend;
    private readonly TimeProvider _time;
    private readonly TimeSpan _pingInterval;
    private readonly TimeSpan _pingTimeout;
    private readonly object _stateGate = new();
    private IPluginProcess? _process;
    private JsonRpcDuplex? _rpc;
    private Task? _stderrDrain;
    private Task? _exitMonitor;
    private Task? _pingLoop;
    private CancellationTokenSource _cts = new();
    private int _stopRequested;

    public PluginHost(
        PluginInstallation installation,
        PluginManifest manifest,
        IPluginProcessFactory processFactory,
        IPluginBackend backend,
        TimeProvider? time = null,
        TimeSpan? pingInterval = null,
        TimeSpan? pingTimeout = null)
    {
        _installation = installation;
        _manifest = manifest;
        _processFactory = processFactory;
        _backend = backend;
        _time = time ?? TimeProvider.System;
        _pingInterval = pingInterval ?? PingInterval;
        _pingTimeout = pingTimeout ?? TimeSpan.FromSeconds(5);
    }

    public string InstallationId => _installation.Id;
    public PluginHostState State { get; private set; } = PluginHostState.Starting;
    public string LastError { get; private set; } = "";
    public bool HasErrorOutput { get; private set; }

    public event Action<PluginHost>? StateChanged;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_process != null) throw new InvalidOperationException("插件宿主只能启动一次。");
        var package = PluginInstaller.PackageDirectory(_installation);
        var data = PluginInstaller.DataDirectory(_installation);
        Directory.CreateDirectory(data);
        var entry = Path.GetFullPath(Path.Combine(package, _manifest.Entrypoint.Replace('/', Path.DirectorySeparatorChar)));
        if (!entry.StartsWith(Path.GetFullPath(package) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("插件入口越出 package 目录。");
        if (!File.Exists(entry)) throw new FileNotFoundException("插件入口文件不存在。", entry);

        try
        {
            _process = _processFactory.Start(new PluginProcessStartInfo(entry, _manifest.Args, data));
            _stderrDrain = Task.Run(() => DrainStderrAsync(_process.StandardError, _cts.Token));
            _rpc = new JsonRpcDuplex(_process.StandardOutput, _process.StandardInput, "h-", (method, parameters, token) => _backend.HandleAsync(_installation.Id, method, parameters, token));
            _rpc.Closed += () => SetState(PluginHostState.Stopped, "插件 IPC 已断开。", onlyWhenRunning: true);
            _rpc.ProtocolError += error => SetState(PluginHostState.Failed, "插件协议错误：" + error, onlyWhenRunning: true);
            var initialize = new JsonObject
            {
                ["protocolVersion"] = PluginManifest.HostApiVersion,
                ["installationId"] = _installation.Id,
                ["dataDirectory"] = data,
                ["ui"] = UiJson(),
            };
            await _rpc.CallAsync("plugin.initialize", initialize, InitializeTimeout, ct).ConfigureAwait(false);
            _exitMonitor = Task.Run(MonitorExitAsync);
            _pingLoop = Task.Run(PingLoopAsync);
            SetState(PluginHostState.Running, "");
        }
        catch
        {
            await StopProcessAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task NotifyReadingButtonAsync(string buttonId, string emailId, string? panelId, CancellationToken ct = default) =>
        NotifyUiAsync("ui.readingButtonClicked", new JsonObject
        {
            ["buttonId"] = buttonId,
            ["emailId"] = emailId,
            ["panel"] = panelId,
        }, ct);

    public Task NotifyComposeButtonAsync(string buttonId, string? panelId, JsonObject? composeSnapshot, CancellationToken ct = default) =>
        NotifyUiAsync("ui.composeButtonClicked", new JsonObject
        {
            ["buttonId"] = buttonId,
            ["panel"] = panelId,
            ["compose"] = composeSnapshot,
        }, ct);

    public Task NotifyContextMenuAsync(string menuId, IReadOnlyList<string> emailIds, CancellationToken ct = default)
    {
        var ids = new JsonArray();
        foreach (var id in emailIds) ids.Add((JsonNode?)JsonValue.Create(id));
        return NotifyUiAsync("ui.contextMenuClicked", new JsonObject
        {
            ["menuId"] = menuId,
            ["emailIds"] = ids,
        }, ct);
    }

    public Task NotifyPanelOpenedAsync(string panelId, string? emailId, CancellationToken ct = default) =>
        NotifyUiAsync("ui.panelOpened", new JsonObject
        {
            ["panelId"] = panelId,
            ["emailId"] = emailId,
        }, ct);

    public Task NotifyPanelButtonAsync(string panelId, string buttonId, CancellationToken ct = default) =>
        NotifyUiAsync("ui.panelButtonClicked", new JsonObject
        {
            ["panelId"] = panelId,
            ["buttonId"] = buttonId,
        }, ct);

    private async Task NotifyUiAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        if (State is not (PluginHostState.Running or PluginHostState.Unresponsive) || _rpc == null)
            throw new InvalidOperationException("插件当前没有运行。");
        await _rpc.NotifyAsync(method, parameters, ct).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;
        try
        {
            if (_rpc != null)
                await _rpc.NotifyAsync("app.shutdown", new JsonObject(), ct).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        using var timeout = new CancellationTokenSource(ShutdownGrace);
        try
        {
            if (_process != null) await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _process?.KillEntireTree();
        }
        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_rpc != null) await _rpc.DisposeAsync().ConfigureAwait(false);
        if (_process != null)
        {
            if (!_process.HasExited)
            {
                try { _process.KillEntireTree(); } catch (InvalidOperationException) { }
            }
            await _process.DisposeAsync().ConfigureAwait(false);
        }
        SetState(PluginHostState.Stopped, Volatile.Read(ref _stopRequested) == 1 ? "插件已停止。" : LastError);
        _cts.Dispose();
    }

    private async Task MonitorExitAsync()
    {
        if (_process == null) return;
        try
        {
            await _process.WaitForExitAsync(_cts.Token).ConfigureAwait(false);
            if (!_cts.IsCancellationRequested)
                SetState(PluginHostState.Stopped, $"插件进程已退出，退出码 {_process.ExitCode?.ToString() ?? "未知"}。", onlyWhenRunning: true);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
    }

    private async Task PingLoopAsync()
    {
        var failures = 0;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_pingInterval, _time, _cts.Token).ConfigureAwait(false);
                if (_rpc == null) return;
                await _rpc.CallAsync("host.ping", new JsonObject(), _pingTimeout, _cts.Token).ConfigureAwait(false);
                failures = 0;
                if (State == PluginHostState.Unresponsive) SetState(PluginHostState.Running, "");
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                failures++;
                if (failures >= 3) SetState(PluginHostState.Unresponsive, "插件连续 3 次没有回应 host.ping。", onlyWhenRunning: true);
            }
        }
    }

    private async Task DrainStderrAsync(Stream stderr, CancellationToken ct)
    {
        var buffer = new byte[8192];
        try
        {
            while (await stderr.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false) != 0)
                HasErrorOutput = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
    }

    private async Task StopProcessAsync()
    {
        if (_process == null) return;
        try
        {
            if (!_process.HasExited) _process.KillEntireTree();
            await _process.DisposeAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void SetState(PluginHostState state, string error, bool onlyWhenRunning = false)
    {
        lock (_stateGate)
        {
            if (onlyWhenRunning && State is not (PluginHostState.Running or PluginHostState.Unresponsive)) return;
            if (State == PluginHostState.Stopped && state == PluginHostState.Stopped) return;
            State = state;
            LastError = error;
        }
        StateChanged?.Invoke(this);
    }

    private JsonObject UiJson()
    {
        JsonArray Buttons(IReadOnlyList<PluginUiButton> buttons)
        {
            var array = new JsonArray();
            foreach (var button in buttons)
                array.Add((JsonNode)new JsonObject
                {
                    ["id"] = button.Id,
                    ["title"] = button.Title,
                    ["panel"] = button.Panel,
                    ["readsComposeContext"] = button.ReadsComposeContext,
                });
            return array;
        }
        var menus = new JsonArray();
        foreach (var menu in _manifest.ContextMenus)
            menus.Add((JsonNode)new JsonObject { ["id"] = menu.Id, ["title"] = menu.Title });
        var panels = new JsonArray();
        foreach (var panel in _manifest.Panels)
            panels.Add((JsonNode)new JsonObject { ["id"] = panel.Id, ["title"] = panel.Title });
        return new JsonObject
        {
            ["readingButtons"] = Buttons(_manifest.ReadingButtons),
            ["composeButtons"] = Buttons(_manifest.ComposeButtons),
            ["contextMenus"] = menus,
            ["panels"] = panels,
        };
    }
}
