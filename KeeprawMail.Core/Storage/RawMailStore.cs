using System.Text;

namespace KeeprawMail.Core.Storage;

/// <summary>
/// 原始邮件（.eml）文件存储。文件是完整 RFC 822 邮件，目录只按账号与服务器文件夹组织：
/// <c>Root/&lt;账号目录&gt;/&lt;邮箱文件夹路径&gt;/&lt;UID&gt;.eml</c>。
/// 账号 ID 与文件夹名都用可逆的百分号编码，数据库丢失后能沿目录结构重建索引；
/// 编码同时排除 '.'、'..'、Windows 保留字符与路径穿越。所有删除都必须先确认路径在 Root 内。
/// </summary>
public sealed class RawMailStore
{
    private readonly AppFileCache _cache;

    public RawMailStore(AppFileCache cache) => _cache = cache;
    public RawMailStore(string root) : this(new AppFileCache(root)) { }

    public string Root => _cache.Root;
    public AppFileCache Cache => _cache;

    public string AccountDirectory(string accountId) => Path.Combine(Root, EncodeSegment(accountId));

    /// <summary>某封邮件的原始 .eml 路径。</summary>
    public string GetMessagePath(string accountId, string mailbox, uint uid)
    {
        if (uid == 0) throw new ArgumentOutOfRangeException(nameof(uid));
        return Path.Combine(AccountDirectory(accountId), EncodeMailboxPath(mailbox), uid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".eml");
    }

    public bool IsInside(string? path) => _cache.IsInside(path);

    public bool FileExists(string? path) => IsInside(path) && File.Exists(path);

    /// <summary>
    /// 找到这封邮件当前根目录下真实存在的完整 .eml。优先使用索引路径；索引路径是旧机器 / 旧用户目录的绝对路径时，
    /// 按账号 / 文件夹 / UID 在当前根目录推导。这样整个数据目录复制到新位置后不必重新下载已有邮件。
    /// </summary>
    public string? FindCompleteMessagePath(string accountId, string mailbox, uint? uid, string? indexedPath)
    {
        if (FileExists(indexedPath) && new FileInfo(indexedPath!).Length > 0) return indexedPath;
        if (uid is not uint id || id == 0) return null;
        var expected = GetMessagePath(accountId, mailbox, id);
        return FileExists(expected) && new FileInfo(expected).Length > 0 ? expected : null;
    }

    /// <summary>完整写盘：先写同目录临时文件，再替换目标；中途崩溃不会把半封邮件当成完整邮件。</summary>
    public Task<string> WriteMessageAsync(string accountId, string mailbox, uint uid, byte[] bytes, CancellationToken ct = default)
    {
        if (bytes.Length == 0) throw new ArgumentException("原始邮件内容为空。", nameof(bytes));
        return WriteMessageAsync(accountId, mailbox, uid, async (output, token) => await output.WriteAsync(bytes, token).ConfigureAwait(false), ct);
    }

    /// <summary>流式完整写盘：下载大附件邮件时不需要先把整封邮件放进内存。</summary>
    public async Task<string> WriteMessageAsync(string accountId, string mailbox, uint uid, Func<Stream, CancellationToken, Task> writeAsync, CancellationToken ct = default)
    {
        var path = GetMessagePath(accountId, mailbox, uid);
        if (!IsInside(path)) throw new InvalidOperationException("拒绝写入邮件目录之外的路径。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            long size;
            await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await writeAsync(output, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                size = output.Length;
            }
            if (size == 0) throw new IOException("服务器返回了空的原始邮件。");
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }

    public bool TryDeleteFile(string path, out string? error) => _cache.TryDeleteFile(path, out error);

    /// <summary>遍历 Root 下所有标准 .eml 文件（忽略旧版 .html 缓存和临时文件）。</summary>
    public IEnumerable<RawMailFile> EnumerateMessages()
    {
        if (!Directory.Exists(Root)) yield break;
        foreach (var accountDir in Directory.EnumerateDirectories(Root))
        {
            var accountId = DecodeSegment(Path.GetFileName(accountDir));
            foreach (var file in Directory.EnumerateFiles(accountDir, "*.eml", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(accountDir, file);
                var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (parts.Length < 2) continue;
                var name = parts[^1];
                if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)
                    || !uint.TryParse(name[..^4], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var uid)
                    || uid == 0)
                    continue;
                var mailbox = string.Join('/', parts[..^1].Select(DecodeSegment));
                yield return new RawMailFile(accountId, mailbox, uid, file, new FileInfo(file).Length);
            }
        }
    }

    /// <summary>邮箱文件夹路径按 IMAP 层级分隔符 '/' 分段编码；每段可逆，且不会产生 '.'、'..'、Windows 保留名或路径穿越。</summary>
    public static string EncodeMailboxPath(string mailbox)
    {
        if (string.IsNullOrWhiteSpace(mailbox)) throw new ArgumentException("文件夹名不能为空。", nameof(mailbox));
        return string.Join(Path.DirectorySeparatorChar, mailbox.Split('/').Select(EncodeSegment));
    }

    public static string EncodeSegment(string segment)
    {
        var bytes = Encoding.UTF8.GetBytes(segment);
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            var c = (char)b;
            var plain = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_';
            if (plain) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        var encoded = sb.ToString();
        if (encoded.Length == 0) return "%00";
        return encoded.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9"
            ? string.Concat(Encoding.UTF8.GetBytes(encoded).Select(b => "%" + b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)))
            : encoded;
    }

    public static string DecodeSegment(string encoded)
    {
        if (encoded == "%00") return string.Empty; // IMAP 文件夹段不能真的含 NUL；这里用它表示空段，保持可逆
        var bytes = new List<byte>(encoded.Length);
        for (var i = 0; i < encoded.Length; i++)
        {
            if (encoded[i] == '%' && i + 2 < encoded.Length
                && byte.TryParse(encoded.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                bytes.Add((byte)encoded[i]);
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}

public sealed record RawMailFile(string AccountId, string Mailbox, uint Uid, string Path, long Size);
