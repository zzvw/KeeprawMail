using KeeprawMail.Core.ExternalAccess;
using KeeprawMail.Core.Mcp;
using KeeprawMail.Core.Sync;
using System;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace KeeprawMail.Services
{
    /// <summary>应用进程内的 MCP 命名管道宿主。全局关闭 / 无启用 profile 时不创建任何管道。</summary>
    public static class McpHostService
    {
        private static readonly object Gate = new();
        private static McpHostController? _controller;
        private static Data.DatabaseContext? _db;
        private static SettingsService? _settings;

        public static string CurrentUserKey => WindowsIdentity.GetCurrent().User?.Value ?? WindowsIdentity.GetCurrent().Name;

        public static void Initialize(Data.DatabaseContext db, SettingsService settings)
        {
            lock (Gate)
            {
                _db = db;
                _settings = settings;
                if (_controller == null)
                {
                    var permissions = new ExternalPermissionStore(db.ConnectionString);
                    _controller = new McpHostController(permissions, profile => CreateProfileServer(db, profile));
                }
            }
        }

        public static async Task ReloadAsync(CancellationToken ct = default)
        {
            McpHostController controller;
            SettingsService settings;
            lock (Gate)
            {
                if (_controller == null || _settings == null) throw new InvalidOperationException("MCP 宿主尚未初始化。");
                controller = _controller;
                settings = _settings;
            }
            var enabled = await settings.GetMcpEnabledAsync();
            await controller.ReloadAsync(enabled, ct);
        }

        public static async Task ShutdownAsync()
        {
            McpHostController? controller;
            lock (Gate)
            {
                controller = _controller;
                _controller = null;
            }
            if (controller != null) await controller.DisposeAsync();
        }

        public static string PipeNameFor(string profileId) => McpPipeNames.ForProfile(CurrentUserKey, profileId);

        public static string BridgeCommandFor(string profileId)
        {
            var exe = Environment.ProcessPath ?? "KeeprawMail.exe";
            var args = new JsonArray();
            args.Add((JsonNode?)JsonValue.Create("--mcp-bridge"));
            args.Add((JsonNode?)JsonValue.Create("--profile"));
            args.Add((JsonNode?)JsonValue.Create(profileId));
            return new JsonObject
            {
                ["command"] = exe,
                ["args"] = args,
            }.ToJsonString();
        }

        private static McpProfileServer CreateProfileServer(Data.DatabaseContext db, ExternalPrincipal profile)
        {
            var permissions = new ExternalPermissionStore(db.ConnectionString);
            var mail = new ExternalMailAccessService(
                db.ConnectionString,
                Data.AppPaths.Root,
                permissions,
                async (accountId, ct) =>
                {
                    var account = (await db.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId)
                        ?? throw new ExternalAccessException("not_found", "没有找到这个账号。");
                    return await ImapService.OpenSessionAsync(account, ct);
                });
            var pipeName = PipeNameFor(profile.Id);
            return new McpProfileServer(profile.Id, pipeName, mail, () => CreateCurrentUserPipe(pipeName));
        }

        private static NamedPipeServerStream CreateCurrentUserPipe(string pipeName)
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user == null) throw new InvalidOperationException("无法确定当前 Windows 用户，MCP 管道不会启动。");
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            return NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                McpProfileServer.MaxConcurrentConnections + 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                security);
        }
    }
}
