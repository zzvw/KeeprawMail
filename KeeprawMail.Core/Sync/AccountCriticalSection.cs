using System.Collections.Concurrent;

namespace KeeprawMail.Core.Sync;

/// <summary>
/// 按账号串行执行会读写同一 IMAP 会话的工作。与 <see cref="SingleFlight{TKey,T}"/> 不同，
/// 这里不合并不同的操作，而是排队执行：同步和删除 / 移动 / 标旗不能在同一连接上交错发送命令。
/// </summary>
public sealed class AccountCriticalSection
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<T> RunAsync<T>(string accountId, Func<CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        var gate = _locks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await work(ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
