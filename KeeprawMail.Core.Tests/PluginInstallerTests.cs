using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Plugins;
using KeeprawMail.Core.Tests.Sync;

namespace KeeprawMail.Core.Tests;

/// <summary>插件清单、安装复制、哈希核对、默认停用和卸载清理测试。</summary>
public class PluginInstallerTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();

    public async Task InitializeAsync() => await _db.Repo.EnsureSchemaAsync();
    public Task DisposeAsync() { _db.Dispose(); return Task.CompletedTask; }

    [Fact]
    public async Task SchemaV13_CreatesPluginTables_Idempotently()
    {
        Assert.Equal(14, await _db.ScalarAsync("PRAGMA user_version"));
        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PluginInstallations'"));
        Assert.Equal(1, await _db.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PluginSettings'"));
        await _db.Repo.EnsureSchemaAsync();
        Assert.Equal(14, await _db.ScalarAsync("PRAGMA user_version"));
    }

    [Fact]
    public async Task Install_CopiesPackage_ComputesHash_AndCreatesDisabledPrincipal()
    {
        var source = await CreatePackageAsync();
        var installer = new PluginInstaller(_db.Cs, _db.Root);

        var installed = await installer.InstallAsync(source);

        Assert.Equal("dev.test.plugin", installed.Manifest.Id);
        Assert.True(File.Exists(Path.Combine(installed.Installation.InstallPath, "package", "test-plugin.exe")));
        Assert.True(Directory.Exists(Path.Combine(installed.Installation.InstallPath)));
        Assert.Equal(PluginInstallationStatuses.Ready, installed.Installation.Status);
        Assert.Equal(64, installed.Installation.PackageHash.Length);
        var principal = await new ExternalPermissionStore(_db.Cs).GetPrincipalAsync(ExternalPrincipalTypes.Plugin, installed.Installation.Id);
        Assert.NotNull(principal);
        Assert.False(principal!.Enabled);
        Assert.Empty(await new ExternalPermissionStore(_db.Cs).GetGrantsAsync(ExternalPrincipalTypes.Plugin, installed.Installation.Id));
    }

    [Fact]
    public async Task Manifest_RejectsPathTraversalUnknownPermissionAndMissingEntry()
    {
        var badTraversal = await CreatePackageAsync(manifestMutator: json => json.Replace("test-plugin.exe", "../evil.exe"));
        await Assert.ThrowsAsync<PluginInstallException>(() => new PluginInstaller(_db.Cs, _db.Root).InstallAsync(badTraversal));

        var badPermission = await CreatePackageAsync(manifestMutator: json => json.Replace("mail.body.read", "mail.everything"));
        await Assert.ThrowsAsync<PluginInstallException>(() => new PluginInstaller(_db.Cs, _db.Root).InstallAsync(badPermission));

        var missing = await CreatePackageAsync(writeExe: false);
        var ex = await Assert.ThrowsAsync<PluginInstallException>(() => new PluginInstaller(_db.Cs, _db.Root).InstallAsync(missing));
        Assert.Contains("入口文件", ex.Message);
    }

    [Fact]
    public async Task HashMismatch_DisablesPlugin_UntilReconfirmed()
    {
        var source = await CreatePackageAsync();
        var installer = new PluginInstaller(_db.Cs, _db.Root);
        var installed = await installer.InstallAsync(source);
        var permissions = new ExternalPermissionStore(_db.Cs);
        await installer.SetEnabledAsync(installed.Installation.Id, true);
        Assert.True((await permissions.GetPrincipalAsync(ExternalPrincipalTypes.Plugin, installed.Installation.Id))!.Enabled);

        await File.AppendAllTextAsync(Path.Combine(installed.Installation.InstallPath, "package", "test-plugin.exe"), "changed");

        Assert.False(await installer.VerifyAsync(installed.Installation));
        var principal = await permissions.GetPrincipalAsync(ExternalPrincipalTypes.Plugin, installed.Installation.Id);
        Assert.False(principal!.Enabled);
        var broken = await installer.RequireAsync(installed.Installation.Id);
        Assert.Equal(PluginInstallationStatuses.HashMismatch, broken.Status);
        await Assert.ThrowsAsync<PluginInstallException>(() => installer.SetEnabledAsync(installed.Installation.Id, true));
    }

    [Fact]
    public async Task SecretSettingMarker_DoesNotStoreSecretValueInSqlite()
    {
        var source = await CreatePackageAsync();
        var installer = new PluginInstaller(_db.Cs, _db.Root);
        var installed = await installer.InstallAsync(source);
        var store = new PluginStore(_db.Cs);

        await store.SetSettingAsync(installed.Installation.Id, "apiKey", "super-secret", isSecret: true);

        var row = Assert.Single(await store.GetSettingsAsync(installed.Installation.Id));
        Assert.True(row.IsSecret);
        Assert.Equal("", row.Value);
        Assert.Equal(0, await _db.ScalarAsync("SELECT COUNT(*) FROM PluginSettings WHERE Value='super-secret'"));
    }

    [Fact]
    public async Task UpdateSameManifestId_KeepsInstanceAndGrant_ReplacesHash()
    {
        var source = await CreatePackageAsync();
        var installer = new PluginInstaller(_db.Cs, _db.Root);
        var installed = await installer.InstallAsync(source);
        var permissions = new ExternalPermissionStore(_db.Cs);
        await installer.SetEnabledAsync(installed.Installation.Id, true);
        await permissions.SetGrantAsync(ExternalPrincipalTypes.Plugin, installed.Installation.Id, ExternalCapabilities.MailBodyRead, null, true);
        var updatedSource = await CreatePackageAsync(manifestMutator: json => json.Replace("0.1.0", "0.2.0"));
        await File.AppendAllTextAsync(Path.Combine(updatedSource, "test-plugin.exe"), "new");

        var updated = await installer.UpdateAsync(installed.Installation.Id, updatedSource);

        Assert.Equal(installed.Installation.Id, updated.Installation.Id);
        Assert.Equal("0.2.0", updated.Installation.Version);
        Assert.NotEqual(installed.Installation.PackageHash, updated.Installation.PackageHash);
        Assert.True(await permissions.IsGrantedAsync(ExternalPrincipalTypes.Plugin, installed.Installation.Id, ExternalCapabilities.MailBodyRead, "any"));

        var other = await CreatePackageAsync(manifestMutator: json => json.Replace("dev.test.plugin", "dev.other.plugin"));
        await Assert.ThrowsAsync<PluginInstallException>(() => installer.UpdateAsync(installed.Installation.Id, other));
    }

    [Fact]
    public async Task Uninstall_StopsProcess_DeletesSecretsGrantsRowsAndDirectory()
    {
        var source = await CreatePackageAsync();
        var installer = new PluginInstaller(_db.Cs, _db.Root);
        var installed = await installer.InstallAsync(source);
        var permissions = new ExternalPermissionStore(_db.Cs);
        await permissions.SetGrantAsync(ExternalPrincipalTypes.Plugin, installed.Installation.Id, ExternalCapabilities.MailBodyRead, null, true);
        var stopped = 0;
        var deletedSecrets = new List<string>();

        await installer.UninstallAsync(
            installed.Installation.Id,
            (_, _) => { stopped++; return Task.CompletedTask; },
            (_, key, _) => { deletedSecrets.Add(key); return Task.CompletedTask; });

        Assert.Equal(1, stopped);
        Assert.Contains("apiKey", deletedSecrets);
        Assert.Null(await permissions.GetPrincipalAsync(ExternalPrincipalTypes.Plugin, installed.Installation.Id));
        Assert.Empty(await new PluginStore(_db.Cs).ListAsync());
        Assert.False(Directory.Exists(installed.Installation.InstallPath));
    }

    private async Task<string> CreatePackageAsync(Func<string, string>? manifestMutator = null, bool writeExe = true)
    {
        var dir = Path.Combine(_db.Root, "src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var json = """
        {
          "schemaVersion": 1,
          "id": "dev.test.plugin",
          "name": "测试插件",
          "version": "0.1.0",
          "description": "测试",
          "entrypoint": "test-plugin.exe",
          "args": ["--stdio"],
          "minHostApiVersion": 1,
          "permissions": [
            { "capability": "mail.body.read", "reason": "读当前邮件" },
            { "capability": "network.fetch", "reason": "调用用户接口" }
          ],
          "settings": [
            { "key": "endpoint", "title": "AI 接口地址", "type": "url", "required": true },
            { "key": "apiKey", "title": "API Key", "type": "secret", "required": true }
          ],
          "ui": {
            "readingButtons": [ { "id": "summarize", "title": "总结此邮件", "panel": "summary" } ],
            "composeButtons": [],
            "contextMenus": [],
            "panels": [ { "id": "summary", "title": "AI 摘要" } ]
          }
        }
        """;
        if (manifestMutator != null) json = manifestMutator(json);
        await File.WriteAllTextAsync(Path.Combine(dir, "plugin.json"), json);
        if (writeExe) await File.WriteAllBytesAsync(Path.Combine(dir, "test-plugin.exe"), new byte[] { 1, 2, 3 });
        return dir;
    }
}
