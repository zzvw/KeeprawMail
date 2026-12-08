using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Backup;

public sealed class BackupRestoreException : Exception
{
    public BackupRestoreException(string message) : base(message) { }
    public BackupRestoreException(string message, Exception inner) : base(message, inner) { }
}

public sealed record BackupExportResult(string ZipPath, int Accounts, int EmailFiles, bool CredentialsIncluded);
public sealed record BackupImportResult(int Accounts, int Emails, int Settings, int CredentialsRestored, IReadOnlyList<string> AccountsMissingCredentials);

/// <summary>
/// 通用 ZIP 备份。ZIP 内只放标准文件：SQLite 快照、settings.json、按账号/文件夹组织的标准 .eml、manifest.json；
/// 凭据默认完全不写入。用户明确输入备份密码时，凭据键和值先用 AES-256-GCM 加密成 credentials.bin。
/// 导入是幂等合并：同账号、同邮件重复导入不会产生第二份，也不会清空目标里已有的凭据。
/// </summary>
public sealed partial class MailBackupService
{
    public const string ManifestEntryName = "manifest.json";
    public const string DatabaseEntryName = "keepraw.db";
    public const string SettingsEntryName = "settings.json";
    public const string CredentialsEntryName = "credentials.bin";
    public const string EmailsPrefix = "Emails/";
    public const string PluginsPrefix = "Plugins/";

    private readonly string _connectionString;
    private readonly RawMailStore _rawMail;
    private readonly AccountSecretsService? _secrets;
    private readonly string _pluginsRoot;

    public MailBackupService(string connectionString, RawMailStore rawMail, AccountSecretsService? secrets = null, string? pluginsRoot = null)
    {
        _connectionString = connectionString;
        _rawMail = rawMail;
        _secrets = secrets;
        var dataRoot = Directory.GetParent(rawMail.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName ?? rawMail.Root;
        _pluginsRoot = pluginsRoot ?? Path.Combine(dataRoot, "Plugins");
    }

    public async Task<BackupExportResult> ExportAsync(string zipPath, string? credentialsPassword = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(zipPath)) throw new ArgumentException("备份文件路径不能为空。", nameof(zipPath));
        var includeCredentials = credentialsPassword != null;
        if (credentialsPassword != null && credentialsPassword.Length == 0)
            throw new BackupRestoreException("导出凭据需要输入备份密码。");
        if (includeCredentials && _secrets == null)
            throw new BackupRestoreException("当前没有可用的凭据存储，不能导出凭据。");

        var fullZipPath = Path.GetFullPath(zipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullZipPath)!);
        var snapshot = Path.Combine(Path.GetTempPath(), "keeprawmail-backup-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await SnapshotDatabaseAsync(snapshot, ct).ConfigureAwait(false);
            await SanitizeSnapshotAsync(snapshot, ct).ConfigureAwait(false);

            var accounts = await ReadAccountsAsync(snapshot, ct).ConfigureAwait(false);
            var settings = await ReadSettingsAsync(snapshot, ct).ConfigureAwait(false);
            var files = _rawMail.EnumerateMessages().ToList();
            var pluginFiles = Directory.Exists(_pluginsRoot)
                ? Directory.EnumerateFiles(_pluginsRoot, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();

            string? encryptedCredentials = null;
            if (includeCredentials)
            {
                var plain = await ExportCredentialsJsonAsync(accounts, ct).ConfigureAwait(false);
                encryptedCredentials = PasswordProtectedPayload.Protect(Encoding.UTF8.GetBytes(plain), credentialsPassword!);
            }

            await using (var zipStream = new FileStream(fullZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                var manifest = new JsonObject
                {
                    ["format"] = "keeprawmail-backup",
                    ["version"] = 1,
                    ["createdAt"] = DateTimeOffset.UtcNow.ToString("o"),
                    ["accounts"] = accounts.Count,
                    ["emailFiles"] = files.Count,
                    ["pluginFiles"] = pluginFiles.Count,
                    ["credentials"] = includeCredentials ? "password-aes-256-gcm" : "not-included",
                };
                await WriteTextEntryAsync(zip, ManifestEntryName, manifest.ToJsonString(), ct).ConfigureAwait(false);
                await WriteBytesEntryAsync(zip, DatabaseEntryName, await File.ReadAllBytesAsync(snapshot, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                await WriteTextEntryAsync(zip, SettingsEntryName, SettingsToJson(settings), ct).ConfigureAwait(false);
                if (encryptedCredentials != null)
                    await WriteTextEntryAsync(zip, CredentialsEntryName, encryptedCredentials, ct).ConfigureAwait(false);

                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var entryName = EmailsPrefix + ToZipRelativePath(Path.GetRelativePath(_rawMail.Root, file.Path));
                    var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                    await using var output = entry.Open();
                    await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
                foreach (var file in pluginFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    var entryName = PluginsPrefix + ToZipRelativePath(Path.GetRelativePath(_pluginsRoot, file));
                    var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                    await using var output = entry.Open();
                    await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }
            }

            return new BackupExportResult(fullZipPath, accounts.Count, files.Count, includeCredentials);
        }
        finally
        {
            try { if (File.Exists(snapshot)) File.Delete(snapshot); } catch (IOException) { }
        }
    }

    public async Task<BackupImportResult> ImportAsync(string zipPath, string? credentialsPassword = null, CancellationToken ct = default)
    {
        if (!File.Exists(zipPath)) throw new BackupRestoreException("备份文件不存在：" + zipPath);
        using var zip = ZipFile.OpenRead(zipPath);
        var manifestEntry = zip.GetEntry(ManifestEntryName) ?? throw new BackupRestoreException("这不是 KeeprawMail 备份：缺少 manifest.json。");
        var manifestText = await ReadEntryTextAsync(manifestEntry, ct).ConfigureAwait(false);
        JsonObject manifest;
        try
        {
            manifest = JsonNode.Parse(manifestText) as JsonObject ?? throw new BackupRestoreException("备份 manifest 格式无效。");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new BackupRestoreException("备份 manifest 格式无效。", ex);
        }
        if ((string?)manifest["format"] != "keeprawmail-backup" || (int?)manifest["version"] != 1)
            throw new BackupRestoreException("备份格式或版本不受支持。");

        foreach (var entry in zip.Entries)
            ValidateEntryName(entry.FullName);

        // 先验证凭据密码。密码错误时在任何数据写入前明确失败，不会留下半次导入。
        List<(string Key, string Value)>? credentials = null;
        var credentialsEntry = zip.GetEntry(CredentialsEntryName);
        if (credentialsEntry != null)
        {
            if (credentialsPassword == null)
            {
                credentials = new List<(string Key, string Value)>();
            }
            else
            {
                try
                {
                    var encrypted = await ReadEntryTextAsync(credentialsEntry, ct).ConfigureAwait(false);
                    var plain = PasswordProtectedPayload.Unprotect(encrypted, credentialsPassword);
                    try
                    {
                        credentials = ParseCredentialsJson(Encoding.UTF8.GetString(plain));
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(plain);
                    }
                }
                catch (CryptographicException ex)
                {
                    throw new BackupRestoreException("备份密码不正确，或加密凭据数据已损坏。", ex);
                }
                catch (System.Text.Json.JsonException ex)
                {
                    throw new BackupRestoreException("加密凭据内容格式无效。", ex);
                }
            }
        }

        var databaseEntry = zip.GetEntry(DatabaseEntryName) ?? throw new BackupRestoreException("备份中缺少 keepraw.db。");
        var tempDb = Path.Combine(Path.GetTempPath(), "keeprawmail-restore-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using (var input = databaseEntry.Open())
            await using (var output = new FileStream(tempDb, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await input.CopyToAsync(output, ct).ConfigureAwait(false);

            var accounts = await ReadAccountsAsync(tempDb, ct).ConfigureAwait(false);
            var emails = await ReadEmailsAsync(tempDb, ct).ConfigureAwait(false);
            var settings = zip.GetEntry(SettingsEntryName) is { } settingsEntry
                ? await ReadSettingsJsonAsync(settingsEntry, ct).ConfigureAwait(false)
                : await ReadSettingsAsync(tempDb, ct).ConfigureAwait(false);

            var writtenFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var usedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!entry.FullName.StartsWith(EmailsPrefix, StringComparison.Ordinal) || !entry.FullName.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
                    continue;
                var relative = entry.FullName[EmailsPrefix.Length..];
                if (relative.Length == 0) continue;
                var target = SafeTargetPath(relative);
                if (!usedTargets.Add(target))
                    throw new BackupRestoreException("备份中有重复的邮件文件：" + relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var tmp = target + ".restore-" + Guid.NewGuid().ToString("N");
                try
                {
                    await using (var input = entry.Open())
                    await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                        await input.CopyToAsync(output, ct).ConfigureAwait(false);
                    if (new FileInfo(tmp).Length == 0) throw new BackupRestoreException("备份中有空的邮件文件：" + relative);
                    if (File.Exists(target))
                    {
                        if (!await SameFileContentAsync(target, tmp, ct).ConfigureAwait(false))
                            throw new BackupRestoreException("目标数据目录已有同位置但内容不同的邮件，为避免覆盖现有数据已停止恢复：" + relative);
                    }
                    else
                    {
                        File.Move(tmp, target);
                    }
                    writtenFiles[NormalizeZipRelative(relative)] = target;
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
                }
            }

            var pluginFileCount = 0;
            var usedPluginTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!entry.FullName.StartsWith(PluginsPrefix, StringComparison.Ordinal) || entry.FullName.EndsWith("/", StringComparison.Ordinal))
                    continue;
                var relative = entry.FullName[PluginsPrefix.Length..];
                if (relative.Length == 0) continue;
                var target = SafePluginTargetPath(relative);
                if (!usedPluginTargets.Add(target))
                    throw new BackupRestoreException("备份中有重复的插件文件：" + relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var tmp = target + ".restore-" + Guid.NewGuid().ToString("N");
                try
                {
                    await using (var input = entry.Open())
                    await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                        await input.CopyToAsync(output, ct).ConfigureAwait(false);
                    if (File.Exists(target))
                    {
                        if (!await SameFileContentAsync(target, tmp, ct).ConfigureAwait(false))
                            throw new BackupRestoreException("目标数据目录已有同位置但内容不同的插件文件，为避免覆盖现有插件已停止恢复：" + relative);
                    }
                    else
                    {
                        File.Move(tmp, target);
                    }
                    pluginFileCount++;
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
                }
            }

            foreach (var account in accounts)
                await UpsertAccountAsync(account, ct).ConfigureAwait(false);
            var settingsWritten = await UpsertSettingsAsync(settings, ct).ConfigureAwait(false);

            await UpsertEmailsAndSyncStatesAsync(tempDb, emails, writtenFiles, ct).ConfigureAwait(false);
            await ImportPluginRowsAsync(tempDb, ct).ConfigureAwait(false);

            var credentialsRestored = 0;
            if (credentials is { Count: > 0 })
            {
                if (_secrets == null)
                    throw new BackupRestoreException("当前没有可用的凭据存储，不能恢复凭据。");
                foreach (var (key, value) in credentials)
                {
                    await _secrets.Store.SetAsync(key, value, ct).ConfigureAwait(false);
                    credentialsRestored++;
                }
            }

            var missing = await FindMissingCredentialsAsync(accounts, ct).ConfigureAwait(false);
            return new BackupImportResult(accounts.Count, emails.Count, settingsWritten, credentialsRestored, missing);
        }
        finally
        {
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch (IOException) { }
        }
    }

    private async Task SnapshotDatabaseAsync(string snapshot, CancellationToken ct)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "VACUUM INTO '" + snapshot.Replace("'", "''", StringComparison.Ordinal) + "'";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task SanitizeSnapshotAsync(string snapshot, CancellationToken ct)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Pooling = false }.ConnectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE Accounts SET Password = '', OAuthToken = '', RefreshToken = ''";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        // UPDATE 只改变逻辑内容，SQLite 空闲页可能仍留有旧明文字节；重建快照文件，确保未勾选导出凭据时 ZIP 里没有可恢复明文。
        cmd.CommandText = "VACUUM";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        using var check = c.CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        var result = (await check.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            throw new BackupRestoreException("数据库快照完整性检查失败，未创建备份。");
    }

    private async Task<string> ExportCredentialsJsonAsync(List<BackupAccount> accounts, CancellationToken ct)
    {
        var items = new JsonArray();
        async Task AddIfPresentAsync(string key)
        {
            var value = await _secrets!.Store.GetAsync(key, ct).ConfigureAwait(false);
            if (value != null)
                items.Add((JsonNode)new JsonObject { ["key"] = key, ["value"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) });
        }

        await AddIfPresentAsync(CredentialKeys.GlobalProxyAuth);
        foreach (var account in accounts)
        {
            if (account.AuthType == AccountAuthTypes.OAuth2)
                await AddIfPresentAsync(CredentialKeys.OAuthTokens(account.Id));
            else
                await AddIfPresentAsync(CredentialKeys.Password(account.Id));
            await AddIfPresentAsync(CredentialKeys.AccountProxyAuth(account.Id));
        }
        foreach (var (installationId, key) in await ReadPluginSecretKeysAsync(ct).ConfigureAwait(false))
            await AddIfPresentAsync(CredentialKeys.PluginSetting(installationId, key));
        return new JsonObject { ["version"] = 1, ["items"] = items }.ToJsonString();
    }


    private async Task<List<(string InstallationId, string Key)>> ReadPluginSecretKeysAsync(CancellationToken ct)
    {
        var result = new List<(string InstallationId, string Key)>();
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var exists = c.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='PluginSettings'";
        if (Convert.ToInt32(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false)) == 0) return result;
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT InstallationId, Key FROM PluginSettings WHERE IsSecret=1 ORDER BY InstallationId, Key";
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) result.Add((r.GetString(0), r.GetString(1)));
        return result;
    }

    private static List<(string Key, string Value)> ParseCredentialsJson(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new BackupRestoreException("加密凭据内容格式无效。");
        if ((int?)root["version"] != 1 || root["items"] is not JsonArray items)
            throw new BackupRestoreException("加密凭据内容格式无效。");
        var result = new List<(string Key, string Value)>();
        foreach (var node in items)
        {
            if (node is not JsonObject item) throw new BackupRestoreException("加密凭据内容格式无效。");
            var key = (string?)item["key"];
            var encoded = (string?)item["value"];
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(encoded)) throw new BackupRestoreException("加密凭据内容格式无效。");
            result.Add((key, Encoding.UTF8.GetString(Convert.FromBase64String(encoded))));
        }
        return result;
    }

    private async Task<List<string>> FindMissingCredentialsAsync(IReadOnlyList<BackupAccount> accounts, CancellationToken ct)
    {
        var missing = new List<string>();
        if (_secrets == null)
            return accounts.Select(a => a.Email).ToList();
        foreach (var account in accounts)
        {
            var present = account.AuthType == AccountAuthTypes.OAuth2
                ? await _secrets.Store.GetAsync(CredentialKeys.OAuthTokens(account.Id), ct).ConfigureAwait(false) != null
                : await _secrets.Store.GetAsync(CredentialKeys.Password(account.Id), ct).ConfigureAwait(false) != null;
            if (!present) missing.Add(account.Email);
        }
        return missing;
    }

    /// <summary>
    /// 恢复插件安装与授权元数据。ZIP 是可替换文件，恢复后主体强制停用、安装状态强制 needs_reconfirm；
    /// 用户必须在设置页核对哈希和权限后重新确认 / 启用，绝不因为导入备份就直接运行 exe。
    /// </summary>
    private async Task ImportPluginRowsAsync(string tempDb, CancellationToken ct)
    {
        var installations = new List<BackupPluginInstallation>();
        using (var source = OpenReadOnly(tempDb))
        {
            await source.OpenAsync(ct).ConfigureAwait(false);
            if (!await TableExistsAsync(source, "PluginInstallations", ct).ConfigureAwait(false)) return;
            using (var cmd = source.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, ManifestId, Name, Version, PackageHash, Status, IFNULL(LastError,''), ManifestJson, CreatedAt, UpdatedAt FROM PluginInstallations";
                using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    installations.Add(new BackupPluginInstallation(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8), r.GetString(9)));
            }
            foreach (var plugin in installations)
            {
                using (var cmd = source.CreateCommand())
                {
                    cmd.CommandText = "SELECT Capability, AccountId, CreatedAt FROM ExternalPermissionGrants WHERE PrincipalType='plugin' AND PrincipalId=$Id";
                    cmd.Parameters.AddWithValue("$Id", plugin.Id);
                    using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                        plugin.Grants.Add(new BackupPluginGrant(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2)));
                }
                using (var cmd = source.CreateCommand())
                {
                    cmd.CommandText = "SELECT NormalizedUrl, CreatedAt FROM ExternalNetworkGrants WHERE PrincipalType='plugin' AND PrincipalId=$Id";
                    cmd.Parameters.AddWithValue("$Id", plugin.Id);
                    using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                        plugin.NetworkGrants.Add(new BackupPluginNetworkGrant(r.GetString(0), r.GetString(1)));
                }
                if (await TableExistsAsync(source, "PluginSettings", ct).ConfigureAwait(false))
                {
                    using var cmd = source.CreateCommand();
                    cmd.CommandText = "SELECT Key, Value, IsSecret, UpdatedAt FROM PluginSettings WHERE InstallationId=$Id";
                    cmd.Parameters.AddWithValue("$Id", plugin.Id);
                    using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                        plugin.Settings.Add(new BackupPluginSetting(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3)));
                }
            }
        }
        if (installations.Count == 0) return;

        using var target = new SqliteConnection(_connectionString);
        await target.OpenAsync(ct).ConfigureAwait(false);
        using var tx = target.BeginTransaction();
        foreach (var plugin in installations)
        {
            var installPath = Path.Combine(_pluginsRoot, plugin.Id);
            using (var cmd = target.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO PluginInstallations
                    (Id, ManifestId, Name, Version, PackageHash, InstallPath, Status, LastError, ManifestJson, CreatedAt, UpdatedAt)
                    VALUES ($Id,$ManifestId,$Name,$Version,$PackageHash,$InstallPath,'needs_reconfirm','从备份恢复：请核对文件哈希和权限后重新确认。',$ManifestJson,$CreatedAt,$UpdatedAt)
                    ON CONFLICT(Id) DO UPDATE SET ManifestId=excluded.ManifestId, Name=excluded.Name, Version=excluded.Version,
                    PackageHash=excluded.PackageHash, InstallPath=excluded.InstallPath, Status='needs_reconfirm',
                    LastError='从备份恢复：请核对文件哈希和权限后重新确认。', ManifestJson=excluded.ManifestJson, UpdatedAt=excluded.UpdatedAt";
                cmd.Parameters.AddWithValue("$Id", plugin.Id);
                cmd.Parameters.AddWithValue("$ManifestId", plugin.ManifestId);
                cmd.Parameters.AddWithValue("$Name", plugin.Name);
                cmd.Parameters.AddWithValue("$Version", plugin.Version);
                cmd.Parameters.AddWithValue("$PackageHash", plugin.PackageHash);
                cmd.Parameters.AddWithValue("$InstallPath", installPath);
                cmd.Parameters.AddWithValue("$ManifestJson", plugin.ManifestJson);
                cmd.Parameters.AddWithValue("$CreatedAt", plugin.CreatedAt);
                cmd.Parameters.AddWithValue("$UpdatedAt", DateTimeOffset.UtcNow.ToString("o"));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            using (var cmd = target.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO ExternalPrincipals(Type,Id,DisplayName,Enabled,CreatedAt)
                    VALUES('plugin',$Id,$Name,0,$CreatedAt)
                    ON CONFLICT(Type,Id) DO UPDATE SET DisplayName=excluded.DisplayName, Enabled=0";
                cmd.Parameters.AddWithValue("$Id", plugin.Id);
                cmd.Parameters.AddWithValue("$Name", plugin.Name);
                cmd.Parameters.AddWithValue("$CreatedAt", plugin.CreatedAt);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            foreach (var sql in new[]
            {
                "DELETE FROM ExternalPermissionGrants WHERE PrincipalType='plugin' AND PrincipalId=$Id",
                "DELETE FROM ExternalNetworkGrants WHERE PrincipalType='plugin' AND PrincipalId=$Id",
                "DELETE FROM PluginSettings WHERE InstallationId=$Id",
            })
            {
                using var cmd = target.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$Id", plugin.Id);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            foreach (var grant in plugin.Grants)
            {
                using var cmd = target.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO ExternalPermissionGrants(PrincipalType,PrincipalId,Capability,AccountId,CreatedAt) VALUES('plugin',$Id,$Capability,$AccountId,$CreatedAt)";
                cmd.Parameters.AddWithValue("$Id", plugin.Id);
                cmd.Parameters.AddWithValue("$Capability", grant.Capability);
                cmd.Parameters.AddWithValue("$AccountId", (object?)grant.AccountId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$CreatedAt", grant.CreatedAt);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            foreach (var grant in plugin.NetworkGrants)
            {
                using var cmd = target.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO ExternalNetworkGrants(PrincipalType,PrincipalId,NormalizedUrl,CreatedAt) VALUES('plugin',$Id,$Url,$CreatedAt)";
                cmd.Parameters.AddWithValue("$Id", plugin.Id);
                cmd.Parameters.AddWithValue("$Url", grant.NormalizedUrl);
                cmd.Parameters.AddWithValue("$CreatedAt", grant.CreatedAt);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            foreach (var setting in plugin.Settings)
            {
                using var cmd = target.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO PluginSettings(InstallationId,Key,Value,IsSecret,UpdatedAt) VALUES($Id,$Key,$Value,$IsSecret,$UpdatedAt)";
                cmd.Parameters.AddWithValue("$Id", plugin.Id);
                cmd.Parameters.AddWithValue("$Key", setting.Key);
                cmd.Parameters.AddWithValue("$Value", setting.IsSecret != 0 ? "" : setting.Value);
                cmd.Parameters.AddWithValue("$IsSecret", setting.IsSecret);
                cmd.Parameters.AddWithValue("$UpdatedAt", setting.UpdatedAt);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string name, CancellationToken ct)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$Name";
        cmd.Parameters.AddWithValue("$Name", name);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0;
    }

    private sealed class BackupPluginInstallation(
        string id, string manifestId, string name, string version, string packageHash, string status, string lastError, string manifestJson, string createdAt, string updatedAt)
    {
        public string Id { get; } = id;
        public string ManifestId { get; } = manifestId;
        public string Name { get; } = name;
        public string Version { get; } = version;
        public string PackageHash { get; } = packageHash;
        public string Status { get; } = status;
        public string LastError { get; } = lastError;
        public string ManifestJson { get; } = manifestJson;
        public string CreatedAt { get; } = createdAt;
        public string UpdatedAt { get; } = updatedAt;
        public List<BackupPluginGrant> Grants { get; } = new();
        public List<BackupPluginNetworkGrant> NetworkGrants { get; } = new();
        public List<BackupPluginSetting> Settings { get; } = new();
    }

    private sealed record BackupPluginGrant(string Capability, string? AccountId, string CreatedAt);
    private sealed record BackupPluginNetworkGrant(string NormalizedUrl, string CreatedAt);
    private sealed record BackupPluginSetting(string Key, string Value, int IsSecret, string UpdatedAt);

    private async Task UpsertAccountAsync(BackupAccount a, CancellationToken ct)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO Accounts (Id, Email, DisplayName, Signature, Provider, ImapServer, ImapPort, SmtpServer, SmtpPort, Password, OAuthToken, RefreshToken, TokenExpiration, ProxyType, ProxyHost, ProxyPort, CredentialVersion, AuthType)
            VALUES ($Id, $Email, $DisplayName, $Signature, $Provider, $ImapServer, $ImapPort, $SmtpServer, $SmtpPort, '', '', '', $TokenExpiration, $ProxyType, $ProxyHost, $ProxyPort, $CredentialVersion, $AuthType)
            ON CONFLICT(Id) DO UPDATE SET
                Email = excluded.Email, DisplayName = excluded.DisplayName, Signature = excluded.Signature, Provider = excluded.Provider,
                ImapServer = excluded.ImapServer, ImapPort = excluded.ImapPort,
                SmtpServer = excluded.SmtpServer, SmtpPort = excluded.SmtpPort,
                Password = '', OAuthToken = '', RefreshToken = '', TokenExpiration = excluded.TokenExpiration,
                ProxyType = excluded.ProxyType, ProxyHost = excluded.ProxyHost, ProxyPort = excluded.ProxyPort,
                CredentialVersion = excluded.CredentialVersion, AuthType = excluded.AuthType";
        cmd.Parameters.AddWithValue("$Id", a.Id);
        cmd.Parameters.AddWithValue("$Email", a.Email);
        cmd.Parameters.AddWithValue("$DisplayName", a.DisplayName);
        cmd.Parameters.AddWithValue("$Signature", a.Signature);
        cmd.Parameters.AddWithValue("$Provider", a.Provider);
        cmd.Parameters.AddWithValue("$ImapServer", a.ImapServer);
        cmd.Parameters.AddWithValue("$ImapPort", a.ImapPort);
        cmd.Parameters.AddWithValue("$SmtpServer", a.SmtpServer);
        cmd.Parameters.AddWithValue("$SmtpPort", a.SmtpPort);
        cmd.Parameters.AddWithValue("$TokenExpiration", a.TokenExpiration);
        cmd.Parameters.AddWithValue("$ProxyType", a.ProxyType);
        cmd.Parameters.AddWithValue("$ProxyHost", a.ProxyHost);
        cmd.Parameters.AddWithValue("$ProxyPort", a.ProxyPort);
        cmd.Parameters.AddWithValue("$CredentialVersion", a.CredentialVersion);
        cmd.Parameters.AddWithValue("$AuthType", a.AuthType);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<int> UpsertSettingsAsync(IReadOnlyDictionary<string, string> settings, CancellationToken ct)
    {
        if (settings.Count == 0) return 0;
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using (var create = c.CreateCommand())
        {
            create.CommandText = "CREATE TABLE IF NOT EXISTS AppSettings (SettingKey TEXT PRIMARY KEY, SettingValue TEXT)";
            await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var written = 0;
        foreach (var (key, value) in settings)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO AppSettings (SettingKey, SettingValue) VALUES ($K, $V) ON CONFLICT(SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue";
            cmd.Parameters.AddWithValue("$K", key);
            cmd.Parameters.AddWithValue("$V", value);
            written += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return written;
    }

    private string SafeTargetPath(string zipRelative)
    {
        if (zipRelative.Contains('\\', StringComparison.Ordinal) || zipRelative.StartsWith("/", StringComparison.Ordinal))
            throw new BackupRestoreException("备份邮件路径无效。");
        var parts = zipRelative.Split('/');
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".."))
            throw new BackupRestoreException("备份邮件路径无效。");
        var target = Path.GetFullPath(parts.Aggregate(_rawMail.Root, Path.Combine));
        if (!_rawMail.IsInside(target)) throw new BackupRestoreException("备份邮件路径指向数据目录之外。");
        return target;
    }


    private string SafePluginTargetPath(string zipRelative)
    {
        if (zipRelative.Contains('\\', StringComparison.Ordinal) || zipRelative.StartsWith("/", StringComparison.Ordinal))
            throw new BackupRestoreException("备份插件路径无效。");
        var parts = zipRelative.Split('/');
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".."))
            throw new BackupRestoreException("备份插件路径无效。");
        var root = Path.GetFullPath(_pluginsRoot);
        var target = Path.GetFullPath(parts.Aggregate(root, Path.Combine));
        if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new BackupRestoreException("备份插件路径指向数据目录之外。");
        return target;
    }

    internal static string ZipRelativeFor(string accountId, string mailbox, uint uid) =>
        NormalizeZipRelative(RawMailStore.EncodeSegment(accountId) + "/" + RawMailStore.EncodeMailboxPath(mailbox).Replace(Path.DirectorySeparatorChar, '/') + "/" + uid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".eml");

    private static string NormalizeZipRelative(string relative) => relative.Replace('\\', '/');
    private static string ToZipRelativePath(string relative) => relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    private static async Task<bool> SameFileContentAsync(string a, string b, CancellationToken ct)
    {
        await using var sa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var sb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        if (sa.Length != sb.Length) return false;
        var ba = new byte[81920];
        var bb = new byte[81920];
        while (true)
        {
            var ra = await sa.ReadAsync(ba, ct).ConfigureAwait(false);
            var rb = await sb.ReadAsync(bb, ct).ConfigureAwait(false);
            if (ra != rb) return false;
            if (ra == 0) return true;
            if (!ba.AsSpan(0, ra).SequenceEqual(bb.AsSpan(0, rb))) return false;
        }
    }

    private static void ValidateEntryName(string name)
    {
        if (name.Contains('\\', StringComparison.Ordinal) || name.StartsWith("/", StringComparison.Ordinal) || name.Split('/').Any(p => p == ".."))
            throw new BackupRestoreException("备份压缩包含有不安全路径。");
    }

    private static async Task WriteTextEntryAsync(ZipArchive zip, string name, string text, CancellationToken ct) =>
        await WriteBytesEntryAsync(zip, name, Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);

    private static async Task WriteBytesEntryAsync(ZipArchive zip, string name, byte[] bytes, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static async Task<string> ReadEntryTextAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    private static string SettingsToJson(IReadOnlyDictionary<string, string> settings)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in settings.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            obj[key] = value;
        return obj.ToJsonString();
    }

    private static SqliteConnection OpenReadOnly(string path) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);

    private static async Task<List<BackupAccount>> ReadAccountsAsync(string dbPath, CancellationToken ct)
    {
        var list = new List<BackupAccount>();
        using var c = OpenReadOnly(dbPath);
        await c.OpenAsync(ct).ConfigureAwait(false);
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = c.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(Accounts)";
            using var rows = await pragma.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false)) columns.Add(rows.GetString(1));
        }
        var displayExpr = columns.Contains("DisplayName") ? "IFNULL(DisplayName,'')" : "''";
        var signatureExpr = columns.Contains("Signature") ? "IFNULL(Signature,'')" : "''";
        using var cmd = c.CreateCommand();
        cmd.CommandText = $@"SELECT Id, Email, {displayExpr}, {signatureExpr}, Provider, ImapServer, ImapPort, SmtpServer, SmtpPort, TokenExpiration, ProxyType, ProxyHost, ProxyPort, IFNULL(CredentialVersion,0), IFNULL(AuthType,'') FROM Accounts";
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new BackupAccount(
                r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? 0 : r.GetInt32(4),
                r.IsDBNull(5) ? "" : r.GetString(5), r.IsDBNull(6) ? 993 : r.GetInt32(6),
                r.IsDBNull(7) ? "" : r.GetString(7), r.IsDBNull(8) ? 465 : r.GetInt32(8),
                r.IsDBNull(9) ? DateTimeOffset.MinValue.ToString("o") : r.GetString(9),
                r.IsDBNull(10) ? "GLOBAL" : r.GetString(10), r.IsDBNull(11) ? "" : r.GetString(11), r.IsDBNull(12) ? 0 : r.GetInt32(12),
                r.GetInt32(13), r.GetString(14).Length > 0 ? r.GetString(14) : AccountAuthTypes.Password));
        }
        return list;
    }

    private static async Task<Dictionary<string, string>> ReadSettingsJsonAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonObject root;
        try
        {
            root = JsonNode.Parse(await ReadEntryTextAsync(entry, ct).ConfigureAwait(false)) as JsonObject
                ?? throw new BackupRestoreException("备份 settings.json 格式无效。");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new BackupRestoreException("备份 settings.json 格式无效。", ex);
        }
        foreach (var pair in root)
        {
            if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                result[pair.Key] = text;
        }
        return result;
    }

    private static async Task<Dictionary<string, string>> ReadSettingsAsync(string dbPath, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var c = OpenReadOnly(dbPath);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var exists = c.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='AppSettings'";
        if (Convert.ToInt32(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false)) == 0) return result;
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT SettingKey, SettingValue FROM AppSettings";
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            result[r.GetString(0)] = r.IsDBNull(1) ? "" : r.GetString(1);
        return result;
    }

    private static async Task<List<StoredEmail>> ReadEmailsAsync(string dbPath, CancellationToken ct)
    {
        var list = new List<StoredEmail>();
        using var c = OpenReadOnly(dbPath);
        await c.OpenAsync(ct).ConfigureAwait(false);
        var emailColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var schema = c.CreateCommand())
        {
            schema.CommandText = "PRAGMA table_info(Emails)";
            using var sr = await schema.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await sr.ReadAsync(ct).ConfigureAwait(false)) emailColumns.Add(sr.GetString(1));
        }
        var attachmentSelect = emailColumns.Contains("HasAttachment") ? "IFNULL(HasAttachment,0)" : "0";
        var messageIdSelect = emailColumns.Contains("MessageId") ? "IFNULL(MessageId,'')" : "''";
        var inReplyToSelect = emailColumns.Contains("InReplyTo") ? "IFNULL(InReplyTo,'')" : "''";
        var referencesSelect = emailColumns.Contains("ReferencesText") ? "IFNULL(ReferencesText,'')" : "''";
        var parseVersionSelect = emailColumns.Contains("LocalParseVersion") ? "IFNULL(LocalParseVersion,0)" : "0";
        using var cmd = c.CreateCommand();
        cmd.CommandText = $@"SELECT Id, Subject, SenderName, SenderAddress, Date, Snippet, IsRead, Mailbox, AccountId, IsStarred, ImapUid, PreviewState, PreviewAttempts, PreviewNextRetryAt, PreviewAlgo, PreviewDiag, BodySize, BodyState, BodyError, Recipients, Cc, IFNULL(IsLocal,0), {attachmentSelect}, {messageIdSelect}, {inReplyToSelect}, {referencesSelect}, {parseVersionSelect} FROM Emails";
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new StoredEmail
            {
                Id = r.GetString(0),
                Subject = r.IsDBNull(1) ? "" : r.GetString(1),
                SenderName = r.IsDBNull(2) ? "" : r.GetString(2),
                SenderAddress = r.IsDBNull(3) ? "" : r.GetString(3),
                Date = r.IsDBNull(4) || !DateTimeOffset.TryParse(r.GetString(4), out var d) ? DateTimeOffset.MinValue : d,
                Snippet = r.IsDBNull(5) ? "" : r.GetString(5),
                IsRead = !r.IsDBNull(6) && r.GetInt64(6) == 1,
                Mailbox = r.IsDBNull(7) ? "" : r.GetString(7),
                AccountId = r.IsDBNull(8) ? "" : r.GetString(8),
                IsStarred = !r.IsDBNull(9) && r.GetInt64(9) == 1,
                ImapUid = r.IsDBNull(10) ? null : (uint)r.GetInt64(10),
                PreviewState = r.IsDBNull(11) ? PreviewState.Pending : EmailStore.ToPreviewState(r.GetInt64(11)),
                PreviewAttempts = r.IsDBNull(12) ? 0 : r.GetInt32(12),
                PreviewNextRetryAt = r.IsDBNull(13) ? null : r.GetString(13),
                PreviewAlgo = r.IsDBNull(14) ? 0 : r.GetInt32(14),
                PreviewDiag = r.IsDBNull(15) ? null : r.GetString(15),
                BodySize = r.IsDBNull(16) ? 0 : r.GetInt64(16),
                BodyState = r.IsDBNull(17) ? MailDownloadState.Pending : (MailDownloadState)r.GetInt64(17),
                BodyError = r.IsDBNull(18) ? "" : r.GetString(18),
                Recipients = r.IsDBNull(19) ? "" : r.GetString(19),
                Cc = r.IsDBNull(20) ? "" : r.GetString(20),
                IsLocal = !r.IsDBNull(21) && r.GetInt64(21) == 1,
                HasAttachment = !r.IsDBNull(22) && r.GetInt64(22) == 1,
                MessageId = r.IsDBNull(23) ? "" : r.GetString(23),
                InReplyTo = r.IsDBNull(24) ? "" : r.GetString(24),
                References = r.IsDBNull(25) ? "" : r.GetString(25),
                LocalParseVersion = r.IsDBNull(26) ? 0 : (int)r.GetInt64(26),
            });
        }
        return list;
    }

    private sealed record BackupAccount(
        string Id, string Email, string DisplayName, string Signature, int Provider, string ImapServer, int ImapPort, string SmtpServer, int SmtpPort,
        string TokenExpiration, string ProxyType, string ProxyHost, int ProxyPort, int CredentialVersion, string AuthType);
}
