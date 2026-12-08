using System.Security.Cryptography;
using System.Text;
using KeeprawMail.Core.ExternalAccess;

namespace KeeprawMail.Core.Plugins;

public sealed class PluginInstallException(string message) : Exception(message);

public sealed record InstalledPlugin(PluginInstallation Installation, PluginManifest Manifest);

/// <summary>
/// 插件安装 / 哈希核对 / 启停 / 卸载。安装会把包复制到数据目录，实例 id 同时是 ExternalPrincipals 的 plugin 主体 id。
/// 不从原文件夹直接运行；安装实例默认停用且没有任何授权。
/// </summary>
public sealed class PluginInstaller
{
    private readonly string _dataRoot;
    private readonly PluginStore _plugins;
    private readonly ExternalPermissionStore _permissions;

    public PluginInstaller(string connectionString, string dataRoot)
    {
        _dataRoot = dataRoot;
        _plugins = new PluginStore(connectionString);
        _permissions = new ExternalPermissionStore(connectionString);
    }

    public string PluginsRoot => Path.Combine(_dataRoot, "Plugins");

    public async Task<InstalledPlugin> InstallAsync(string sourceDirectory, CancellationToken ct = default)
    {
        if (!Directory.Exists(sourceDirectory)) throw new PluginInstallException("插件文件夹不存在。");
        var manifestPath = Path.Combine(sourceDirectory, "plugin.json");
        if (!File.Exists(manifestPath)) throw new PluginInstallException("插件文件夹里缺少 plugin.json。");
        var manifestJson = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, ct).ConfigureAwait(false);
        PluginManifest manifest;
        try
        {
            manifest = PluginManifest.Parse(manifestJson);
        }
        catch (PluginManifestException ex)
        {
            throw new PluginInstallException(ex.Message);
        }
        var entry = Path.Combine(sourceDirectory, manifest.Entrypoint.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(entry)) throw new PluginInstallException("插件入口文件不存在：" + manifest.Entrypoint);

        var id = Guid.NewGuid().ToString("N");
        var installRoot = Path.Combine(PluginsRoot, id);
        var packageRoot = Path.Combine(installRoot, "package");
        try
        {
            CopyPackage(sourceDirectory, packageRoot);
            var hash = await ComputePackageHashAsync(packageRoot, ct).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var installation = new PluginInstallation(id, manifest.Id, manifest.Name, manifest.Version, hash, installRoot, PluginInstallationStatuses.Ready, "", manifestJson, now, now);
            await _plugins.InsertAsync(installation, ct).ConfigureAwait(false);
            await _permissions.CreatePrincipalAsync(ExternalPrincipalTypes.Plugin, manifest.Name, ct, id).ConfigureAwait(false);
            return new InstalledPlugin(installation, manifest);
        }
        catch
        {
            try { if (Directory.Exists(installRoot)) Directory.Delete(installRoot, recursive: true); } catch (IOException) { }
            throw;
        }
    }

    public async Task<InstalledPlugin?> GetAsync(string id, CancellationToken ct = default)
    {
        var installation = await _plugins.GetAsync(id, ct).ConfigureAwait(false);
        return installation == null ? null : new InstalledPlugin(installation, PluginManifest.Parse(installation.ManifestJson));
    }

    public async Task<IReadOnlyList<InstalledPlugin>> ListAsync(CancellationToken ct = default)
    {
        var rows = await _plugins.ListAsync(ct).ConfigureAwait(false);
        var result = new List<InstalledPlugin>();
        foreach (var row in rows)
            result.Add(new InstalledPlugin(row, PluginManifest.Parse(row.ManifestJson)));
        return result;
    }

    /// <summary>重新计算 package 哈希；变化时停用主体并把状态改成 hash_mismatch。</summary>
    public async Task<bool> VerifyAsync(PluginInstallation installation, CancellationToken ct = default)
    {
        var package = Path.Combine(installation.InstallPath, "package");
        if (!Directory.Exists(package))
        {
            await MarkBrokenAsync(installation.Id, PluginInstallationStatuses.HashMismatch, "插件 package 目录不存在。", ct).ConfigureAwait(false);
            return false;
        }
        var actual = await ComputePackageHashAsync(package, ct).ConfigureAwait(false);
        if (!string.Equals(actual, installation.PackageHash, StringComparison.OrdinalIgnoreCase))
        {
            await MarkBrokenAsync(installation.Id, PluginInstallationStatuses.HashMismatch, "插件文件哈希与安装时不同，需要重新确认。", ct).ConfigureAwait(false);
            return false;
        }
        if (installation.Status == PluginInstallationStatuses.HashMismatch)
            await _plugins.UpdateStatusAsync(installation.Id, PluginInstallationStatuses.NeedsReconfirm, "请确认插件文件未被替换后再启用。", ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>用户明确核对当前文件后重新确认：把当前包哈希作为新的信任基线。更新插件请优先走 UpdateAsync。</summary>
    public async Task ReconfirmAsync(string id, CancellationToken ct = default)
    {
        var installation = await RequireAsync(id, ct).ConfigureAwait(false);
        var package = PackageDirectory(installation);
        var hash = await ComputePackageHashAsync(package, ct).ConfigureAwait(false);
        await _plugins.UpdateInstallAsync(installation with
        {
            PackageHash = hash,
            Status = PluginInstallationStatuses.Ready,
            LastError = "",
            UpdatedAt = DateTimeOffset.UtcNow,
        }, ct).ConfigureAwait(false);
    }

    public async Task SetEnabledAsync(string id, bool enabled, CancellationToken ct = default)
    {
        var installation = await RequireAsync(id, ct).ConfigureAwait(false);
        if (enabled)
        {
            if (!await VerifyAsync(installation, ct).ConfigureAwait(false))
                throw new PluginInstallException("插件文件已变化，必须重新确认后才能启用。");
            var current = await RequireAsync(id, ct).ConfigureAwait(false);
            if (current.Status != PluginInstallationStatuses.Ready)
                throw new PluginInstallException("插件需要重新确认后才能启用。");
        }
        await _permissions.SetEnabledAsync(ExternalPrincipalTypes.Plugin, id, enabled, ct).ConfigureAwait(false);
    }

    /// <summary>用同一个 manifest id 的新包替换 package。调用方必须先停止插件进程；实例与未撤销授权保留。</summary>
    public async Task<InstalledPlugin> UpdateAsync(string id, string sourceDirectory, CancellationToken ct = default)
    {
        var installation = await RequireAsync(id, ct).ConfigureAwait(false);
        var manifestPath = Path.Combine(sourceDirectory, "plugin.json");
        if (!File.Exists(manifestPath)) throw new PluginInstallException("更新文件夹里缺少 plugin.json。");
        var manifestJson = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, ct).ConfigureAwait(false);
        var manifest = PluginManifest.Parse(manifestJson);
        if (!string.Equals(manifest.Id, installation.ManifestId, StringComparison.Ordinal))
            throw new PluginInstallException("更新包的插件 id 与已安装实例不同。请卸载后重新安装，不要复用授权。");
        if (!File.Exists(Path.Combine(sourceDirectory, manifest.Entrypoint.Replace('/', Path.DirectorySeparatorChar))))
            throw new PluginInstallException("插件入口文件不存在：" + manifest.Entrypoint);

        var package = Path.Combine(installation.InstallPath, "package");
        if (Directory.Exists(package)) Directory.Delete(package, recursive: true);
        CopyPackage(sourceDirectory, package);
        var hash = await ComputePackageHashAsync(package, ct).ConfigureAwait(false);
        await _plugins.UpdateInstallAsync(installation with
        {
            Version = manifest.Version,
            PackageHash = hash,
            Status = PluginInstallationStatuses.Ready,
            LastError = "",
            ManifestJson = manifestJson,
            UpdatedAt = DateTimeOffset.UtcNow,
        }, ct).ConfigureAwait(false);
        return new InstalledPlugin(await RequireAsync(id, ct).ConfigureAwait(false), manifest);
    }

    public async Task UninstallAsync(string id, Func<string, CancellationToken, Task> stopProcess, Func<string, string, CancellationToken, Task> deleteSecret, CancellationToken ct = default)
    {
        var installation = await RequireAsync(id, ct).ConfigureAwait(false);
        await stopProcess(id, ct).ConfigureAwait(false);
        var manifest = PluginManifest.Parse(installation.ManifestJson);
        foreach (var setting in manifest.Settings.Where(s => s.Type == "secret"))
            await deleteSecret(id, setting.Key, ct).ConfigureAwait(false);
        await _permissions.DeletePrincipalAsync(ExternalPrincipalTypes.Plugin, id, ct).ConfigureAwait(false);
        await _plugins.DeleteAsync(id, ct).ConfigureAwait(false);
        if (Directory.Exists(installation.InstallPath)) Directory.Delete(installation.InstallPath, recursive: true);
    }

    public async Task<PluginInstallation> RequireAsync(string id, CancellationToken ct = default) =>
        await _plugins.GetAsync(id, ct).ConfigureAwait(false) ?? throw new PluginInstallException("插件不存在。");

    public static string PackageDirectory(PluginInstallation installation) => Path.Combine(installation.InstallPath, "package");
    public static string DataDirectory(PluginInstallation installation) => Path.Combine(installation.InstallPath, "data");

    private async Task MarkBrokenAsync(string id, string status, string error, CancellationToken ct)
    {
        await _permissions.SetEnabledAsync(ExternalPrincipalTypes.Plugin, id, false, ct).ConfigureAwait(false);
        await _plugins.UpdateStatusAsync(id, status, error, ct).ConfigureAwait(false);
    }

    private static void CopyPackage(string source, string target)
    {
        var sourceFull = Path.GetFullPath(source);
        var targetFull = Path.GetFullPath(target);
        Directory.CreateDirectory(targetFull);
        foreach (var path in Directory.EnumerateFileSystemEntries(sourceFull, "*", SearchOption.AllDirectories))
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.LinkTarget != null) throw new PluginInstallException("插件包不能包含符号链接 / junction：" + Path.GetRelativePath(sourceFull, path));
            var relative = Path.GetRelativePath(sourceFull, path).Replace(Path.DirectorySeparatorChar, '/');
            PluginManifest.ValidatePackageRelativePath(relative);
            var destination = Path.GetFullPath(Path.Combine(targetFull, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(targetFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new PluginInstallException("插件包路径越出安装目录。");
            if (Directory.Exists(path)) Directory.CreateDirectory(destination);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(path, destination, overwrite: true);
            }
        }
    }

    /// <summary>确定性包哈希：按相对路径排序，把路径字节、长度和文件内容一起写入 SHA256。</summary>
    public static async Task<string> ComputePackageHashAsync(string packageRoot, CancellationToken ct = default)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = Directory.EnumerateFiles(packageRoot, "*", SearchOption.AllDirectories)
            .OrderBy(p => Path.GetRelativePath(packageRoot, p).Replace(Path.DirectorySeparatorChar, '/'), StringComparer.Ordinal)
            .ToList();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(packageRoot, file).Replace(Path.DirectorySeparatorChar, '/');
            var pathBytes = Encoding.UTF8.GetBytes(relative);
            sha.AppendData(BitConverter.GetBytes(pathBytes.Length));
            sha.AppendData(pathBytes);
            var length = new FileInfo(file).Length;
            sha.AppendData(BitConverter.GetBytes(length));
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                sha.AppendData(buffer.AsSpan(0, read));
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}
