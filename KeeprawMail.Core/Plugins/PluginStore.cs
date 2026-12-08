using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Plugins;

public static class PluginInstallationStatuses
{
    public const string Ready = "ready";
    public const string NeedsReconfirm = "needs_reconfirm";
    public const string HashMismatch = "hash_mismatch";
    public const string Error = "error";
}

public sealed record PluginInstallation(
    string Id,
    string ManifestId,
    string Name,
    string Version,
    string PackageHash,
    string InstallPath,
    string Status,
    string LastError,
    string ManifestJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record PluginSettingValue(string Key, string Value, bool IsSecret);

/// <summary>插件安装实例和非秘密设置的 SQLite 读写；秘密原值只在 ICredentialStore。</summary>
public sealed class PluginStore
{
    private readonly string _connectionString;
    public PluginStore(string connectionString) => _connectionString = connectionString;

    public async Task InsertAsync(PluginInstallation installation, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO PluginInstallations
            (Id, ManifestId, Name, Version, PackageHash, InstallPath, Status, LastError, ManifestJson, CreatedAt, UpdatedAt)
            VALUES ($Id,$ManifestId,$Name,$Version,$PackageHash,$InstallPath,$Status,$LastError,$ManifestJson,$CreatedAt,$UpdatedAt)";
        Bind(cmd, installation);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<PluginInstallation?> GetAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectSql + " WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? Read(r) : null;
    }

    public async Task<List<PluginInstallation>> ListAsync(CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectSql + " ORDER BY CreatedAt, Id";
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<PluginInstallation>();
        while (await r.ReadAsync(ct).ConfigureAwait(false)) rows.Add(Read(r));
        return rows;
    }

    public async Task UpdateStatusAsync(string id, string status, string? lastError, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE PluginInstallations SET Status=$Status, LastError=$LastError, UpdatedAt=$UpdatedAt WHERE Id=$Id";
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Status", status);
        cmd.Parameters.AddWithValue("$LastError", (object?)lastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$UpdatedAt", DateTimeOffset.UtcNow.ToString("o"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateInstallAsync(PluginInstallation installation, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"UPDATE PluginInstallations SET ManifestId=$ManifestId, Name=$Name, Version=$Version,
            PackageHash=$PackageHash, InstallPath=$InstallPath, Status=$Status, LastError=$LastError,
            ManifestJson=$ManifestJson, CreatedAt=$CreatedAt, UpdatedAt=$UpdatedAt WHERE Id=$Id";
        Bind(cmd, installation);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        foreach (var sql in new[]
        {
            "DELETE FROM PluginSettings WHERE InstallationId=$Id",
            "DELETE FROM PluginInstallations WHERE Id=$Id",
        })
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$Id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task SetSettingAsync(string installationId, string key, string value, bool isSecret, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO PluginSettings(InstallationId, Key, Value, IsSecret, UpdatedAt)
            VALUES ($Id,$Key,$Value,$IsSecret,$UpdatedAt)
            ON CONFLICT(InstallationId,Key) DO UPDATE SET Value=excluded.Value, IsSecret=excluded.IsSecret, UpdatedAt=excluded.UpdatedAt";
        cmd.Parameters.AddWithValue("$Id", installationId);
        cmd.Parameters.AddWithValue("$Key", key);
        cmd.Parameters.AddWithValue("$Value", isSecret ? "" : value);
        cmd.Parameters.AddWithValue("$IsSecret", isSecret ? 1 : 0);
        cmd.Parameters.AddWithValue("$UpdatedAt", DateTimeOffset.UtcNow.ToString("o"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<PluginSettingValue>> GetSettingsAsync(string installationId, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Key, Value, IsSecret FROM PluginSettings WHERE InstallationId=$Id ORDER BY Key";
        cmd.Parameters.AddWithValue("$Id", installationId);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<PluginSettingValue>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(new PluginSettingValue(r.GetString(0), r.GetString(1), r.GetInt32(2) != 0));
        return rows;
    }

    private const string SelectSql = "SELECT Id, ManifestId, Name, Version, PackageHash, InstallPath, Status, IFNULL(LastError,''), ManifestJson, CreatedAt, UpdatedAt FROM PluginInstallations";

    private static void Bind(SqliteCommand cmd, PluginInstallation x)
    {
        cmd.Parameters.AddWithValue("$Id", x.Id);
        cmd.Parameters.AddWithValue("$ManifestId", x.ManifestId);
        cmd.Parameters.AddWithValue("$Name", x.Name);
        cmd.Parameters.AddWithValue("$Version", x.Version);
        cmd.Parameters.AddWithValue("$PackageHash", x.PackageHash);
        cmd.Parameters.AddWithValue("$InstallPath", x.InstallPath);
        cmd.Parameters.AddWithValue("$Status", x.Status);
        cmd.Parameters.AddWithValue("$LastError", x.LastError.Length == 0 ? DBNull.Value : (object)x.LastError);
        cmd.Parameters.AddWithValue("$ManifestJson", x.ManifestJson);
        cmd.Parameters.AddWithValue("$CreatedAt", x.CreatedAt.ToString("o"));
        cmd.Parameters.AddWithValue("$UpdatedAt", x.UpdatedAt.ToString("o"));
    }

    private static PluginInstallation Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8),
        DateTimeOffset.Parse(r.GetString(9)), DateTimeOffset.Parse(r.GetString(10)));

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        return c;
    }
}
