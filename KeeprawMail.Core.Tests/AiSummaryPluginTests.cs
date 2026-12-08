using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Plugins;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Storage;
using KeeprawMail.Core.Sync;
using KeeprawMail.Core.Tests.Sync;
using MimeKit;

namespace KeeprawMail.Core.Tests;

/// <summary>示例 AI 插件的端到端测试：插件进程逻辑 ↔ stdio JSON-RPC ↔ 真实宿主后端 ↔ 本机假 AI HTTP 服务。</summary>
public class AiSummaryPluginTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();
    private readonly NetworkClientFactory _clients = new();

    public async Task InitializeAsync() => await _db.WithAccountsAsync("a");
    public Task DisposeAsync()
    {
        _clients.Dispose();
        _db.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ExamplePlugin_ReadsAuthorizedLocalMail_FetchesFakeAi_AndWritesNativePanel()
    {
        var mail = await SaveRawAsync("a", "INBOX", "预算邮件", "请在明天下午五点前确认第一季度预算。");
        await using var ai = new FakeAiServer();
        var endpoint = NetworkFetchService.NormalizeAndValidateUrl(ai.Url + "/v1/chat/completions");
        const string installationId = "ai-summary-e2e";
        var manifestJson = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ai-summary-plugin.json"));
        var manifest = PluginManifest.Parse(manifestJson);
        Assert.Equal("dev.keepraw.ai-summary", manifest.Id);
        Assert.Contains(manifest.Permissions, x => x.Capability == ExternalCapabilities.MailBodyRead);
        Assert.Contains(manifest.Permissions, x => x.Capability == ExternalCapabilities.NetworkFetch);

        var permissions = new ExternalPermissionStore(_db.Cs);
        await permissions.CreatePrincipalAsync(ExternalPrincipalTypes.Plugin, manifest.Name, id: installationId);
        await permissions.SetEnabledAsync(ExternalPrincipalTypes.Plugin, installationId, true);
        await permissions.SetGrantAsync(ExternalPrincipalTypes.Plugin, installationId, ExternalCapabilities.MailBodyRead, "a", true);
        await permissions.SetNetworkGrantAsync(ExternalPrincipalTypes.Plugin, installationId, endpoint, true);
        await _db.Credentials.SetAsync(CredentialKeys.PluginSetting(installationId, "apiKey"), "sk-ai-secret");
        var plugins = new PluginStore(_db.Cs);
        var now = DateTimeOffset.UtcNow;
        await plugins.InsertAsync(new PluginInstallation(installationId, manifest.Id, manifest.Name, manifest.Version, "test", Path.Combine(_db.Root, "plugin"), PluginInstallationStatuses.Ready, "", manifestJson, now, now));
        await plugins.SetSettingAsync(installationId, "endpoint", endpoint, false);
        await plugins.SetSettingAsync(installationId, "model", "fake-model", false);

        var finalPanel = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mailAccess = new ExternalMailAccessService(_db.Cs, _db.Root, permissions, (_, _) => throw new InvalidOperationException("读本地正文不允许联网"));
        var network = new NetworkFetchService(_clients, permissions, _db.Credentials, _ => Task.FromResult(ProxyEndpoint.Direct));
        var backend = new PluginBackend(manifest, mailAccess, plugins, _db.Credentials, network, (_, _, content, _) =>
        {
            if (PanelContains(content, "预算确认")) finalPanel.TrySetResult((JsonObject)content.DeepClone());
            return Task.CompletedTask;
        });

        using var hostToPlugin = new MemoryPipe();
        using var pluginToHost = new MemoryPipe();
        var pluginTask = KeeprawMail.Examples.AiSummary.Program.RunAsync(hostToPlugin, pluginToHost);
        await using var hostRpc = new JsonRpcDuplex(pluginToHost, hostToPlugin, "test-host-", (method, parameters, ct) => backend.HandleAsync(installationId, method, parameters, ct));
        await hostRpc.CallAsync("plugin.initialize", new JsonObject
        {
            ["protocolVersion"] = PluginManifest.HostApiVersion,
            ["installationId"] = installationId,
            ["dataDirectory"] = _db.Root,
        }, TimeSpan.FromSeconds(3));
        await hostRpc.NotifyAsync("ui.readingButtonClicked", new JsonObject
        {
            ["buttonId"] = "summarize",
            ["emailId"] = mail.Id,
            ["panel"] = "summary",
        });

        var panel = await finalPanel.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(PanelContains(panel, "预算确认"));
        Assert.Equal("Bearer sk-ai-secret", ai.LastAuthorization);
        var aiRequest = JsonNode.Parse(ai.LastRequestBody) as JsonObject;
        var userPrompt = aiRequest?["messages"]?[1]?["content"]?.GetValue<string>() ?? "";
        Assert.Contains("请在明天下午五点前确认第一季度预算", userPrompt);
        Assert.Equal("fake-model", aiRequest?["model"]?.GetValue<string>());
        Assert.DoesNotContain("sk-ai-secret", ai.LastRequestBody);
        Assert.Equal(1, ai.RequestCount);

        await hostRpc.NotifyAsync("app.shutdown", new JsonObject());
        await pluginTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task PluginBackend_RejectsUnauthorizedReadAndNetworkBeforeAnyExternalCall()
    {
        var mail = await SaveRawAsync("a", "INBOX", "秘密", "不能给未授权插件看");
        const string installationId = "ai-summary-denied";
        var manifest = PluginManifest.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ai-summary-plugin.json")));
        var permissions = new ExternalPermissionStore(_db.Cs);
        await permissions.CreatePrincipalAsync(ExternalPrincipalTypes.Plugin, manifest.Name, id: installationId);
        await permissions.SetEnabledAsync(ExternalPrincipalTypes.Plugin, installationId, true);
        var plugins = new PluginStore(_db.Cs);
        var mailAccess = new ExternalMailAccessService(_db.Cs, _db.Root, permissions, (_, _) => throw new InvalidOperationException("不应联网"));
        var network = new NetworkFetchService(_clients, permissions, _db.Credentials, _ => throw new InvalidOperationException("不应读取代理"));
        var backend = new PluginBackend(manifest, mailAccess, plugins, _db.Credentials, network, (_, _, _, _) => Task.CompletedTask);

        var read = await Assert.ThrowsAsync<JsonRpcRemoteException>(() => backend.HandleAsync(installationId, "mail.messages.read", new JsonObject { ["id"] = mail.Id }, CancellationToken.None));
        Assert.Contains("mail.body.read", read.Message);
        var fetch = await Assert.ThrowsAsync<JsonRpcRemoteException>(() => backend.HandleAsync(installationId, "network.fetch", new JsonObject
        {
            ["method"] = "POST",
            ["url"] = "http://127.0.0.1:9/ai",
            ["headers"] = new JsonObject(),
            ["body"] = "{}",
        }, CancellationToken.None));
        Assert.Contains("network.fetch", fetch.Message);

        var list = await Assert.ThrowsAsync<JsonRpcRemoteException>(() => backend.HandleAsync(installationId, "mail.accounts.list", new JsonObject(), CancellationToken.None));
        Assert.Contains("mail.list.read", list.Message);
        var page = await Assert.ThrowsAsync<JsonRpcRemoteException>(() => backend.HandleAsync(installationId, "mail.messages.list", new JsonObject { ["accountId"] = "a" }, CancellationToken.None));
        Assert.Contains("mail.list.read", page.Message);
        var search = await Assert.ThrowsAsync<JsonRpcRemoteException>(() => backend.HandleAsync(installationId, "mail.messages.search", new JsonObject { ["query"] = "秘密" }, CancellationToken.None));
        Assert.Contains("mail.search", search.Message);
        var draft = await Assert.ThrowsAsync<JsonRpcRemoteException>(() => backend.HandleAsync(installationId, "mail.drafts.create", new JsonObject
        {
            ["accountId"] = "a",
            ["to"] = "to@example.test",
            ["subject"] = "未授权",
            ["plainText"] = "不能创建",
        }, CancellationToken.None));
        Assert.Contains("mail.draft.create", draft.Message);
    }

    [Fact]
    public async Task HostManagerListAndDispose_DoesNotStartPluginProcessOrNetworkWhenNothingIsUsed()
    {
        var processStarts = 0;
        var proxyReads = 0;
        var imapCalls = 0;
        await using var manager = new PluginHostManager(
            _db.Cs,
            _db.Root,
            _db.Credentials,
            _clients,
            _ => { proxyReads++; return Task.FromResult(ProxyEndpoint.Direct); },
            (_, _) => { imapCalls++; throw new InvalidOperationException("不应连接 IMAP"); },
            new NeverPrompt(),
            new CountingProcessFactory(() => processStarts++));

        Assert.Empty(await manager.ListAsync());
        Assert.Equal(0, processStarts);
        Assert.Equal(0, proxyReads);
        Assert.Equal(0, imapCalls);
    }

    private static bool PanelContains(JsonObject content, string text)
    {
        if (content["blocks"] is not JsonArray blocks) return false;
        return blocks.OfType<JsonObject>().Any(block => block["text"]?.GetValue<string>()?.Contains(text, StringComparison.Ordinal) == true);
    }

    private async Task<StoredEmail> SaveRawAsync(string account, string mailbox, string subject, string body)
    {
        const uint uid = 1;
        var id = EmailIdentity.Build(account, mailbox, uid);
        var path = _db.RawStore.GetMessagePath(account, mailbox, uid);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("Sender <sender@example.test>"));
        message.To.Add(MailboxAddress.Parse("to@example.test"));
        message.Subject = subject;
        message.Date = new DateTimeOffset(2026, 1, 20, 12, 0, 0, TimeSpan.Zero);
        message.Body = new TextPart("plain") { Text = body };
        await using (var file = File.Create(path)) await message.WriteToAsync(file);
        var mail = new StoredEmail
        {
            Id = id,
            AccountId = account,
            Mailbox = mailbox,
            ImapUid = uid,
            Subject = subject,
            SenderName = "Sender",
            SenderAddress = "sender@example.test",
            Recipients = "to@example.test",
            Date = message.Date,
            Snippet = body,
            BodyLocalPath = path,
            BodySize = new FileInfo(path).Length,
            BodyState = MailDownloadState.Complete,
        };
        await _db.Emails.SaveAsync(new[] { mail });
        return mail;
    }

    private sealed class NeverPrompt : IPluginConfirmationPrompt
    {
        public Task<bool> ConfirmSendAsync(PluginSendConfirmation confirmation, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> ConfirmDeleteAsync(PluginDeleteConfirmation confirmation, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class CountingProcessFactory(Action onStart) : IPluginProcessFactory
    {
        public IPluginProcess Start(PluginProcessStartInfo startInfo)
        {
            onStart();
            throw new InvalidOperationException("这个测试不应启动插件进程。");
        }
    }

    private sealed class FakeAiServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();

        public FakeAiServer()
        {
            Port = FreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(Loop);
        }

        public int Port { get; }
        public string Url => $"http://127.0.0.1:{Port}";
        public string LastAuthorization { get; private set; } = "";
        public string LastRequestBody { get; private set; } = "";
        public int RequestCount;

        private static int FreePort()
        {
            using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private async Task Loop()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    Interlocked.Increment(ref RequestCount);
                    LastAuthorization = context.Request.Headers["Authorization"] ?? "";
                    using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                    LastRequestBody = await reader.ReadToEndAsync();
                    var response = new JsonObject
                    {
                        ["choices"] = new JsonArray(new JsonObject
                        {
                            ["message"] = new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = "预算确认：需要在明天下午五点前回复确认第一季度预算。",
                            },
                        }),
                    }.ToJsonString();
                    var bytes = Encoding.UTF8.GetBytes(response);
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                });
            }
        }

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            _listener.Close();
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MemoryPipe : Stream, IDisposable
    {
        private readonly object _gate = new();
        private readonly Queue<byte[]> _chunks = new();
        private readonly SemaphoreSlim _available = new(0);
        private byte[]? _current;
        private int _offset;
        private bool _closed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_closed) throw new IOException("pipe closed");
                _chunks.Enqueue(buffer.ToArray());
            }
            _available.Release();
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_current == null && _chunks.Count > 0)
                    {
                        _current = _chunks.Dequeue();
                        _offset = 0;
                    }
                    if (_current != null)
                    {
                        var count = Math.Min(buffer.Length, _current.Length - _offset);
                        _current.AsSpan(_offset, count).CopyTo(buffer.Span);
                        _offset += count;
                        if (_offset == _current.Length) _current = null;
                        return count;
                    }
                    if (_closed) return 0;
                }
                await _available.WaitAsync(cancellationToken);
            }
        }

        protected override void Dispose(bool disposing)
        {
            lock (_gate) _closed = true;
            _available.Release();
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
