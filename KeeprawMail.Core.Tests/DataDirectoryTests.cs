using System.Text;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Tests.Sync;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Tests;

public sealed class DataDirectoryTests
{
    [Fact]
    public void Resolver_PortableMarkerWinsOverPointer()
    {
        var root = Path.Combine(Path.GetTempPath(), "krm-path-" + Guid.NewGuid().ToString("N"));
        var program = Path.Combine(root, "program");
        var local = Path.Combine(root, "local");
        Directory.CreateDirectory(program);
        Directory.CreateDirectory(DataDirectoryResolver.DefaultRoot(local));
        File.WriteAllText(Path.Combine(program, "portable"), "");
        DataDirectoryResolver.WritePointer(local, Path.Combine(root, "custom"));

        var resolved = DataDirectoryResolver.Resolve(program, local);
        Assert.True(resolved.IsPortable);
        Assert.Equal(Path.Combine(program, "Data"), resolved.Root);

        File.Delete(Path.Combine(program, "portable"));
        resolved = DataDirectoryResolver.Resolve(program, local);
        Assert.False(resolved.IsPortable);
        Assert.Equal(Path.GetFullPath(Path.Combine(root, "custom")), resolved.Root);
    }

    [Fact]
    public async Task CopyAndVerify_CopiesUserFilesAndVerifiedDatabaseSnapshot()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acct");
        var bytes = Encoding.UTF8.GetBytes("From: A <a@example.test>\r\nSubject: move me\r\n\r\nbody\r\n");
        await db.RawStore.WriteMessageAsync("acct", "INBOX", 9, bytes);
        Directory.CreateDirectory(Path.Combine(db.Root, "Attachments"));
        await File.WriteAllTextAsync(Path.Combine(db.Root, "Attachments", "a.bin"), "attachment");
        Directory.CreateDirectory(Path.Combine(db.Root, "ReaderCache"));
        await File.WriteAllTextAsync(Path.Combine(db.Root, "ReaderCache", "temporary.html"), "temporary");

        var target = Path.Combine(Path.GetTempPath(), "krm-move-target-" + Guid.NewGuid().ToString("N"));
        var result = await new DataDirectoryMigrator().CopyAndVerifyAsync(db.Root, target, db.Cs);
        Assert.True(result.RestartRequired);
        Assert.True(File.Exists(Path.Combine(target, "keepraw.db")));
        Assert.True(File.Exists(Path.Combine(target, "Attachments", "a.bin")));
        Assert.True(File.Exists(db.RawStore.GetMessagePath("acct", "INBOX", 9).Replace(db.Root, target, StringComparison.OrdinalIgnoreCase)));
        Assert.False(File.Exists(Path.Combine(target, "ReaderCache", "temporary.html")));

        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(target, "keepraw.db"), Pooling = false }.ConnectionString);
        await c.OpenAsync();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task CopyAndVerify_NonEmptyTarget_FailsWithoutWritingPointer()
    {
        using var db = await new SyncTestDb().WithAccountsAsync("acct");
        var target = Path.Combine(Path.GetTempPath(), "krm-occupied-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(target, "existing.txt"), "keep");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new DataDirectoryMigrator().CopyAndVerifyAsync(db.Root, target, db.Cs));
        Assert.Contains("目标目录不是空目录", ex.Message);
        Assert.True(File.Exists(Path.Combine(target, "existing.txt")));
    }
}
