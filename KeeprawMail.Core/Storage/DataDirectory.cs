using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace KeeprawMail.Core.Storage;

public sealed record DataLocation(string Root, bool IsPortable, string Reason);
public sealed record DataMigrationResult(string SourceRoot, string TargetRoot, int FilesCopied, long BytesCopied, bool RestartRequired);

/// <summary>
/// 数据目录定位与迁移。启动顺序：
/// 1. 程序目录存在 portable 或 portable.txt ⇒ 使用程序目录下的 Data；
/// 2. 否则读固定位置 %LOCALAPPDATA%\KeeprawMail\data-directory.txt 中的自定义目录；
/// 3. 都没有 ⇒ 使用 %LOCALAPPDATA%\KeeprawMail。
/// 指针文件固定放在默认目录，因此自定义目录搬走或删除后程序仍能判断下一步。
/// </summary>
public static class DataDirectoryResolver
{
    public const string PortableMarkerName = "portable";
    public const string PortableMarkerTxtName = "portable.txt";
    public const string PointerFileName = "data-directory.txt";
    public const string PortableDataDirectoryName = "Data";

    public static DataLocation Resolve(string programDirectory, string localApplicationData)
    {
        if (File.Exists(Path.Combine(programDirectory, PortableMarkerName)) || File.Exists(Path.Combine(programDirectory, PortableMarkerTxtName)))
            return new DataLocation(Path.Combine(programDirectory, PortableDataDirectoryName), true, "portable marker");

        var pointer = PointerFilePath(localApplicationData);
        if (File.Exists(pointer))
        {
            var text = File.ReadAllText(pointer).Trim();
            if (text.Length > 0)
                return new DataLocation(Path.GetFullPath(text), false, "custom directory pointer");
        }
        return new DataLocation(DefaultRoot(localApplicationData), false, "default");
    }

    public static string DefaultRoot(string localApplicationData) => Path.Combine(localApplicationData, "KeeprawMail");
    public static string PointerFilePath(string localApplicationData) => Path.Combine(DefaultRoot(localApplicationData), PointerFileName);

    public static void WritePointer(string localApplicationData, string targetRoot)
    {
        var pointer = PointerFilePath(localApplicationData);
        Directory.CreateDirectory(Path.GetDirectoryName(pointer)!);
        var tmp = pointer + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, Path.GetFullPath(targetRoot));
        File.Move(tmp, pointer, overwrite: true);
    }
}

/// <summary>
/// 数据目录复制迁移。数据库用 SQLite VACUUM INTO 生成一致快照并做 integrity_check；
/// 其它文件逐字节复制后用 SHA-256 复核，全部通过才允许调用方写目录指针。迁移不删除源目录。
/// </summary>
public sealed class DataDirectoryMigrator
{
    private static readonly HashSet<string> TransientDirectories = new(StringComparer.OrdinalIgnoreCase) { "ReaderCache", "logs" };

    public async Task<DataMigrationResult> CopyAndVerifyAsync(string sourceRoot, string targetRoot, string sourceConnectionString, CancellationToken ct = default)
    {
        sourceRoot = Path.GetFullPath(sourceRoot);
        targetRoot = Path.GetFullPath(targetRoot);
        if (string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("新数据目录不能和当前目录相同。");
        if (IsInside(targetRoot, sourceRoot) || IsInside(sourceRoot, targetRoot))
            throw new InvalidOperationException("新旧数据目录不能互相包含。");
        if (!Directory.Exists(sourceRoot))
            throw new InvalidOperationException("当前数据目录不存在：" + sourceRoot);
        if (Directory.Exists(targetRoot) && Directory.EnumerateFileSystemEntries(targetRoot).Any())
            throw new InvalidOperationException("目标目录不是空目录。为避免覆盖已有数据，请选择一个空目录。");

        Directory.CreateDirectory(targetRoot);
        var copied = 0;
        long bytes = 0;
        var copiedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var createdTargetFiles = new List<string>();
        try
        {
            foreach (var sourceFile in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(sourceRoot, sourceFile);
                var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (TransientDirectories.Contains(first) || IsSqliteMainOrJournal(relative) || relative.Contains(".tmp-", StringComparison.OrdinalIgnoreCase))
                    continue;
                var targetFile = Path.Combine(targetRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
                createdTargetFiles.Add(targetFile);
                await CopyFileAsync(sourceFile, targetFile, ct).ConfigureAwait(false);
                if (!await SameHashAsync(sourceFile, targetFile, ct).ConfigureAwait(false))
                    throw new IOException("复制后校验失败：" + relative);
                copiedFiles[relative] = targetFile;
                copied++;
                bytes += new FileInfo(targetFile).Length;
            }

            // 复制期间后台任务可能又写入 / 改动了普通文件。最后重新核对一次清单和哈希；
            // 不一致就拒绝切换，绝不把“看起来复制完”的目录写进指针。
            var currentFiles = Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(sourceRoot, f))
                .Where(relative =>
                {
                    var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                    return !TransientDirectories.Contains(first) && !IsSqliteMainOrJournal(relative) && !relative.Contains(".tmp-", StringComparison.OrdinalIgnoreCase);
                })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!currentFiles.SetEquals(copiedFiles.Keys))
                throw new IOException("复制期间数据目录发生了变化，未切换数据目录；请停止同步后重试。");
            foreach (var (relative, targetFile) in copiedFiles)
            {
                if (!await SameHashAsync(Path.Combine(sourceRoot, relative), targetFile, ct).ConfigureAwait(false))
                    throw new IOException("复制后复核失败：" + relative);
            }

            var targetDb = Path.Combine(targetRoot, "keepraw.db");
            if (File.Exists(Path.Combine(sourceRoot, "keepraw.db")))
            {
                using var source = new SqliteConnection(sourceConnectionString);
                await source.OpenAsync(ct).ConfigureAwait(false);
                createdTargetFiles.Add(targetDb);
                using (var vacuum = source.CreateCommand())
                {
                    vacuum.CommandText = "VACUUM INTO '" + targetDb.Replace("'", "''", StringComparison.Ordinal) + "'";
                    await vacuum.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                using var checkConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = targetDb }.ConnectionString);
                await checkConnection.OpenAsync(ct).ConfigureAwait(false);
                using var check = checkConnection.CreateCommand();
                check.CommandText = "PRAGMA integrity_check";
                var integrity = (await check.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("新数据库完整性检查失败。");
                copied++;
                bytes += new FileInfo(targetDb).Length;
            }

            return new DataMigrationResult(sourceRoot, targetRoot, copied, bytes, RestartRequired: true);
        }
        catch
        {
            // 只删除本次明确创建的文件；不递归删除整个目标目录，避免误删迁移期间用户放进去的东西。
            foreach (var file in createdTargetFiles)
            {
                try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { }
            }
            throw;
        }
    }

    private static bool IsSqliteMainOrJournal(string relative)
    {
        var name = Path.GetFileName(relative);
        return name.Equals("keepraw.db", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("keepraw.db-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInside(string path, string root)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CopyFileAsync(string source, string target, CancellationToken ct)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
    }

    private static async Task<bool> SameHashAsync(string a, string b, CancellationToken ct)
    {
        var ha = await HashAsync(a, ct).ConfigureAwait(false);
        var hb = await HashAsync(b, ct).ConfigureAwait(false);
        return ha.SequenceEqual(hb);
    }

    private static async Task<byte[]> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
    }
}
