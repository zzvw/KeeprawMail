namespace KeeprawMail.Core.Mcp;

/// <summary>stdio ↔ 命名管道的纯字节转发，不解析邮件、不缓存内容、不访问数据库。</summary>
public static class McpBridge
{
    public static async Task RunAsync(
        Stream standardInput,
        Stream standardOutput,
        Func<CancellationToken, Task<Stream>> connectPipe,
        CancellationToken ct = default)
    {
        await using var pipe = await connectPipe(ct).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clientToServer = CopyAsync(standardInput, pipe, linked.Token);
        var serverToClient = CopyAsync(pipe, standardOutput, linked.Token);
        await Task.WhenAny(clientToServer, serverToClient).ConfigureAwait(false);
        linked.Cancel();
        try { await Task.WhenAll(clientToServer, serverToClient).ConfigureAwait(false); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (IOException) { }
    }

    private static async Task CopyAsync(Stream input, Stream output, CancellationToken ct)
    {
        var buffer = new byte[8192];
        while (!ct.IsCancellationRequested)
        {
            int read;
            try { read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false); }
            catch (IOException) { return; }
            if (read == 0) return;
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
    }
}
