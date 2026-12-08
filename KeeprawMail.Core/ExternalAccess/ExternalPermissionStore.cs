using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.ExternalAccess;

/// <summary>
/// 插件 / MCP 共用的主体与授权存储。默认拒绝：只有主体存在、启用且有明确授权行时才放行。
/// AccountId 为 NULL 表示“所有账号（包括以后添加）”；否则一行仅代表一个明确账号。
/// </summary>
public sealed class ExternalPermissionStore
{
    private readonly string _connectionString;

    public ExternalPermissionStore(string connectionString) => _connectionString = connectionString;

    public async Task<ExternalPrincipal> CreatePrincipalAsync(string type, string displayName, CancellationToken ct = default, string? id = null)
    {
        if (string.IsNullOrWhiteSpace(displayName)) throw new ArgumentException("名称不能为空。", nameof(displayName));
        var principal = new ExternalPrincipal(type, id ?? Guid.NewGuid().ToString("N"), displayName.Trim(), Enabled: false, DateTimeOffset.UtcNow);
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"INSERT INTO ExternalPrincipals(Type, Id, DisplayName, Enabled, CreatedAt)
            VALUES ($Type,$Id,$Name,0,$CreatedAt)";
        cmd.Parameters.AddWithValue("$Type", type);
        cmd.Parameters.AddWithValue("$Id", principal.Id);
        cmd.Parameters.AddWithValue("$Name", principal.DisplayName);
        cmd.Parameters.AddWithValue("$CreatedAt", principal.CreatedAt.ToString("o"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return principal;
    }

    public async Task<List<ExternalPrincipal>> GetPrincipalsAsync(string type, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Type, Id, DisplayName, Enabled, CreatedAt FROM ExternalPrincipals WHERE Type=$Type ORDER BY CreatedAt, Id";
        cmd.Parameters.AddWithValue("$Type", type);
        var rows = new List<ExternalPrincipal>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) rows.Add(ReadPrincipal(r));
        return rows;
    }

    public async Task<ExternalPrincipal?> GetPrincipalAsync(string type, string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Type, Id, DisplayName, Enabled, CreatedAt FROM ExternalPrincipals WHERE Type=$Type AND Id=$Id";
        cmd.Parameters.AddWithValue("$Type", type);
        cmd.Parameters.AddWithValue("$Id", id);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? ReadPrincipal(r) : null;
    }

    public async Task SetEnabledAsync(string type, string id, bool enabled, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE ExternalPrincipals SET Enabled=$Enabled WHERE Type=$Type AND Id=$Id";
        cmd.Parameters.AddWithValue("$Enabled", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$Type", type);
        cmd.Parameters.AddWithValue("$Id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeletePrincipalAsync(string type, string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        foreach (var sql in new[]
        {
            "DELETE FROM ExternalPermissionGrants WHERE PrincipalType=$Type AND PrincipalId=$Id",
            "DELETE FROM ExternalNetworkGrants WHERE PrincipalType=$Type AND PrincipalId=$Id",
            "DELETE FROM ExternalPrincipals WHERE Type=$Type AND Id=$Id",
        })
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$Type", type);
            cmd.Parameters.AddWithValue("$Id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task SetGrantAsync(string type, string id, string capability, string? accountId, bool granted, CancellationToken ct = default)
    {
        if (!ExternalCapabilities.IsKnown(capability)) throw new ArgumentException($"未知权限：{capability}", nameof(capability));
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = @"DELETE FROM ExternalPermissionGrants
                WHERE PrincipalType=$Type AND PrincipalId=$Id AND Capability=$Capability
                  AND ((AccountId IS NULL AND $AccountId IS NULL) OR AccountId=$AccountId)";
            AddGrantParameters(del, type, id, capability, accountId);
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (granted)
        {
            using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT INTO ExternalPermissionGrants(PrincipalType, PrincipalId, Capability, AccountId, CreatedAt)
                VALUES ($Type,$Id,$Capability,$AccountId,$CreatedAt)";
            AddGrantParameters(ins, type, id, capability, accountId);
            ins.Parameters.AddWithValue("$CreatedAt", DateTimeOffset.UtcNow.ToString("o"));
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<ExternalPermissionGrant>> GetGrantsAsync(string type, string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT PrincipalType, PrincipalId, Capability, AccountId, CreatedAt
            FROM ExternalPermissionGrants WHERE PrincipalType=$Type AND PrincipalId=$Id
            ORDER BY Capability, AccountId";
        cmd.Parameters.AddWithValue("$Type", type);
        cmd.Parameters.AddWithValue("$Id", id);
        var rows = new List<ExternalPermissionGrant>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(new ExternalPermissionGrant(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), DateTimeOffset.Parse(r.GetString(4))));
        return rows;
    }

    /// <summary>检查某个账号上是否允许 capability。主体不存在或停用、没有授权行时一律 false。</summary>
    public async Task<bool> IsGrantedAsync(string type, string id, string capability, string accountId, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*) FROM ExternalPermissionGrants g
            JOIN ExternalPrincipals p ON p.Type=g.PrincipalType AND p.Id=g.PrincipalId
            WHERE g.PrincipalType=$Type AND g.PrincipalId=$Id AND g.Capability=$Capability
              AND p.Enabled=1 AND (g.AccountId IS NULL OR g.AccountId=$AccountId)";
        cmd.Parameters.AddWithValue("$Type", type);
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Capability", capability);
        cmd.Parameters.AddWithValue("$AccountId", accountId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0;
    }

    /// <summary>返回 capability 授权的账号范围。HasWildcard 为 true 表示所有账号（含以后添加）。</summary>
    public async Task<(bool Enabled, bool HasWildcard, HashSet<string> AccountIds)> GetGrantedScopeAsync(string type, string id, string capability, CancellationToken ct = default)
    {
        var principal = await GetPrincipalAsync(type, id, ct).ConfigureAwait(false);
        if (principal is not { Enabled: true }) return (false, false, new HashSet<string>(StringComparer.Ordinal));
        var grants = await GetGrantsAsync(type, id, ct).ConfigureAwait(false);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var wildcard = false;
        foreach (var grant in grants.Where(g => g.Capability == capability))
        {
            if (grant.AccountId == null) wildcard = true;
            else ids.Add(grant.AccountId);
        }
        return (true, wildcard, ids);
    }

    public async Task SetNetworkGrantAsync(string type, string id, string normalizedUrl, bool granted, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM ExternalNetworkGrants WHERE PrincipalType=$Type AND PrincipalId=$Id AND NormalizedUrl=$Url";
            del.Parameters.AddWithValue("$Type", type);
            del.Parameters.AddWithValue("$Id", id);
            del.Parameters.AddWithValue("$Url", normalizedUrl);
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (granted)
        {
            using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO ExternalNetworkGrants(PrincipalType, PrincipalId, NormalizedUrl, CreatedAt) VALUES ($Type,$Id,$Url,$CreatedAt)";
            ins.Parameters.AddWithValue("$Type", type);
            ins.Parameters.AddWithValue("$Id", id);
            ins.Parameters.AddWithValue("$Url", normalizedUrl);
            ins.Parameters.AddWithValue("$CreatedAt", DateTimeOffset.UtcNow.ToString("o"));
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<string>> GetNetworkGrantsAsync(string type, string id, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT NormalizedUrl FROM ExternalNetworkGrants WHERE PrincipalType=$Type AND PrincipalId=$Id ORDER BY NormalizedUrl";
        cmd.Parameters.AddWithValue("$Type", type);
        cmd.Parameters.AddWithValue("$Id", id);
        var rows = new List<string>();
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) rows.Add(r.GetString(0));
        return rows;
    }

    /// <summary>精确 URL 授权检查；主体不存在或停用、没有这一行时一律 false。</summary>
    public async Task<bool> IsNetworkGrantedAsync(string type, string id, string normalizedUrl, CancellationToken ct = default)
    {
        using var c = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*) FROM ExternalNetworkGrants g
            JOIN ExternalPrincipals p ON p.Type=g.PrincipalType AND p.Id=g.PrincipalId
            WHERE g.PrincipalType=$Type AND g.PrincipalId=$Id AND g.NormalizedUrl=$Url AND p.Enabled=1";
        cmd.Parameters.AddWithValue("$Type", type);
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Url", normalizedUrl);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0;
    }

    private static void AddGrantParameters(SqliteCommand cmd, string type, string id, string capability, string? accountId)
    {
        cmd.Parameters.AddWithValue("$Type", type);
        cmd.Parameters.AddWithValue("$Id", id);
        cmd.Parameters.AddWithValue("$Capability", capability);
        cmd.Parameters.AddWithValue("$AccountId", (object?)accountId ?? DBNull.Value);
    }

    private static ExternalPrincipal ReadPrincipal(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3) != 0, DateTimeOffset.Parse(r.GetString(4)));

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        return c;
    }
}
