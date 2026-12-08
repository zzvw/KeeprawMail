using System.Text;
using System.Text.Json.Nodes;
using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Security;

namespace KeeprawMail.Core.Plugins;

/// <summary>
/// 插件请求的统一入口。主体 id 永远由宿主参数绑定，不相信插件自己填的身份；
/// 邮件能力最多 4 个并发，超出立即返回 busy。
/// </summary>
public sealed class PluginBackend : IPluginBackend
{
    public const int MaxPanelContentBytes = 256 * 1024;

    private readonly PluginManifest _manifest;
    private readonly ExternalMailAccessService _mail;
    private readonly PluginStore _plugins;
    private readonly ICredentialStore _credentials;
    private readonly NetworkFetchService _network;
    private readonly ExternalMailWriteService? _writes;
    private readonly IPluginConfirmationPrompt? _confirmationPrompt;
    private readonly Action<string>? _outboxEnqueued;
    private readonly Func<string, string, JsonObject, CancellationToken, Task> _panelContent;
    private readonly SemaphoreSlim _mailSlots = new(4, 4);

    public PluginBackend(
        PluginManifest manifest,
        ExternalMailAccessService mail,
        PluginStore plugins,
        ICredentialStore credentials,
        NetworkFetchService network,
        Func<string, string, JsonObject, CancellationToken, Task> panelContent,
        ExternalMailWriteService? writes = null,
        IPluginConfirmationPrompt? confirmationPrompt = null,
        Action<string>? outboxEnqueued = null)
    {
        _manifest = manifest;
        _mail = mail;
        _plugins = plugins;
        _credentials = credentials;
        _network = network;
        _panelContent = panelContent;
        _writes = writes;
        _confirmationPrompt = confirmationPrompt;
        _outboxEnqueued = outboxEnqueued;
    }

    public async Task<JsonObject?> HandleAsync(string installationId, string method, JsonObject? parameters, CancellationToken ct)
    {
        parameters ??= new JsonObject();
        try
        {
            return method switch
            {
                "mail.accounts.list" => await WithMailSlotAsync(() => ListAccountsAsync(installationId, ct)).ConfigureAwait(false),
                "mail.messages.list" => await WithMailSlotAsync(() => ListMessagesAsync(installationId, parameters, ct)).ConfigureAwait(false),
                "mail.messages.search" => await WithMailSlotAsync(() => SearchMessagesAsync(installationId, parameters, ct)).ConfigureAwait(false),
                "mail.messages.read" => await WithMailSlotAsync(() => ReadMessageAsync(installationId, parameters, ct)).ConfigureAwait(false),
                "mail.drafts.create" => await WithMailSlotAsync(() => CreateDraftAsync(installationId, parameters, ct)).ConfigureAwait(false),
                "mail.drafts.send" => await WithMailSlotAsync(() => SendDraftAsync(installationId, parameters, ct)).ConfigureAwait(false),
                "mail.messages.modify" => await WithMailSlotAsync(() => ModifyMessagesAsync(installationId, parameters, ct)).ConfigureAwait(false),
                "settings.get" => await GetSettingsAsync(installationId, parameters, ct).ConfigureAwait(false),
                "network.fetch" => await NetworkFetchAsync(installationId, parameters, ct).ConfigureAwait(false),
                "panel.setContent" => await SetPanelContentAsync(installationId, parameters, ct).ConfigureAwait(false),
                _ => throw new JsonRpcRemoteException(-32601, $"未知插件方法：{method}"),
            };
        }
        catch (ExternalAccessException ex)
        {
            throw new JsonRpcRemoteException(-32000, ex.Message);
        }
    }

    private async Task<T> WithMailSlotAsync<T>(Func<Task<T>> action)
    {
        if (!await _mailSlots.WaitAsync(0).ConfigureAwait(false))
            throw new ExternalAccessException("busy", "这个插件已有 4 个邮件请求在执行。请等它们结束后再试。");
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _mailSlots.Release();
        }
    }

    private async Task<JsonObject> ListAccountsAsync(string installationId, CancellationToken ct)
    {
        var accounts = await _mail.ListAccountsAsync(ExternalPrincipalTypes.Plugin, installationId, ct).ConfigureAwait(false);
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

    private async Task<JsonObject> ListMessagesAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        var page = await _mail.ListMessagesAsync(
            ExternalPrincipalTypes.Plugin,
            installationId,
            OptionalString(args, "accountId"),
            OptionalString(args, "mailbox"),
            OptionalInt(args, "limit", 50),
            OptionalString(args, "cursor"),
            ct).ConfigureAwait(false);
        return PageJson(page);
    }

    private async Task<JsonObject> SearchMessagesAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        var page = await _mail.SearchMessagesAsync(
            ExternalPrincipalTypes.Plugin,
            installationId,
            RequiredString(args, "query"),
            OptionalString(args, "accountId"),
            OptionalString(args, "mailbox"),
            OptionalInt(args, "limit", 50),
            OptionalString(args, "cursor"),
            ct).ConfigureAwait(false);
        return PageJson(page);
    }

    private async Task<JsonObject> ReadMessageAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        var body = await _mail.ReadMessageAsync(
            ExternalPrincipalTypes.Plugin,
            installationId,
            RequiredString(args, "id"),
            OptionalString(args, "format") ?? "text",
            ct).ConfigureAwait(false);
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
            ["attachmentNames"] = StringArray(body.AttachmentNames),
        };
    }

    private async Task<JsonObject> CreateDraftAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        var result = await _mail.CreateDraftAsync(
            ExternalPrincipalTypes.Plugin,
            installationId,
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

    private async Task<JsonObject> SendDraftAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        if (_writes == null || _confirmationPrompt == null)
            throw new ExternalAccessException("unavailable", "这个宿主没有连接发送确认界面。");
        var result = await _writes.SendDraftAsync(
            ExternalPrincipalTypes.Plugin,
            installationId,
            RequiredString(args, "draftId"),
            _confirmationPrompt,
            ct).ConfigureAwait(false);
        _outboxEnqueued?.Invoke(result.AccountId);
        return new JsonObject
        {
            ["outboxId"] = result.OutboxId,
            ["accountId"] = result.AccountId,
            ["subject"] = result.Subject,
            ["serverDraftDeleteError"] = result.ServerDraftDeleteError,
        };
    }

    private async Task<JsonObject> ModifyMessagesAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        if (_writes == null || _confirmationPrompt == null)
            throw new ExternalAccessException("unavailable", "这个宿主没有连接修改确认界面。");
        if (args["ids"] is not JsonArray idArray)
            throw new ExternalAccessException("invalid_arguments", "mail.messages.modify 缺少 ids 数组。");
        var ids = new List<string>();
        foreach (var node in idArray)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var id) || id.Length == 0)
                throw new ExternalAccessException("invalid_arguments", "ids 每一项必须是非空字符串。");
            ids.Add(id);
        }
        var result = await _writes.ModifyAsync(
            ExternalPrincipalTypes.Plugin,
            installationId,
            RequiredString(args, "action"),
            ids,
            OptionalString(args, "destinationMailbox"),
            _confirmationPrompt,
            ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["succeeded"] = result.Succeeded,
            ["failed"] = result.Failed,
            ["errors"] = StringArray(result.Errors),
        };
    }

    private async Task<JsonObject> GetSettingsAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        var requested = OptionalString(args, "key");
        var rows = await _plugins.GetSettingsAsync(installationId, ct).ConfigureAwait(false);
        var result = new JsonObject();
        foreach (var definition in _manifest.Settings)
        {
            if (requested != null && definition.Key != requested) continue;
            if (definition.Type == "secret")
            {
                var secret = await _credentials.GetAsync(CredentialKeys.PluginSetting(installationId, definition.Key), ct).ConfigureAwait(false);
                result[definition.Key] = new JsonObject
                {
                    ["isSecret"] = true,
                    ["isSet"] = !string.IsNullOrEmpty(secret),
                };
            }
            else
            {
                result[definition.Key] = new JsonObject
                {
                    ["isSecret"] = false,
                    ["value"] = rows.FirstOrDefault(x => x.Key == definition.Key)?.Value ?? "",
                };
            }
        }
        if (requested != null && !result.ContainsKey(requested))
            throw new ExternalAccessException("invalid_arguments", $"插件清单里没有设置项 {requested}。");
        return new JsonObject { ["settings"] = result };
    }

    private async Task<JsonObject> NetworkFetchAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (args["headers"] is JsonObject headerObject)
        {
            foreach (var pair in headerObject)
            {
                if (pair.Value is not JsonValue value || !value.TryGetValue<string>(out var text))
                    throw new ExternalAccessException("invalid_arguments", "headers 的每个值必须是字符串。");
                headers[pair.Key] = text;
            }
        }
        var result = await _network.FetchAsync(installationId, new PluginNetworkFetchInput(
            RequiredString(args, "method").ToUpperInvariant(),
            RequiredString(args, "url"),
            headers,
            OptionalString(args, "body") ?? ""), ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["status"] = result.Status,
            ["contentType"] = result.ContentType,
            ["body"] = result.Body,
        };
    }

    private async Task<JsonObject> SetPanelContentAsync(string installationId, JsonObject args, CancellationToken ct)
    {
        var panelId = RequiredString(args, "panelId");
        if (!_manifest.Panels.Any(panel => panel.Id == panelId))
            throw new ExternalAccessException("invalid_arguments", $"插件清单里没有面板 {panelId}。");
        if (args["blocks"] is not JsonArray blocks)
            throw new ExternalAccessException("invalid_arguments", "panel.setContent 缺少 blocks 数组。");
        var sanitized = new JsonArray();
        var buttonIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in blocks)
        {
            if (node is not JsonObject block) throw new ExternalAccessException("invalid_arguments", "面板块必须是对象。");
            var clean = SanitizeBlock(block, buttonIds);
            sanitized.Add((JsonNode)clean);
        }
        var content = new JsonObject
        {
            ["panelId"] = panelId,
            ["blocks"] = sanitized,
        };
        if (Encoding.UTF8.GetByteCount(content.ToJsonString()) > MaxPanelContentBytes)
            throw new ExternalAccessException("message_too_large", "面板内容超过 256 KiB。");
        await _panelContent(installationId, panelId, content, ct).ConfigureAwait(false);
        return new JsonObject { ["ok"] = true };
    }

    private static JsonObject SanitizeBlock(JsonObject block, HashSet<string> buttonIds)
    {
        var type = RequiredString(block, "type");
        JsonObject clean = type switch
        {
            "heading" => new JsonObject { ["type"] = "heading", ["text"] = CleanText(RequiredString(block, "text"), 1000) },
            "text" => new JsonObject { ["type"] = "text", ["text"] = CleanText(RequiredString(block, "text"), 64 * 1024) },
            "status" => new JsonObject
            {
                ["type"] = "status",
                ["text"] = CleanText(RequiredString(block, "text"), 1000),
                ["state"] = CleanText(OptionalString(block, "state") ?? "info", 32),
            },
            "progress" => new JsonObject
            {
                ["type"] = "progress",
                ["text"] = CleanText(OptionalString(block, "text") ?? "", 1000),
                ["value"] = Math.Clamp(OptionalDouble(block, "value", 0), 0, 1),
            },
            "separator" => new JsonObject { ["type"] = "separator" },
            "button" => new JsonObject(),
            _ => throw new ExternalAccessException("invalid_arguments", $"未知面板块类型：{type}"),
        };
        if (type == "button")
        {
            var id = RequiredString(block, "id");
            if (id.Length > 100 || !buttonIds.Add(id))
                throw new ExternalAccessException("invalid_arguments", "面板按钮 id 为空、过长或重复。");
            clean = new JsonObject
            {
                ["type"] = "button",
                ["id"] = id,
                ["title"] = CleanText(RequiredString(block, "title"), 200),
            };
        }
        return clean;
    }

    private static string CleanText(string text, int maxChars)
    {
        if (text.Length > maxChars) throw new ExternalAccessException("message_too_large", "面板单行文本过长。");
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\n' || ch == '\t' || !char.IsControl(ch)) builder.Append(ch);
        }
        return builder.ToString();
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

    private static string RequiredString(JsonObject args, string name)
    {
        var value = OptionalString(args, name);
        if (value == null) throw new ExternalAccessException("invalid_arguments", $"缺少参数 {name}。");
        return value;
    }

    private static string? OptionalString(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node == null) return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        throw new ExternalAccessException("invalid_arguments", $"参数 {name} 必须是字符串。");
    }

    private static int OptionalInt(JsonObject args, string name, int fallback)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node == null) return fallback;
        if (node is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        throw new ExternalAccessException("invalid_arguments", $"参数 {name} 必须是整数。");
    }

    private static double OptionalDouble(JsonObject args, string name, double fallback)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node == null) return fallback;
        if (node is JsonValue value && value.TryGetValue<double>(out var number)) return number;
        throw new ExternalAccessException("invalid_arguments", $"参数 {name} 必须是数字。");
    }
}
