using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;
using System.Runtime.InteropServices;
using System.IO.Pipes;
using System.Threading;

namespace KeeprawMail
{
    public static class Program
    {
        [DllImport("Microsoft.ui.xaml.dll")]
        private static extern void XamlCheckProcessRequirements();

        [STAThread]
        static void Main(string[] args)
        {
            // 降级到旧版本前使用：把 DPAPI 安全存储中的凭据写回数据库明文列，然后退出。
            if (Array.Exists(args, a => a == "--rollback-credential-migration"))
            {
                var restored = new Data.DatabaseContext().RollbackCredentialMigrationAsync().GetAwaiter().GetResult();
                System.Diagnostics.Debug.WriteLine($"[Program] Credential migration rolled back for {restored} account(s).");
                return;
            }

            // MCP bridge 只做 stdio ↔ 命名管道字节转发，必须在 WinUI / Xaml 初始化前返回；
            // KeeprawMail 自己不会启动它，只有外部 AI 客户端按用户复制的命令启动。
            if (Array.Exists(args, a => a == "--mcp-bridge"))
            {
                Environment.ExitCode = RunMcpBridge(args);
                return;
            }

            XamlCheckProcessRequirements();

            WinRT.ComWrappersSupport.InitializeComWrappers();

            Application.Start((p) =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
        }

        private static int RunMcpBridge(string[] args)
        {
            string? profile = null;
            for (var i = 0; i < args.Length - 1; i++)
                if (args[i] == "--profile") profile = args[i + 1];
            if (string.IsNullOrWhiteSpace(profile))
            {
                Console.Error.WriteLine("缺少 --profile 参数。");
                return 2;
            }

            try
            {
                var pipeName = Services.McpHostService.PipeNameFor(profile);
                KeeprawMail.Core.Mcp.McpBridge.RunAsync(
                    Console.OpenStandardInput(),
                    Console.OpenStandardOutput(),
                    async ct =>
                    {
                        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                        try
                        {
                            await pipe.ConnectAsync(2000, ct);
                            return pipe;
                        }
                        catch
                        {
                            await pipe.DisposeAsync();
                            throw;
                        }
                    }).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception)
            {
                // bridge 是外部 AI 客户端启动的帮助进程；stderr 只给通用原因，不泄露管道名 / 系统错误细节。
                Console.Error.WriteLine("主程序未运行或 MCP 未开启。");
                return 1;
            }
        }
    }
}
