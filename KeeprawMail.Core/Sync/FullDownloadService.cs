using System.Collections.Concurrent;
using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Storage;

namespace KeeprawMail.Core.Sync;

public enum FullDownloadScope
{
    /// <summary>下载服务器同步到本地的全部邮件。</summary>
    All = 0,
    /// <summary>只下载最近 N 天内的邮件。</summary>
    RecentDays = 1,
}

/// <summary>每账号完整下载策略。<see cref="MaxMessageBytes"/> 为 0 表示不限制大小。</summary>
public sealed record RawDownloadPolicy(FullDownloadScope Scope = FullDownloadScope.All, int RecentDays = 30, long MaxMessageBytes = 0)
{
    public static RawDownloadPolicy Default { get; } = new();

    public bool Includes(StoredEmail email, DateTimeOffset now)
    {
        if (Scope == FullDownloadScope.RecentDays && RecentDays > 0 && email.Date < now.AddDays(-RecentDays)) return false;
        if (MaxMessageBytes > 0 && email.BodySize > MaxMessageBytes) return false;
        return true;
    }
}

public sealed record FullDownloadProgress(
    string AccountId,
    int Completed,
    int Total,
    int Failed,
    int Skipped,
    bool Paused,
    bool Active,
    string Message);

public sealed record FullDownloadResult(int Completed, int Total, int Failed, int Skipped);

/// <summary>
/// 后台完整下载任务：按账号串行、邮件按时间从新到旧；暂停只暂停网络下载，取消可随时终止；
/// 已完成且文件仍存在的邮件不会重复下载，因此应用退出或断线后再次启动会从最后一封未完成邮件继续。
/// </summary>
public sealed class FullDownloadService
{
    private sealed class Runner
    {
        public required CancellationTokenSource Cancellation { get; init; }
        public required Task Task { get; set; }
        public bool Paused;
    }

    private readonly EmailStore _emails;
    private readonly RawMailStore _store;
    private readonly RawMessageDownloader _downloader;
    private readonly Func<string, CancellationToken, Task<IImapMailSession>> _sessionFactory;
    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, Runner> _runners = new(StringComparer.Ordinal);

    public FullDownloadService(EmailStore emails, RawMailStore store, RawMessageDownloader downloader,
        Func<string, CancellationToken, Task<IImapMailSession>> sessionFactory,
        TimeProvider? time = null, Action<string>? log = null)
    {
        _emails = emails;
        _store = store;
        _downloader = downloader;
        _sessionFactory = sessionFactory;
        _time = time ?? TimeProvider.System;
        _log = log;
    }

    public event EventHandler<FullDownloadProgress>? ProgressChanged;

    public bool IsActive => !_runners.IsEmpty;
    public bool IsAccountActive(string accountId) => _runners.ContainsKey(accountId);
    public bool AnyPaused => _runners.Values.Any(r => r.Paused);

    /// <summary>启动某账号后台下载；已在运行时不会启动第二个。</summary>
    public bool Start(string accountId, RawDownloadPolicy policy)
    {
        var cts = new CancellationTokenSource();
        var runner = new Runner { Cancellation = cts, Task = Task.CompletedTask };
        if (!_runners.TryAdd(accountId, runner))
        {
            cts.Dispose();
            return false;
        }
        runner.Task = Task.Run(async () =>
        {
            try
            {
                await RunAccountAsync(accountId, policy, runner, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Report(new FullDownloadProgress(accountId, 0, 0, 0, 0, false, false, "已取消"));
            }
            catch (Exception ex)
            {
                Report(new FullDownloadProgress(accountId, 0, 0, 1, 0, runner.Paused, false, "完整下载失败：" + ex.Message));
                _log?.Invoke($"download {accountId}: fatal {ex.GetType().Name}");
            }
            finally
            {
                _runners.TryRemove(accountId, out _);
                cts.Dispose();
            }
        });
        return true;
    }

    public void PauseAll()
    {
        foreach (var r in _runners.Values) r.Paused = true;
    }

    public void ResumeAll()
    {
        foreach (var r in _runners.Values) r.Paused = false;
    }

    public void Cancel(string accountId)
    {
        if (_runners.TryGetValue(accountId, out var r)) r.Cancellation.Cancel();
    }

    /// <summary>等待某账号当前后台下载完全退出；未运行时立即返回。</summary>
    public async Task WaitForAccountAsync(string accountId, CancellationToken ct = default)
    {
        while (_runners.TryGetValue(accountId, out var runner))
            await runner.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public void CancelAll()
    {
        foreach (var r in _runners.Values) r.Cancellation.Cancel();
    }

    /// <summary>测试与手动触发使用的一次性下载（不带暂停状态）。</summary>
    public Task<FullDownloadResult> RunOnceAsync(string accountId, RawDownloadPolicy policy, CancellationToken ct = default) =>
        RunCoreAsync(accountId, policy, null, ct);

    private async Task RunAccountAsync(string accountId, RawDownloadPolicy policy, Runner runner, CancellationToken ct)
    {
        var result = await RunCoreAsync(accountId, policy, runner, ct).ConfigureAwait(false);
        Report(new FullDownloadProgress(accountId, result.Completed, result.Total, result.Failed, result.Skipped, false, false,
            result.Failed == 0 ? "完整下载完成" : $"完整下载结束，{result.Failed} 封失败"));
    }

    private async Task<FullDownloadResult> RunCoreAsync(string accountId, RawDownloadPolicy policy, Runner? runner, CancellationToken ct)
    {
        var rows = await _emails.GetDownloadRowsAsync(accountId, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var ordered = rows.OrderByDescending(e => e.Date).ThenByDescending(e => e.ImapUid ?? 0).ToList();
        var eligible = ordered.Where(e => policy.Includes(e, now)).ToList();
        var total = eligible.Count;
        var completed = eligible.Count(IsComplete);
        var failed = 0;
        var skipped = 0;

        IImapMailSession? session = null;
        try
        {
            foreach (var row in ordered)
            {
                ct.ThrowIfCancellationRequested();
                await WaitWhilePaused(runner, ct).ConfigureAwait(false);
                var complete = IsComplete(row);
                // v11 前的完整邮件已经有 .eml，但还没有附件 / 回信头元数据；这里只回本机文件补解析，不重新下载，也不受下载日期 / 大小策略影响。
                if (complete && row.LocalParseVersion < 1 && RawMessageRequest.From(row) is { } parseRequest)
                    await _downloader.EnsureAsync(parseRequest, ct).ConfigureAwait(false);
                if (!policy.Includes(row, now))
                {
                    if (row.BodyState != MailDownloadState.Complete)
                    {
                        skipped++;
                        if (row.BodyState != MailDownloadState.Skipped)
                            await _emails.UpdateDownloadStateAsync(row.Id, MailDownloadState.Skipped, null, ct).ConfigureAwait(false);
                    }
                    continue;
                }
                if (complete) continue;
                if (RawMessageRequest.From(row) is not { } request) continue;

                if (session != null && !session.IsConnected)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    session = null;
                }
                session ??= await _sessionFactory(accountId, ct).ConfigureAwait(false);
                var result = await _downloader.EnsureWithSessionAsync(session, request, ct).ConfigureAwait(false);
                if (result.Success)
                {
                    completed++;
                    Report(new FullDownloadProgress(accountId, completed, total, failed, skipped, runner?.Paused ?? false, true,
                        $"正在完整下载 {completed}/{total}"));
                }
                else
                {
                    failed++;
                    _log?.Invoke($"download failed {row.AccountId}/{row.Mailbox}/{row.ImapUid}: {result.Error}");
                    Report(new FullDownloadProgress(accountId, completed, total, failed, skipped, runner?.Paused ?? false, true,
                        $"完整下载失败 {failed} 封"));
                }
            }
        }
        finally
        {
            if (session != null) await session.DisposeAsync().ConfigureAwait(false);
        }

        return new FullDownloadResult(completed, total, failed, skipped);
    }

    private static async Task WaitWhilePaused(Runner? runner, CancellationToken ct)
    {
        while (runner != null && runner.Paused)
            await Task.Delay(200, ct).ConfigureAwait(false);
    }

    private bool IsComplete(StoredEmail email) =>
        email.BodyState == MailDownloadState.Complete
        && _store.FindCompleteMessagePath(email.AccountId, email.Mailbox, email.ImapUid, email.BodyLocalPath) != null;

    private void Report(FullDownloadProgress progress) => ProgressChanged?.Invoke(this, progress);
}
