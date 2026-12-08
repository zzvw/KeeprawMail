using System.Security.Cryptography;
using System.Text;

namespace KeeprawMail.Core.Plugins;

/// <summary>
/// 一次性、短时间有效、绑定安装实例 / 动作 / 请求内容指纹的内存确认令牌。
/// 令牌只在主程序进程内保存；先消费再执行，重放或内容变化都会失败。
/// </summary>
public sealed class PluginConfirmationCenter
{
    private sealed record Entry(string InstallationId, string Action, string Fingerprint, DateTimeOffset ExpiresAt);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _tokens = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly TimeSpan _lifetime;

    public PluginConfirmationCenter(TimeProvider? time = null, TimeSpan? lifetime = null)
    {
        _time = time ?? TimeProvider.System;
        _lifetime = lifetime ?? TimeSpan.FromMinutes(2);
    }

    public string Issue(string installationId, string action, string fingerprint)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexString(bytes).ToLowerInvariant();
        lock (_gate)
        {
            PruneExpired();
            _tokens[token] = new Entry(installationId, action, fingerprint, _time.GetUtcNow().Add(_lifetime));
        }
        return token;
    }

    public void Consume(string token, string installationId, string action, string fingerprint)
    {
        Entry? entry;
        lock (_gate)
        {
            PruneExpired();
            if (!_tokens.TryGetValue(token, out entry))
                throw new InvalidOperationException("缺少当次界面确认令牌。");
            _tokens.Remove(token);
        }
        if (entry.InstallationId != installationId || entry.Action != action || entry.Fingerprint != fingerprint)
            throw new InvalidOperationException("确认令牌与本次请求内容不匹配，已拒绝执行。");
    }

    public static string Fingerprint(params string[] parts)
    {
        using var sha = SHA256.Create();
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
            var zero = new byte[] { 0 };
            sha.TransformBlock(zero, 0, 1, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private void PruneExpired()
    {
        var now = _time.GetUtcNow();
        foreach (var pair in _tokens.Where(x => x.Value.ExpiresAt <= now).ToList()) _tokens.Remove(pair.Key);
    }
}
