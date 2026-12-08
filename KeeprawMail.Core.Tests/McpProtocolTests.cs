using System.Text;
using System.Text.Json.Nodes;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Mcp;
using KeeprawMail.Core.Tests.Sync;

namespace KeeprawMail.Core.Tests;

/// <summary>MCP JSON-RPC 协议形状、错误码、工具清单和一行一消息字节流测试。</summary>
public class McpProtocolTests : IAsyncLifetime
{
    private readonly SyncTestDb _db = new();

    public async Task InitializeAsync() => await _db.WithAccountsAsync("a", "b");
    public Task DisposeAsync() { _db.Dispose(); return Task.CompletedTask; }

    [Fact]
    public async Task Initialize_AndToolsList_HaveExpectedShape()
    {
        var handler = Handler(out _);
        var init = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"fake","version":"1"}}}"""));
        Assert.Equal("2025-06-18", init!["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("KeeprawMail", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        var list = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""));
        var tools = list!["result"]!["tools"]!.AsArray();
        Assert.Equal(new[]
        {
            "mail.accounts.list", "mail.messages.list", "mail.messages.search", "mail.messages.read", "mail.drafts.create"
        }, tools.Select(t => t!["name"]!.GetValue<string>()).ToArray());
        Assert.All(tools, t => Assert.Equal("object", t!["inputSchema"]!["type"]!.GetValue<string>()));
    }


    [Fact]
    public async Task ModernDiscovery_UsesCurrentStableVersion_AndUnsupportedVersionListsSupported()
    {
        var handler = Handler(out _);
        var discover = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":"d","method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"fake","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}}"""));
        var result = discover!["result"]!;
        Assert.Equal("complete", result["resultType"]!.GetValue<string>());
        Assert.Equal("2026-07-28", result["supportedVersions"]!.AsArray()[0]!.GetValue<string>());
        Assert.Equal("KeeprawMail", result["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]!.GetValue<string>());

        var unsupported = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":"u","method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"1900-01-01"}}}"""));
        Assert.Equal(-32022, unsupported!["error"]!["code"]!.GetValue<int>());
        Assert.Equal("1900-01-01", unsupported["error"]!["data"]!["requested"]!.GetValue<string>());
        Assert.Contains(unsupported["error"]!["data"]!["supported"]!.AsArray(), v => v!.GetValue<string>() == "2026-07-28");
    }

    [Fact]
    public async Task ModernToolsListAndCall_IncludeResultTypeComplete()
    {
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "test");
        await store.SetEnabledAsync(p.Type, p.Id, true);
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailListRead, "a", true);
        var handler = Handler(out _, p.Id);

        var list = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":20,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}"""));
        Assert.Equal("complete", list!["result"]!["resultType"]!.GetValue<string>());

        var call = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":21,"method":"tools/call","params":{"name":"mail.accounts.list","arguments":{},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}"""));
        Assert.Equal("complete", call!["result"]!["resultType"]!.GetValue<string>());
        Assert.False(call["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UnknownMethod_InvalidArguments_AndNotifications_FollowJsonRpcRules()
    {
        var handler = Handler(out _);
        var unknown = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":"x","method":"resources/list"}"""));
        Assert.Equal(-32601, unknown!["error"]!["code"]!.GetValue<int>());
        Assert.Equal("x", unknown["id"]!.GetValue<string>());

        var invalid = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"mail.messages.read","arguments":{}}}"""));
        Assert.Equal(-32602, invalid!["error"]!["code"]!.GetValue<int>());

        Assert.Null(await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")));
        Assert.Null(await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","method":"tools/list"}""")));
    }

    [Fact]
    public async Task UnauthorizedToolCall_ReturnsPermissionDeniedWithoutImap()
    {
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "test");
        await store.SetEnabledAsync(p.Type, p.Id, true);
        var handler = Handler(out var imapCalls, p.Id);
        var response = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"mail.accounts.list","arguments":{}}}"""));
        Assert.Equal(-32001, response!["error"]!["code"]!.GetValue<int>());
        Assert.Contains("没有授权", response["error"]!["message"]!.GetValue<string>());
        Assert.Equal(0, imapCalls[0]);
    }

    [Fact]
    public async Task AllowedAccountsTool_ReturnsStructuredContentAndTextMirror()
    {
        var store = new ExternalPermissionStore(_db.Cs);
        var p = await store.CreatePrincipalAsync(ExternalPrincipalTypes.Mcp, "test");
        await store.SetEnabledAsync(p.Type, p.Id, true);
        await store.SetGrantAsync(p.Type, p.Id, ExternalCapabilities.MailListRead, "a", true);
        var handler = Handler(out _, p.Id);

        var response = await handler.HandleAsync(Parse("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"mail.accounts.list","arguments":{}}}"""));
        var result = response!["result"]!;
        var structured = result["structuredContent"]!;
        var account = Assert.Single(structured["accounts"]!.AsArray());
        Assert.Equal("a", account!["accountId"]!.GetValue<string>());
        Assert.Equal("custom", account["provider"]!.GetValue<string>());
        var text = result["content"]!.AsArray()[0]!["text"]!.GetValue<string>();
        Assert.Contains("\"accountId\":\"a\"", text);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LineConnection_ParseError_ThenValidPing_AreFramedOnePerLine()
    {
        var inputBytes = Encoding.UTF8.GetBytes("not-json\n" + """{"jsonrpc":"2.0","id":7,"method":"ping"}""" + "\n");
        using var input = new MemoryStream(inputBytes);
        using var output = new MemoryStream();
        var handler = Handler(out _);

        await JsonRpcLineConnection.RunAsync(input, output, (node, ct) => handler.HandleAsync(node, ct));

        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        var parseError = JsonNode.Parse(lines[0])!;
        Assert.Equal(-32700, parseError["error"]!["code"]!.GetValue<int>());
        var ping = JsonNode.Parse(lines[1])!;
        Assert.Equal(7, ping["id"]!.GetValue<int>());
        Assert.NotNull(ping["result"]);
    }

    [Fact]
    public async Task LineConnection_OversizedMessage_IsRejected()
    {
        var oversized = new string('x', JsonRpcLineConnection.MaxLineBytes + 1);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(oversized + "\n"));
        using var output = new MemoryStream();
        var handler = Handler(out _);

        await JsonRpcLineConnection.RunAsync(input, output, (node, ct) => handler.HandleAsync(node, ct));

        var line = Encoding.UTF8.GetString(output.ToArray()).Trim();
        Assert.Equal(-32600, JsonNode.Parse(line)!["error"]!["code"]!.GetValue<int>());
    }

    private McpProtocolHandler Handler(out int[] imapCalls, string? principalId = null)
    {
        var calls = new int[1];
        imapCalls = calls;
        var service = new ExternalMailAccessService(_db.Cs, _db.Root, new ExternalPermissionStore(_db.Cs), (_, _) =>
        {
            calls[0]++;
            throw new InvalidOperationException("不应联网");
        });
        return new McpProtocolHandler(ExternalPrincipalTypes.Mcp, principalId ?? "missing-profile", service);
    }

    private static JsonNode Parse(string json) => JsonNode.Parse(json)!;
}
