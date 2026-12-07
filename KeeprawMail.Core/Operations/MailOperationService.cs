using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;

namespace KeeprawMail.Core.Operations;

public sealed record MailOperationTarget(string AccountId, string EmailId, string Mailbox, uint Uid, bool IsLocal = false);
public sealed record MailOperationMove(string SourceId, string DestinationId, string DestinationMailbox, uint DestinationUid);
public sealed record MailOperationFailure(MailOperationTarget Target, string Error);

public sealed record MailOperationResult(
    IReadOnlyList<string> SucceededIds,
    IReadOnlyList<MailOperationMove> Moves,
    IReadOnlyList<MailOperationFailure> Failures)
{
    public bool Success => Failures.Count == 0;
}

/// <summary>
/// 邮件写操作。每个账号用一条已建立的 IMAP 会话批量执行；服务器命令成功后，
/// 才在本地同一个 SQLite 事务里更新邮件行与搜索索引。服务器拒绝或断线时本地不改。
/// </summary>
public sealed class MailOperationService
{
    private readonly EmailStore _emails;
    private readonly RawMailStore _rawStore;
    private readonly Func<string, CancellationToken, Task<IImapMailSession>> _openSession;
    private readonly AccountCriticalSection _criticalSection;

    public MailOperationService(
        EmailStore emails,
        RawMailStore rawStore,
        Func<string, CancellationToken, Task<IImapMailSession>> openSession,
        AccountCriticalSection? criticalSection = null)
    {
        _emails = emails;
        _rawStore = rawStore;
        _openSession = openSession;
        _criticalSection = criticalSection ?? new AccountCriticalSection();
    }

    public Task<MailOperationResult> DeleteAsync(IReadOnlyList<MailOperationTarget> targets, CancellationToken ct = default) =>
        RunServerOnlyAsync(targets, ct, (session, accountTargets, token) => DeleteAccountAsync(session, accountTargets, token));

    public Task<MailOperationResult> ArchiveAsync(IReadOnlyList<MailOperationTarget> targets, bool isGmail, CancellationToken ct = default) =>
        ArchiveAsync(targets, _ => isGmail, ct);

    public Task<MailOperationResult> ArchiveAsync(IReadOnlyList<MailOperationTarget> targets, Func<string, bool> isGmail, CancellationToken ct = default) =>
        RunServerOnlyAsync(targets, ct, (session, accountTargets, token) => MoveAccountAsync(session, accountTargets, token, folders =>
            Task.FromResult<string?>(FindMailbox(folders, RemoteMailboxRole.Archive)?.Name),
            isGmail(accountTargets[0].AccountId) ? "Gmail 归档失败：服务器没有返回归档文件夹（通常是 [Gmail]/All Mail）。" : "归档失败：服务器没有 Archive 文件夹。请选择“移动到文件夹”。"));

    public Task<MailOperationResult> MoveAsync(IReadOnlyList<MailOperationTarget> targets, string destinationMailbox, CancellationToken ct = default) =>
        RunServerOnlyAsync(targets, ct, (session, accountTargets, token) => MoveAccountAsync(session, accountTargets, token, folders =>
        {
            if (string.IsNullOrWhiteSpace(destinationMailbox)) return Task.FromResult<string?>(null);
            return Task.FromResult<string?>(destinationMailbox);
        }, "移动失败：目标文件夹不存在。"));

    public Task<MailOperationResult> SetReadAsync(IReadOnlyList<MailOperationTarget> targets, bool read, CancellationToken ct = default) =>
        SetFlagsWithLocalAsync(targets, read, null, ct);

    public Task<MailOperationResult> SetStarredAsync(IReadOnlyList<MailOperationTarget> targets, bool starred, CancellationToken ct = default) =>
        SetFlagsWithLocalAsync(targets, null, starred, ct);

    public async Task<IReadOnlyList<RemoteMailboxInfo>> ListMailboxesAsync(string accountId, CancellationToken ct = default)
    {
        return await _criticalSection.RunAsync(accountId, async token =>
        {
            await using var session = await _openSession(accountId, token).ConfigureAwait(false);
            return await session.ListMailboxesAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>删除 / 归档 / 移动是服务器文件夹操作；从 .eml / mbox 导入的本地邮件没有服务器对象，直接逐封失败，不能拿本地高 UID 去碰服务器。</summary>
    private async Task<MailOperationResult> RunServerOnlyAsync(
        IReadOnlyList<MailOperationTarget> targets,
        CancellationToken ct,
        Func<IImapMailSession, IReadOnlyList<MailOperationTarget>, CancellationToken, Task<MailOperationResult>> run)
    {
        var remote = targets.Where(t => !t.IsLocal).ToList();
        var localFailures = targets.Where(t => t.IsLocal)
            .Select(t => new MailOperationFailure(t, "本地导入邮件只在本地，不能执行服务器删除 / 移动。"))
            .ToList();
        if (remote.Count == 0)
            return new MailOperationResult(Array.Empty<string>(), Array.Empty<MailOperationMove>(), localFailures);
        var result = await RunAccountBatchesAsync(remote, ct, run).ConfigureAwait(false);
        return new MailOperationResult(result.SucceededIds, result.Moves, result.Failures.Concat(localFailures).ToList());
    }

    /// <summary>已读 / 星标对导入邮件只写本地 SQLite；服务器邮件仍按原流程先改服务器再落库。</summary>
    private async Task<MailOperationResult> SetFlagsWithLocalAsync(
        IReadOnlyList<MailOperationTarget> targets,
        bool? read,
        bool? starred,
        CancellationToken ct)
    {
        var local = targets.Where(t => t.IsLocal).ToList();
        var remote = targets.Where(t => !t.IsLocal).ToList();
        var succeeded = new List<string>();
        var failures = new List<MailOperationFailure>();
        if (local.Count > 0)
        {
            try
            {
                await _emails.ApplyOperationFlagsAsync(local.Select(t => t.EmailId).ToList(), read, starred, ct).ConfigureAwait(false);
                succeeded.AddRange(local.Select(t => t.EmailId));
            }
            catch (Exception ex)
            {
                foreach (var target in local) failures.Add(new MailOperationFailure(target, "本地标记更新失败：" + Describe(ex)));
            }
        }
        if (remote.Count > 0)
        {
            var result = await RunAccountBatchesAsync(remote, ct, (session, accountTargets, token) => SetFlagsAccountAsync(session, accountTargets, token, read, starred)).ConfigureAwait(false);
            succeeded.AddRange(result.SucceededIds);
            failures.AddRange(result.Failures);
        }
        return new MailOperationResult(succeeded, Array.Empty<MailOperationMove>(), failures);
    }

    private async Task<MailOperationResult> RunAccountBatchesAsync(
        IReadOnlyList<MailOperationTarget> targets,
        CancellationToken ct,
        Func<IImapMailSession, IReadOnlyList<MailOperationTarget>, CancellationToken, Task<MailOperationResult>> run)
    {
        var succeeded = new List<string>();
        var moves = new List<MailOperationMove>();
        var failures = new List<MailOperationFailure>();

        foreach (var accountGroup in targets.GroupBy(t => t.AccountId, StringComparer.Ordinal))
        {
            try
            {
                var part = await _criticalSection.RunAsync(accountGroup.Key, async token =>
                {
                    await using var session = await _openSession(accountGroup.Key, token).ConfigureAwait(false);
                    return await run(session, accountGroup.ToList(), token).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                succeeded.AddRange(part.SucceededIds);
                moves.AddRange(part.Moves);
                failures.AddRange(part.Failures);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                foreach (var target in accountGroup) failures.Add(new MailOperationFailure(target, Describe(ex)));
            }
        }
        return new MailOperationResult(succeeded, moves, failures);
    }

    private async Task<MailOperationResult> DeleteAccountAsync(IImapMailSession session, IReadOnlyList<MailOperationTarget> targets, CancellationToken ct)
    {
        var succeeded = new List<string>();
        var moves = new List<MailOperationMove>();
        var failures = new List<MailOperationFailure>();
        IReadOnlyList<RemoteMailboxInfo> folders;
        try
        {
            folders = await session.ListMailboxesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new MailOperationResult(succeeded, moves, targets.Select(t => new MailOperationFailure(t, Describe(ex))).ToList());
        }
        var trash = FindMailbox(folders, RemoteMailboxRole.Trash);

        foreach (var mailboxGroup in targets.GroupBy(t => t.Mailbox, StringComparer.Ordinal))
        {
            var permanent = trash != null && string.Equals(mailboxGroup.Key, trash.Name, StringComparison.Ordinal);
            if (!permanent && trash == null)
            {
                foreach (var target in mailboxGroup) failures.Add(new MailOperationFailure(target, "删除失败：服务器没有返回废纸篓文件夹。"));
                continue;
            }

            if (permanent)
            {
                var batch = mailboxGroup.ToList();
                try
                {
                    await session.PermanentlyDeleteMessagesAsync(mailboxGroup.Key, batch.Select(t => t.Uid).ToList(), ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    foreach (var target in batch) failures.Add(new MailOperationFailure(target, Describe(ex)));
                    continue;
                }

                try
                {
                    var paths = await _emails.DeleteMessagesAfterServerSuccessAsync(batch.Select(t => t.EmailId).ToList(), ct).ConfigureAwait(false);
                    await _emails.CleanupBodyFilesAsync(batch[0].AccountId, paths, _rawStore.Cache, ct).ConfigureAwait(false);
                    succeeded.AddRange(batch.Select(t => t.EmailId));
                }
                catch (Exception ex)
                {
                    foreach (var target in batch) failures.Add(new MailOperationFailure(target, "服务器已永久删除，但本地更新失败：" + Describe(ex)));
                }
                continue;
            }

            var movePart = await MoveMailboxBatchAsync(session, mailboxGroup.ToList(), trash!.Name, ct).ConfigureAwait(false);
            succeeded.AddRange(movePart.SucceededIds);
            moves.AddRange(movePart.Moves);
            failures.AddRange(movePart.Failures);
        }
        return new MailOperationResult(succeeded, moves, failures);
    }

    private async Task<MailOperationResult> MoveAccountAsync(
        IImapMailSession session,
        IReadOnlyList<MailOperationTarget> targets,
        CancellationToken ct,
        Func<IReadOnlyList<RemoteMailboxInfo>, Task<string?>> resolveDestination,
        string missingDestinationError)
    {
        var succeeded = new List<string>();
        var moves = new List<MailOperationMove>();
        var failures = new List<MailOperationFailure>();
        IReadOnlyList<RemoteMailboxInfo> folders;
        try
        {
            folders = await session.ListMailboxesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new MailOperationResult(succeeded, moves, targets.Select(t => new MailOperationFailure(t, Describe(ex))).ToList());
        }
        var destination = await resolveDestination(folders).ConfigureAwait(false);
        if (destination == null || folders.All(f => !string.Equals(f.Name, destination, StringComparison.Ordinal)))
        {
            foreach (var target in targets) failures.Add(new MailOperationFailure(target, missingDestinationError));
            return new MailOperationResult(succeeded, moves, failures);
        }

        foreach (var mailboxGroup in targets.GroupBy(t => t.Mailbox, StringComparer.Ordinal))
        {
            if (string.Equals(mailboxGroup.Key, destination, StringComparison.Ordinal))
            {
                foreach (var target in mailboxGroup) failures.Add(new MailOperationFailure(target, "邮件已经在目标文件夹中。"));
                continue;
            }
            var part = await MoveMailboxBatchAsync(session, mailboxGroup.ToList(), destination, ct).ConfigureAwait(false);
            succeeded.AddRange(part.SucceededIds);
            moves.AddRange(part.Moves);
            failures.AddRange(part.Failures);
        }
        return new MailOperationResult(succeeded, moves, failures);
    }

    private async Task<MailOperationResult> MoveMailboxBatchAsync(
        IImapMailSession session,
        IReadOnlyList<MailOperationTarget> batch,
        string destinationMailbox,
        CancellationToken ct)
    {
        var failures = new List<MailOperationFailure>();
        var rows = new Dictionary<string, StoredEmail>(StringComparer.Ordinal);
        var executable = new List<MailOperationTarget>();
        foreach (var target in batch)
        {
            var row = await _emails.GetByIdAsync(target.EmailId, ct).ConfigureAwait(false);
            if (row == null) failures.Add(new MailOperationFailure(target, "本地数据库里找不到这封邮件，未执行服务器操作。"));
            else
            {
                rows[target.EmailId] = row;
                executable.Add(target);
            }
        }
        if (executable.Count == 0) return new MailOperationResult(Array.Empty<string>(), Array.Empty<MailOperationMove>(), failures);

        IReadOnlyList<UidMapping> mappings;
        try
        {
            mappings = await session.MoveMessagesAsync(batch[0].Mailbox, executable.Select(t => t.Uid).ToList(), destinationMailbox, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            foreach (var target in executable) failures.Add(new MailOperationFailure(target, Describe(ex)));
            return new MailOperationResult(Array.Empty<string>(), Array.Empty<MailOperationMove>(), failures);
        }

        var moves = new List<MailOperationMove>();
        var localMoves = new List<LocalEmailMove>();
        var sourcePaths = new List<string>();
        var targetsByUid = executable.ToDictionary(t => t.Uid);
        foreach (var mapping in mappings)
        {
            if (!targetsByUid.TryGetValue(mapping.SourceUid, out var target)) continue;
            var source = rows[target.EmailId];
            var destinationPath = _rawStore.GetMessagePath(source.AccountId, destinationMailbox, mapping.DestinationUid);
            moves.Add(new MailOperationMove(target.EmailId, EmailIdentity.Build(source.AccountId, destinationMailbox, mapping.DestinationUid), destinationMailbox, mapping.DestinationUid));
            localMoves.Add(new LocalEmailMove(source, destinationMailbox, mapping.DestinationUid, destinationPath));
        }
        var mappedUids = mappings.Select(m => m.SourceUid).ToHashSet();
        foreach (var missing in executable.Where(t => !mappedUids.Contains(t.Uid)))
            failures.Add(new MailOperationFailure(missing, "服务器没有返回这封邮件的目标 UID 映射；这封邮件本地未改。"));

        try
        {
            foreach (var move in localMoves)
            {
                if (move.Source.BodyState == MailDownloadState.Complete)
                {
                    var sourcePath = _rawStore.FindCompleteMessagePath(move.Source.AccountId, move.Source.Mailbox, move.Source.ImapUid ?? 0, move.Source.BodyLocalPath);
                    if (sourcePath != null)
                    {
                        await CopyFileAsync(sourcePath, move.DestinationBodyPath, ct).ConfigureAwait(false);
                        if (!string.Equals(sourcePath, move.DestinationBodyPath, StringComparison.OrdinalIgnoreCase)) sourcePaths.Add(sourcePath);
                    }
                }
            }
            await _emails.MoveMessagesAfterServerSuccessAsync(localMoves, ct).ConfigureAwait(false);
            await _emails.CleanupBodyFilesAsync(batch[0].AccountId, sourcePaths, _rawStore.Cache, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            foreach (var target in executable) failures.Add(new MailOperationFailure(target, "服务器已移动，但本地更新失败：" + Describe(ex)));
            return new MailOperationResult(Array.Empty<string>(), Array.Empty<MailOperationMove>(), failures);
        }

        return new MailOperationResult(moves.Select(m => m.SourceId).ToList(), moves, failures);
    }

    private async Task<MailOperationResult> SetFlagsAccountAsync(
        IImapMailSession session,
        IReadOnlyList<MailOperationTarget> targets,
        CancellationToken ct,
        bool? read,
        bool? starred)
    {
        var succeeded = new List<string>();
        var failures = new List<MailOperationFailure>();
        foreach (var mailboxGroup in targets.GroupBy(t => t.Mailbox, StringComparer.Ordinal))
        {
            var batch = mailboxGroup.ToList();
            try
            {
                if (read.HasValue)
                    await session.SetSeenAsync(mailboxGroup.Key, batch.Select(t => t.Uid).ToList(), read.Value, ct).ConfigureAwait(false);
                else
                    await session.SetFlaggedAsync(mailboxGroup.Key, batch.Select(t => t.Uid).ToList(), starred!.Value, ct).ConfigureAwait(false);
                succeeded.AddRange(batch.Select(t => t.EmailId));
            }
            catch (Exception ex)
            {
                foreach (var target in batch) failures.Add(new MailOperationFailure(target, Describe(ex)));
            }
        }

        if (succeeded.Count > 0)
        {
            try
            {
                await _emails.ApplyOperationFlagsAsync(succeeded, read, starred, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var ids = succeeded.ToHashSet(StringComparer.Ordinal);
                succeeded.Clear();
                foreach (var target in targets.Where(t => ids.Contains(t.EmailId)))
                    failures.Add(new MailOperationFailure(target, "服务器已修改标记，但本地更新失败：" + Describe(ex)));
            }
        }
        return new MailOperationResult(succeeded, Array.Empty<MailOperationMove>(), failures);
    }

    private static RemoteMailboxInfo? FindMailbox(IReadOnlyList<RemoteMailboxInfo> folders, RemoteMailboxRole role) =>
        folders.FirstOrDefault(f => f.Role == role);

    private static async Task CopyFileAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var temp = destinationPath + ".moving";
        await using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
        File.Move(temp, destinationPath, true);
    }

    private static string Describe(Exception ex) => ex.GetType().Name + ": " + ex.Message;
}
