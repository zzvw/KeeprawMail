using System.Diagnostics;

namespace KeeprawMail.Core.Plugins;

public sealed record PluginProcessStartInfo(
    string Entrypoint,
    IReadOnlyList<string> Args,
    string WorkingDirectory);

public interface IPluginProcess : IAsyncDisposable
{
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    Task WaitForExitAsync(CancellationToken ct = default);
    void KillEntireTree();
}

public interface IPluginProcessFactory
{
    IPluginProcess Start(PluginProcessStartInfo startInfo);
}

/// <summary>
/// 用固定 exe 路径和 ArgumentList 启动插件，不经过 shell；清空继承环境变量，只保留运行桌面 exe 必需的白名单变量。
/// </summary>
public sealed class DefaultPluginProcessFactory : IPluginProcessFactory
{
    public IPluginProcess Start(PluginProcessStartInfo startInfo)
    {
        var psi = new ProcessStartInfo
        {
            FileName = startInfo.Entrypoint,
            WorkingDirectory = startInfo.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in startInfo.Args) psi.ArgumentList.Add(arg);
        psi.Environment.Clear();
        CopyEnvironment(psi, "SystemRoot");
        CopyEnvironment(psi, "TEMP");
        CopyEnvironment(psi, "TMP");
        if (!OperatingSystem.IsWindows())
        {
            CopyEnvironment(psi, "PATH");
            CopyEnvironment(psi, "HOME");
            CopyEnvironment(psi, "DOTNET_ROOT");
        }
        var process = Process.Start(psi) ?? throw new InvalidOperationException("插件进程启动失败。");
        return new DotNetPluginProcess(process);
    }

    private static void CopyEnvironment(ProcessStartInfo psi, string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(value)) psi.Environment[name] = value;
    }

    private sealed class DotNetPluginProcess(Process process) : IPluginProcess
    {
        public Stream StandardInput => process.StandardInput.BaseStream;
        public Stream StandardOutput => process.StandardOutput.BaseStream;
        public Stream StandardError => process.StandardError.BaseStream;
        public bool HasExited => process.HasExited;
        public int? ExitCode => process.HasExited ? process.ExitCode : null;
        public Task WaitForExitAsync(CancellationToken ct = default) => process.WaitForExitAsync(ct);

        public void KillEntireTree()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            process.Dispose();
        }
    }
}
