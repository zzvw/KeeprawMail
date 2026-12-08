using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Reading;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace KeeprawMail.Core.Storage;

public sealed record MailImportResult(int Imported, IReadOnlyList<string> EmailIds);
public sealed record MailExportResult(int Exported, IReadOnlyList<string> Files, int MissingRawFiles);

/// <summary>
/// 单封 / 文件夹 .eml 导出，以及 .eml、mbox 导入。导入的邮件标记为 IsLocal：
/// 它们没有服务器 UID 语义，同步时的 UID 核对、服务器删除和 UIDVALIDITY 重置都不会删除这些本地邮件。
/// 本地 UID 从 4,000,000,000 起递增，只占数据库和文件名；真实 IMAP UID 由服务器分配，不会由导入器猜测。
/// </summary>
public sealed class LocalMailTransferService
{
    public const uint FirstLocalUid = 4_000_000_000;
    private readonly string _connectionString;
    private readonly RawMailStore _rawMail;

    public LocalMailTransferService(string connectionString, RawMailStore rawMail)
    {
        _connectionString = connectionString;
        _rawMail = rawMail;
    }

    public async Task<string> ExportMessageAsync(string emailId, string targetFile, CancellationToken ct = default)
    {
        var email = await new EmailStore(_connectionString).GetByIdAsync(emailId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("找不到这封邮件的本地记录。");
        var source = _rawMail.FindCompleteMessagePath(email.AccountId, email.Mailbox, email.ImapUid, email.BodyLocalPath)
            ?? throw new InvalidOperationException("这封邮件还没有完整下载到本机，不能导出 .eml。");
        var target = Path.GetFullPath(targetFile);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await CopyFileAsync(source, target, ct).ConfigureAwait(false);
        return target;
    }

    public async Task<MailExportResult> ExportMailboxAsync(string accountId, string mailbox, string targetDirectory, CancellationToken ct = default)
    {
        var all = await new EmailStore(_connectionString).GetForAccountAsync(accountId, ct).ConfigureAwait(false);
        var emails = all.Where(e => string.Equals(e.Mailbox, mailbox, StringComparison.Ordinal)).ToList();
        var targetRoot = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(targetRoot);
        var files = new List<string>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = 0;
        foreach (var email in emails)
        {
            ct.ThrowIfCancellationRequested();
            var source = _rawMail.FindCompleteMessagePath(email.AccountId, email.Mailbox, email.ImapUid, email.BodyLocalPath);
            if (source == null)
            {
                missing++;
                continue;
            }
            var uid = email.ImapUid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "nouid";
            var baseName = uid + "-" + SafeFileName(email.Subject, 60);
            var name = baseName + ".eml";
            var suffix = 2;
            while (!usedNames.Add(name))
                name = baseName + "-" + suffix++.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".eml";
            var target = Path.Combine(targetRoot, name);
            await CopyFileAsync(source, target, ct).ConfigureAwait(false);
            files.Add(target);
        }
        return new MailExportResult(files.Count, files, missing);
    }

    public async Task<MailImportResult> ImportEmlFilesAsync(string accountId, string mailbox, IEnumerable<string> files, CancellationToken ct = default)
    {
        var ids = new List<string>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
            if (bytes.Length == 0) throw new InvalidOperationException("不能导入空的 .eml 文件：" + file);
            using var input = new MemoryStream(bytes, writable: false);
            var message = await MimeMessage.LoadAsync(input, ct).ConfigureAwait(false);
            ids.Add(await ImportOneAsync(accountId, mailbox, bytes, message, ct).ConfigureAwait(false));
        }
        return new MailImportResult(ids.Count, ids);
    }

    public async Task<MailImportResult> ImportMboxAsync(string accountId, string mailbox, string mboxFile, CancellationToken ct = default)
    {
        var ids = new List<string>();
        await using var stream = new FileStream(mboxFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var parser = new MimeParser(stream, MimeFormat.Mbox);
        while (!parser.IsEndOfStream)
        {
            ct.ThrowIfCancellationRequested();
            var message = await parser.ParseMessageAsync(ct).ConfigureAwait(false);
            if (message == null) break;
            await using var output = new MemoryStream();
            await message.WriteToAsync(output, ct).ConfigureAwait(false);
            ids.Add(await ImportOneAsync(accountId, mailbox, output.ToArray(), message, ct).ConfigureAwait(false));
        }
        return new MailImportResult(ids.Count, ids);
    }

    private async Task<string> ImportOneAsync(string accountId, string mailbox, byte[] bytes, MimeMessage message, CancellationToken ct)
    {
        if (bytes.Length == 0) throw new InvalidOperationException("导入的邮件内容为空。");
        await EnsureAccountExistsAsync(accountId, ct).ConfigureAwait(false);
        var uid = await NextLocalUidAsync(accountId, mailbox, ct).ConfigureAwait(false);
        var path = await _rawMail.WriteMessageAsync(accountId, mailbox, uid, bytes, ct).ConfigureAwait(false);
        var content = LocalMailReader.Extract(message);
        var from = message.From.Mailboxes.FirstOrDefault();
        var id = EmailIdentity.Build(accountId, mailbox, uid);
        var mozillaStatus = ParseHexHeader(message, "X-Mozilla-Status");
        var isRead = mozillaStatus.HasValue && (mozillaStatus.Value & 0x0001) != 0;
        var isStarred = mozillaStatus.HasValue && (mozillaStatus.Value & 0x0008) != 0;
        await new EmailStore(_connectionString).SaveAsync(new[]
        {
            new StoredEmail
            {
                Id = id,
                AccountId = accountId,
                Mailbox = mailbox,
                ImapUid = uid,
                Subject = message.Subject ?? "(No Subject)",
                SenderName = from?.Name ?? "",
                SenderAddress = from?.Address ?? "",
                Recipients = AddressListFormatter.Flatten(message.To),
                Cc = AddressListFormatter.Flatten(message.Cc),
                Date = message.Date,
                Snippet = content.Snippet,
                BodyLocalPath = path,
                BodySize = bytes.Length,
                BodyState = MailDownloadState.Complete,
                PreviewState = string.IsNullOrEmpty(content.Snippet) ? PreviewState.NoText : PreviewState.Ready,
                IsRead = isRead,
                IsStarred = isStarred,
                IsLocal = true,
                HasAttachment = content.Attachments.Count > 0,
                MessageId = content.MessageId,
                InReplyTo = content.InReplyTo,
                References = content.References,
                LocalParseVersion = 1,
            }
        }, ct).ConfigureAwait(false);
        return id;
    }

    private static int? ParseHexHeader(MimeMessage message, string name)
    {
        var value = message.Headers.FirstOrDefault(h => string.Equals(h.Field, name, StringComparison.OrdinalIgnoreCase))?.Value;
        return int.TryParse(value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private async Task EnsureAccountExistsAsync(string accountId, CancellationToken ct)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Accounts WHERE Id = $A";
        cmd.Parameters.AddWithValue("$A", accountId);
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false)) == 0)
            throw new InvalidOperationException("导入前请先选择或创建账号；目标账号不存在。");
    }

    private async Task<uint> NextLocalUidAsync(string accountId, string mailbox, CancellationToken ct)
    {
        using var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT MAX(ImapUid) FROM Emails WHERE AccountId = $A AND Mailbox = $M AND ImapUid >= $First AND IFNULL(IsLocal,0)=1";
        cmd.Parameters.AddWithValue("$A", accountId);
        cmd.Parameters.AddWithValue("$M", mailbox);
        cmd.Parameters.AddWithValue("$First", (long)FirstLocalUid);
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (value is long max)
        {
            if (max >= uint.MaxValue) throw new InvalidOperationException("这个文件夹的本地导入编号已用完。");
            return (uint)max + 1;
        }
        return FirstLocalUid;
    }

    private static async Task CopyFileAsync(string source, string target, CancellationToken ct)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
    }

    private static string SafeFileName(string? text, int maxLength)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (text ?? "message").Select(c => invalid.Contains(c) ? '_' : c).Take(maxLength).ToArray();
        var value = new string(chars).Trim();
        return value.Length == 0 ? "message" : value;
    }
}
