using System.Text.Json.Nodes;
using KeeprawMail.Core.ExternalAccess;

namespace KeeprawMail.Core.Plugins;

public sealed class PluginManifestException(string message) : Exception(message);

public sealed record PluginPermissionRequest(string Capability, string Reason);
public sealed record PluginSettingDefinition(string Key, string Title, string Type, bool Required);
public sealed record PluginUiButton(string Id, string Title, string? Panel, bool ReadsComposeContext);
public sealed record PluginUiMenu(string Id, string Title);
public sealed record PluginUiPanel(string Id, string Title);

public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string Description,
    string Entrypoint,
    IReadOnlyList<string> Args,
    IReadOnlyList<PluginPermissionRequest> Permissions,
    IReadOnlyList<PluginSettingDefinition> Settings,
    IReadOnlyList<PluginUiButton> ReadingButtons,
    IReadOnlyList<PluginUiButton> ComposeButtons,
    IReadOnlyList<PluginUiMenu> ContextMenus,
    IReadOnlyList<PluginUiPanel> Panels)
{
    public const int SchemaVersion = 1;
    public const int HostApiVersion = 1;

    public static PluginManifest Parse(string json)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject ?? throw new PluginManifestException("plugin.json 顶层必须是对象。");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new PluginManifestException("plugin.json 不是合法 JSON。" );
        }

        var schema = RequiredInt(root, "schemaVersion");
        if (schema != SchemaVersion) throw new PluginManifestException($"不支持的 plugin.json schemaVersion：{schema}。");
        var minHost = RequiredInt(root, "minHostApiVersion");
        if (minHost > HostApiVersion) throw new PluginManifestException("插件要求的宿主 API 版本过高。");

        var id = RequiredString(root, "id");
        if (id.IndexOfAny(new[] { '/', '\\' }) >= 0) throw new PluginManifestException("插件 id 不能包含路径分隔符。");
        var entrypoint = RequiredString(root, "entrypoint");
        ValidatePackageRelativePath(entrypoint);
        if (!entrypoint.Replace('\\', '/').EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new PluginManifestException("插件入口必须是包内 .exe 文件。");

        var permissions = new List<PluginPermissionRequest>();
        foreach (var node in RequiredArray(root, "permissions"))
        {
            var obj = node as JsonObject ?? throw new PluginManifestException("permissions 项必须是对象。");
            var capability = RequiredString(obj, "capability");
            if (!ExternalCapabilities.IsKnown(capability)) throw new PluginManifestException($"插件请求未知权限：{capability}");
            var reason = RequiredString(obj, "reason");
            if (permissions.Any(p => p.Capability == capability)) throw new PluginManifestException("插件重复申请同一权限。");
            permissions.Add(new PluginPermissionRequest(capability, reason));
        }

        var settings = new List<PluginSettingDefinition>();
        foreach (var node in OptionalArray(root, "settings"))
        {
            var obj = node as JsonObject ?? throw new PluginManifestException("settings 项必须是对象。");
            var key = RequiredString(obj, "key");
            if (!key.All(c => char.IsLetterOrDigit(c) || c is '_' or '-')) throw new PluginManifestException("设置 key 只能包含字母、数字、下划线和连字符。");
            var type = RequiredString(obj, "type");
            if (type is not ("url" or "secret" or "string")) throw new PluginManifestException($"未知设置类型：{type}");
            if (settings.Any(x => x.Key == key)) throw new PluginManifestException("插件设置 key 重复。");
            settings.Add(new PluginSettingDefinition(key, RequiredString(obj, "title"), type, obj["required"]?.GetValue<bool>() == true));
        }

        var ui = root["ui"] as JsonObject ?? new JsonObject();
        var panels = ReadPanels(ui);
        var reading = ReadButtons(ui, "readingButtons");
        var compose = ReadButtons(ui, "composeButtons");
        var menus = ReadMenus(ui);
        var ids = reading.Select(x => x.Id).Concat(compose.Select(x => x.Id)).Concat(menus.Select(x => x.Id)).Concat(panels.Select(x => x.Id)).ToList();
        if (ids.Count != ids.Distinct(StringComparer.Ordinal).Count()) throw new PluginManifestException("插件按钮 / 菜单 / 面板 id 重复。");
        foreach (var button in reading.Concat(compose))
            if (button.Panel != null && panels.All(p => p.Id != button.Panel))
                throw new PluginManifestException($"按钮 {button.Id} 指向不存在的面板 {button.Panel}。");

        return new PluginManifest(
            id,
            RequiredString(root, "name"),
            RequiredString(root, "version"),
            root["description"]?.GetValue<string>() ?? "",
            entrypoint,
            ReadStringArray(root, "args"),
            permissions,
            settings,
            reading,
            compose,
            menus,
            panels);
    }

    public static void ValidatePackageRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new PluginManifestException("包内路径不能为空。");
        var normalized = path.Replace('\\', '/');
        if (Path.IsPathRooted(path) || normalized.StartsWith('/') || normalized.StartsWith("//") || normalized.Contains(':'))
            throw new PluginManifestException("包内路径不能是绝对路径、UNC 或带盘符路径。");
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".."))
            throw new PluginManifestException("包内路径不能包含 . 或 ..。");
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in parts)
        {
            if (part.IndexOfAny(invalid) >= 0 || part.EndsWith(' ') || part.EndsWith('.'))
                throw new PluginManifestException("包内路径含有 Windows 不允许的文件名字符。");
            if (IsWindowsDeviceName(part)) throw new PluginManifestException("包内路径不能使用 Windows 设备名。");
        }
    }

    private static bool IsWindowsDeviceName(string name)
    {
        var stem = name.Split('.')[0].TrimEnd();
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && stem.Length == 4 && char.IsDigit(stem[3]))
            || (stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase) && stem.Length == 4 && char.IsDigit(stem[3]));
    }

    private static IReadOnlyList<PluginUiPanel> ReadPanels(JsonObject ui)
    {
        var result = new List<PluginUiPanel>();
        foreach (var node in OptionalArray(ui, "panels"))
        {
            var obj = node as JsonObject ?? throw new PluginManifestException("panels 项必须是对象。");
            result.Add(new PluginUiPanel(RequiredString(obj, "id"), RequiredString(obj, "title")));
        }
        return result;
    }

    private static IReadOnlyList<PluginUiButton> ReadButtons(JsonObject ui, string property)
    {
        var result = new List<PluginUiButton>();
        foreach (var node in OptionalArray(ui, property))
        {
            var obj = node as JsonObject ?? throw new PluginManifestException(property + " 项必须是对象。");
            result.Add(new PluginUiButton(
                RequiredString(obj, "id"),
                RequiredString(obj, "title"),
                obj["panel"]?.GetValue<string>(),
                obj["readsComposeContext"]?.GetValue<bool>() == true));
        }
        return result;
    }

    private static IReadOnlyList<PluginUiMenu> ReadMenus(JsonObject ui)
    {
        var result = new List<PluginUiMenu>();
        foreach (var node in OptionalArray(ui, "contextMenus"))
        {
            var obj = node as JsonObject ?? throw new PluginManifestException("contextMenus 项必须是对象。");
            result.Add(new PluginUiMenu(RequiredString(obj, "id"), RequiredString(obj, "title")));
        }
        return result;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonObject obj, string property)
    {
        var result = new List<string>();
        foreach (var node in OptionalArray(obj, property))
            result.Add((node as JsonValue)?.GetValue<string>() ?? throw new PluginManifestException(property + " 只能是字符串数组。"));
        return result;
    }

    private static string RequiredString(JsonObject obj, string property)
    {
        var value = obj[property]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(value)) throw new PluginManifestException($"plugin.json 缺少 {property}。");
        return value.Trim();
    }

    private static int RequiredInt(JsonObject obj, string property)
    {
        if (obj[property] is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        throw new PluginManifestException($"plugin.json 缺少整数 {property}。");
    }

    private static JsonArray RequiredArray(JsonObject obj, string property) =>
        obj[property] as JsonArray ?? throw new PluginManifestException($"plugin.json 缺少数组 {property}。");

    private static JsonArray OptionalArray(JsonObject obj, string property) =>
        obj[property] as JsonArray ?? new JsonArray();
}
