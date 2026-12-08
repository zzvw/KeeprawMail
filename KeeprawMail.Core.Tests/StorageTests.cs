using System.Text;
using KeeprawMail.Core.Auth;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Tests;

public class ProtectedFileCredentialStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "krm-cred-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task RoundTrip_Delete_AndNoPlaintextOnDisk()
    {
        var store = new ProtectedFileCredentialStore(_dir, new XorProtector());
        await store.SetAsync(CredentialKeys.Password("acc"), "s3cr3t-password");
        Assert.Equal("s3cr3t-password", await store.GetAsync(CredentialKeys.Password("acc")));

        foreach (var f in Directory.GetFiles(_dir))
        {
            var bytes = await File.ReadAllBytesAsync(f);
            Assert.DoesNotContain("s3cr3t-password", Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain("acc", Path.GetFileName(f)); // 文件名是哈希
        }

        await store.DeleteAsync(CredentialKeys.Password("acc"));
        Assert.Null(await store.GetAsync(CredentialKeys.Password("acc")));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Overwrite_IsAtomic_NoTempFilesLeft()
    {
        var store = new ProtectedFileCredentialStore(_dir, new XorProtector());
        for (var i = 0; i < 20; i++)
            await store.SetAsync("k", "v" + i);
        Assert.Equal("v19", await store.GetAsync("k"));
        Assert.Single(Directory.GetFiles(_dir));
    }

    /// <summary>
    /// 真实 DPAPI(CurrentUser) 往返。非 Windows 平台显示为 Skipped（而不是假装 Passed），
    /// Windows CI 会检查 TRX 确认本测试结果为 Passed。
    /// </summary>
    [SkippableFact]
    public async Task Dpapi_RoundTrip_OnWindows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI 仅在 Windows 上可用");
#pragma warning disable CA1416
        var p = new DpapiSecretProtector();
        var c = p.Protect(Encoding.UTF8.GetBytes("hello"));
        Assert.NotEqual("hello", Encoding.UTF8.GetString(c));
        Assert.Equal("hello", Encoding.UTF8.GetString(p.Unprotect(c)));

        // 通过文件存储走一遍，确认落盘内容是 DPAPI 密文
        var store = new ProtectedFileCredentialStore(_dir, p);
        await store.SetAsync("k", "dpapi-secret-value");
        Assert.Equal("dpapi-secret-value", await store.GetAsync("k"));
        foreach (var f in Directory.GetFiles(_dir))
            Assert.DoesNotContain("dpapi-secret-value", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(f)));
#pragma warning restore CA1416
    }
}

public class SchemaVersionTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), "krm-db-" + Guid.NewGuid().ToString("N") + ".db");
    private string Cs => $"Data Source={_dbPath};Pooling=False";

    public void Dispose()
    {
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private void Exec(string sql)
    {
        using var c = new SqliteConnection(Cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private List<string> AccountColumns()
    {
        using var c = new SqliteConnection(Cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(Accounts)";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(1));
        return list;
    }

    private async Task EnsureAsync()
    {
        using var c = new SqliteConnection(Cs);
        await c.OpenAsync();
        await MailStoreSchema.EnsureAsync(c);
    }

    [Fact]
    public async Task EmptyDatabase_IsCreatedAtCurrentVersion_WithoutCredentialColumns()
    {
        await EnsureAsync();
        await EnsureAsync(); // 再次打开当前版本的库：原样使用

        using (var c = new SqliteConnection(Cs))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            Assert.Equal(14L, (long)cmd.ExecuteScalar()!);
        }
        Assert.Equal(14, MailStoreSchema.SchemaVersion);

        var columns = AccountColumns();
        Assert.Contains("AuthType", columns);
        Assert.DoesNotContain("Password", columns);
        Assert.DoesNotContain("OAuthToken", columns);
        Assert.DoesNotContain("RefreshToken", columns);
        Assert.DoesNotContain("CredentialVersion", columns);
    }

    [Theory]
    [InlineData(0)]   // 最早的库：没有写过结构版本
    [InlineData(2)]
    [InlineData(13)]  // 上一个版本
    [InlineData(15)]  // 更新版本建的库
    public async Task OtherVersions_AreRejected_AndFileIsNotTouched(int version)
    {
        Exec($@"
            CREATE TABLE Accounts (Id TEXT PRIMARY KEY, Email TEXT NOT NULL, Password TEXT, OAuthToken TEXT, RefreshToken TEXT);
            INSERT INTO Accounts VALUES ('a1', 'old@example.test', 'OLD-PLAINTEXT', '', '');
            CREATE TABLE Emails (Id TEXT PRIMARY KEY, Subject TEXT);
            INSERT INTO Emails VALUES ('e1', '旧邮件');
            PRAGMA user_version = {version};");
        var before = File.ReadAllBytes(_dbPath);

        var ex = await Assert.ThrowsAsync<UnsupportedDatabaseException>(EnsureAsync);
        Assert.Equal(version, ex.FoundVersion);
        Assert.Contains("14", ex.Message);
        Assert.DoesNotContain("OLD-PLAINTEXT", ex.Message);

        var store = new InMemoryCredentialStore();
        var repo = new AccountRepository(Cs, new AccountSecretsService(store, new ThrowingRefresher()));
        await Assert.ThrowsAsync<UnsupportedDatabaseException>(() => repo.EnsureSchemaAsync());

        Assert.Equal(before, File.ReadAllBytes(_dbPath));
        Assert.Empty(store.Data);
    }

    private sealed class ThrowingRefresher : KeeprawMail.Core.Auth.ITokenRefresher
    {
        public Task<KeeprawMail.Core.Auth.TokenRefreshResult> RefreshAsync(string refreshToken, KeeprawMail.Core.Networking.ProxyEndpoint proxy, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
