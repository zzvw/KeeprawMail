using System.Text.Json.Nodes;
using KeeprawMail.Core.Compose;
using KeeprawMail.Core.ExternalAccess;

namespace KeeprawMail.Core.Mcp;

/// <summary>
/// MCP initialize / tools/list / tools/call。只使用 JsonObject DOM，不用反射式序列化，适配 Native AOT。
/// 权限判断全部在 ExternalMailAccessService；这里只做协议、参数校验和 JSON 形状转换。
/// </summary>
public sealed class McpProtocolHandler
{
    public const string LatestSupportedProtocolVersion = "2026-07-28";
    public const string LatestLegacyProtocolVersion = "2025-11-25";

    private static readonly string[] SupportedProtocolVersionList =
    {
        "2026-07-28",
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        "2024-11-05",
    };
    private static readonly HashSet<string> SupportedProtocolVersions = new(SupportedProtocolVersionList, StringComparer.Ordinal);

    private readonly string _principalType;
    private readonly string _principalId;
    private readonly ExternalMailAccessService _mail;

    public McpProtocolHandler(string principalType, string principalId, ExternalMailAccessService mail)
    {
        _principalType = principalType;
        _principalId = principalId;
        _mail = mail;
    }

    public async Task<JsonObject?> HandleAsync(JsonNode? message, CancellationToken ct = default)
    {
        if (message is not JsonObject obj)
            return Error(null, -32600, "Invalid Request: 只接受单个 JSON-RPC 对象，不接受批处理数组。");

        var id = obj.TryGetPropertyValue("id", out var idNode) ? idNode?.DeepClone() : null;
        var hasId = obj.ContainsKey("id");
        var method = obj["method"]?.GetValueSafeString();
        if (string.IsNullOrWhiteSpace(method))
        {
            return hasId ? Error(id, -32600, "Invalid Request: method 缺失。") : null;
        }

        try
        {
            var parameters = obj["params"] as JsonObject;
            var modernVersion = parameters?["_meta"] is JsonObject meta
                ? meta["io.modelcontextprotocol/protocolVersion"]?.GetValueSafeString()
                : null;
            if (method != "initialize" && modernVersion != null && !SupportedProtocolVersions.Contains(modernVersion))
                return hasId ? UnsupportedVersion(id, modernVersion) : null;
            var modern = modernVersion == LatestSupportedProtocolVersion;

            return method switch
            {
                "server/discover" => hasId ? Result(id, DiscoverResult()) : null,
                "initialize" => hasId ? Result(id, InitializeResult(parameters)) : null,
                "notifications/initialized" => null,
                "ping" => hasId ? Result(id, new JsonObject()) : null,
                "tools/list" => hasId ? Result(id, ToolsListResult(modern)) : null,
                "tools/call" => hasId ? await HandleToolCallAsync(id, parameters, modern, ct).ConfigureAwait(false) : null,
                _ => hasId ? Error(id, -32601, $"Method not found: {method}") : null,
            };
        }
        catch (ExternalAccessException ex)
        {
            var code = ex.Code switch
            {
                "invalid_arguments" => -32602,
                "permission_denied" => -32001,
                "not_found" => -32002,
                "body_not_downloaded" => -32003,
                "principal_disabled" => -32004,
                "message_too_large" => -32005,
                _ => -32000,
            };
            return Error(id, code, ex.Message, ex.BodyState == null ? null : new JsonObject { ["bodyState"] = ex.BodyState });
        }
        catch (ComposeException ex)
        {
            return Error(id, -32602, ex.Message);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Error(id, -32603, "工具执行失败：" + ex.Message);
        }
    }

    private async Task<JsonObject> HandleToolCallAsync(JsonNode? id, JsonObject? parameters, bool modern, CancellationToken ct)
    {
        var name = parameters?["name"]?.GetValueSafeString();
        if (string.IsNullOrWhiteSpace(name)) return Error(id, -32602, "tools/call 缺少 name。");
        var args = parameters?["arguments"] as JsonObject ?? new JsonObject();
        var structured = name switch
        {
            "mail.accounts.list" => await ListAccountsAsync(ct).ConfigureAwait(false),
            "mail.messages.list" => await ListMessagesAsync(args, ct).ConfigureAwait(false),
            "mail.messages.search" => await SearchMessagesAsync(args, ct).ConfigureAwait(false),
            "mail.messages.read" => await ReadMessageAsync(args, ct).ConfigureAwait(false),
            "mail.drafts.create" => await CreateDraftAsync(args, ct).ConfigureAwait(false),
            _ => throw new ExternalAccessException("invalid_arguments", $"未知工具：{name}"),
        };
        return Result(id, ToolResult(structured, modern));
    }

    private async Task<JsonObject> ListAccountsAsync(CancellationToken ct)
    {
        var accounts = await _mail.ListAccountsAsync(_principalType, _principalId, ct).ConfigureAwait(false);
        var array = new JsonArray();
        foreach (var account in accounts)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["accountId"] = account.AccountId,
                ["email"] = account.Email,
                ["provider"] = account.Provider,
                ["displayName"] = account.DisplayName,
            });
        }
        return new JsonObject { ["accounts"] = array };
    }

    private async Task<JsonObject> ListMessagesAsync(JsonObject args, CancellationToken ct)
    {
        var page = await _mail.ListMessagesAsync(
            _principalType,
            _principalId,
            OptionalString(args, "accountId"),
            OptionalString(args, "mailbox"),
            OptionalInt(args, "limit", 50),
            OptionalString(args, "cursor"),
            ct).ConfigureAwait(false);
        return PageJson(page);
    }

    private async Task<JsonObject> SearchMessagesAsync(JsonObject args, CancellationToken ct)
    {
        var query = RequiredString(args, "query");
        var page = await _mail.SearchMessagesAsync(
            _principalType,
            _principalId,
            query,
            OptionalString(args, "accountId"),
            OptionalString(args, "mailbox"),
            OptionalInt(args, "limit", 50),
            OptionalString(args, "cursor"),
            ct).ConfigureAwait(false);
        return PageJson(page);
    }

    private async Task<JsonObject> ReadMessageAsync(JsonObject args, CancellationToken ct)
    {
        var body = await _mail.ReadMessageAsync(
            _principalType,
            _principalId,
            RequiredString(args, "id"),
            OptionalString(args, "format") ?? "text",
            ct).ConfigureAwait(false);
        var attachments = new JsonArray();
        foreach (var name in body.AttachmentNames) attachments.Add((JsonNode?)JsonValue.Create(name));
        return new JsonObject
        {
            ["id"] = body.Id,
            ["accountId"] = body.AccountId,
            ["mailbox"] = body.Mailbox,
            ["subject"] = body.Subject,
            ["senderName"] = body.SenderName,
            ["senderAddress"] = body.SenderAddress,
            ["recipients"] = body.Recipients,
            ["cc"] = body.Cc,
            ["date"] = body.Date.ToString("o"),
            ["body"] = body.Body,
            ["isHtml"] = body.IsHtml,
            ["attachmentNames"] = attachments,
        };
    }

    private async Task<JsonObject> CreateDraftAsync(JsonObject args, CancellationToken ct)
    {
        var result = await _mail.CreateDraftAsync(
            _principalType,
            _principalId,
            new ExternalDraftInput(
                RequiredString(args, "accountId"),
                RequiredString(args, "to"),
                OptionalString(args, "cc") ?? "",
                OptionalString(args, "bcc") ?? "",
                OptionalString(args, "subject") ?? "",
                RequiredString(args, "plainText")),
            ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["draftId"] = result.DraftId,
            ["accountId"] = result.AccountId,
            ["serverMailbox"] = result.ServerMailbox,
            ["serverUid"] = result.ServerUid,
            ["updatedAt"] = result.UpdatedAt.ToString("o"),
        };
    }

    private static JsonArray StringArray(IReadOnlyList<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add((JsonNode?)JsonValue.Create(value));
        return array;
    }

    private static JsonObject PageJson(ExternalMessagePage page)
    {
        var items = new JsonArray();
        foreach (var item in page.Items)
        {
            items.Add((JsonNode)new JsonObject
            {
                ["id"] = item.Id,
                ["accountId"] = item.AccountId,
                ["mailbox"] = item.Mailbox,
                ["subject"] = item.Subject,
                ["senderName"] = item.SenderName,
                ["senderAddress"] = item.SenderAddress,
                ["recipients"] = item.Recipients,
                ["cc"] = item.Cc,
                ["date"] = item.Date.ToString("o"),
                ["isRead"] = item.IsRead,
                ["isStarred"] = item.IsStarred,
                ["hasAttachment"] = item.HasAttachment,
                ["hitFields"] = StringArray(item.HitFields),
            });
        }
        return new JsonObject
        {
            ["items"] = items,
            ["total"] = page.Total,
            ["nextCursor"] = page.NextCursor,
            ["isIndexBuilding"] = page.IsIndexBuilding,
        };
    }

    private static JsonObject ToolResult(JsonObject structured, bool modern)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray((JsonNode)new JsonObject
            {
                ["type"] = "text",
                ["text"] = structured.ToJsonString(),
            }),
            ["structuredContent"] = structured,
            ["isError"] = false,
        };
        if (modern) result["resultType"] = "complete";
        return result;
    }

    private static JsonObject ToolsListResult(bool modern)
    {
        var result = new JsonObject { ["tools"] = BuildTools() };
        if (modern) result["resultType"] = "complete";
        return result;
    }

    private static JsonObject DiscoverResult()
    {
        var versions = new JsonArray();
        foreach (var version in SupportedProtocolVersionList) versions.Add((JsonNode?)JsonValue.Create(version));
        return new JsonObject
        {
            ["resultType"] = "complete",
            ["supportedVersions"] = versions,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject(),
            },
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/serverInfo"] = new JsonObject
                {
                    ["name"] = "KeeprawMail",
                    ["version"] = "1.0",
                },
            },
            ["instructions"] = "Use the mail tools to read only locally available KeeprawMail data or create drafts. Sending, modifying and deleting mail are not available.",
        };
    }

    private static JsonObject UnsupportedVersion(JsonNode? id, string requested)
    {
        var versions = new JsonArray();
        foreach (var version in SupportedProtocolVersionList) versions.Add((JsonNode?)JsonValue.Create(version));
        return Error(id, -32022, "Unsupported protocol version", new JsonObject
        {
            ["supported"] = versions,
            ["requested"] = requested,
        });
    }

    private static JsonObject InitializeResult(JsonObject? parameters)
    {
        var requested = parameters?["protocolVersion"]?.GetValueSafeString();
        var version = requested != null && SupportedProtocolVersions.Contains(requested) && requested != LatestSupportedProtocolVersion
            ? requested
            : LatestLegacyProtocolVersion;
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "KeeprawMail",
                ["version"] = "1.0",
            },
        };
    }

    private static JsonArray BuildTools()
    {
        return new JsonArray
        {
            (JsonNode)Tool(
                "mail.accounts.list",
                "List KeeprawMail accounts allowed for this MCP profile. No secrets or server credentials are returned.",
                Schema("")),
            (JsonNode)Tool(
                "mail.messages.list",
                "List mail metadata from the local KeeprawMail index. Snippets and bodies are not included.",
                Schema("""
                "accountId":{"type":"string","description":"Optional account id returned by mail.accounts.list"},
                "mailbox":{"type":"string","description":"Optional mailbox name. Omit for INBOX"},
                "limit":{"type":"integer","minimum":1,"maximum":100,"default":50},
                "cursor":{"type":"string","description":"Opaque pagination cursor"}
                """)),
            (JsonNode)Tool(
                "mail.messages.search",
                "Search the local full-text mail index. Results contain metadata only, not body text.",
                Schema("""
                "query":{"type":"string","description":"KeeprawMail search query"},
                "accountId":{"type":"string"},
                "mailbox":{"type":"string"},
                "limit":{"type":"integer","minimum":1,"maximum":100,"default":50},
                "cursor":{"type":"string"}
                """)),
            (JsonNode)Tool(
                "mail.messages.read",
                "Read the plain text or HTML body of one fully downloaded local email. Missing bodies are not downloaded on demand.",
                Schema("""
                "id":{"type":"string","description":"Mail id returned by list or search"},
                "format":{"type":"string","enum":["text","html"],"default":"text"}
                """)),
            (JsonNode)Tool(
                "mail.drafts.create",
                "Create a plain-text server draft in the account's Drafts mailbox.",
                Schema("""
                "accountId":{"type":"string"},
                "to":{"type":"string"},
                "cc":{"type":"string"},
                "bcc":{"type":"string"},
                "subject":{"type":"string"},
                "plainText":{"type":"string"}
                """)),
        };
    }

    private static JsonObject Tool(string name, string description, JsonObject inputSchema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = inputSchema,
    };

    private static JsonObject Schema(string properties)
    {
        var text = "{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{" + properties + "}}";
        return JsonNode.Parse(text)!.AsObject();
    }

    private static string RequiredString(JsonObject args, string name)
    {
        var value = OptionalString(args, name);
        if (value == null) throw new ExternalAccessException("invalid_arguments", $"缺少参数 {name}。");
        return value;
    }

    private static string? OptionalString(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node == null) return null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
            throw new ExternalAccessException("invalid_arguments", $"参数 {name} 必须是字符串。");
        return text;
    }

    private static int OptionalInt(JsonObject args, string name, int fallback)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node == null) return fallback;
        if (node is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        throw new ExternalAccessException("invalid_arguments", $"参数 {name} 必须是整数。");
    }

    private static JsonObject Result(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static JsonObject Error(JsonNode? id, int code, string message, JsonObject? data = null) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = data == null
            ? new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            }
            : new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
                ["data"] = data,
            },
    };
}

internal static class JsonNodeExtensions
{
    public static string? GetValueSafeString(this JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return null;
    }
}
