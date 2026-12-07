using KeeprawMail.Models;
using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Sync;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace KeeprawMail.Services
{
    /// <summary>
    /// IMAP 服务
    /// 负责与邮件服务器通信，同步邮件头并下载完整原始邮件
    /// </summary>
    public class ImapService : IDisposable
    {
        private readonly ImapClient _client;

        public ImapService()
        {
            _client = new ImapClient();
        }

        public ImapService(AccountProfile account) : this()
        {
            // 可以在这里初始化，或者调用 ConnectAsync
            // 目前 ConnectAsync 会处理连接，所以这里不需要做太多
        }

        /// <summary>
        /// 连接到 IMAP 服务器并认证。
        /// 代理由 ProxyResolver 统一解析（全局 / 继承 / 直连 / 覆盖），
        /// OAuth Token 由 TokenManager 统一提供与刷新，本类不再自行刷新。
        /// </summary>
        /// <param name="account">账号配置信息</param>
        public async Task ConnectAsync(AccountProfile account, CancellationToken cancellationToken = default)
        {
            if (_client.IsConnected)
                await _client.DisconnectAsync(true, cancellationToken);


            // 1. 解析代理（全局 / 继承 / 直连 / 覆盖）
            ProxyEndpoint proxy;
            try
            {
                proxy = await AppServices.ResolveProxyAsync(account);
            }
            catch (Exception ex)
            {
                throw new MailSyncException(SyncStage.ResolveProxy, $"{account.Email} 的代理配置无效：{ex.Message}", ex);
            }
            NetworkClientFactory.ConfigureMailClient(_client, proxy);
            _client.Timeout = 30000;
            DiagnosticLog.Write("imap", $"{account.Email} connect {account.ImapServer}:{account.ImapPort} via {proxy.Kind} {proxy.Host}:{proxy.Port}");

            // 2. TCP（经代理）+ TLS：993 隐式 TLS；其它端口强制 STARTTLS
            var sslOptions = account.ImapPort == 993
                ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.StartTls;
            await MailConnectionDiagnostics.ConnectAsync(_client, account.ImapServer, account.ImapPort, sslOptions, proxy, cancellationToken);
            DiagnosticLog.Write("imap", $"{account.Email} connected, tls={_client.IsSecure}");

            // 3. 认证（OAuth XOAUTH2 或密码）
            await MailConnectionDiagnostics.AuthenticateAsync(
                () => AppServices.AuthenticateAsync(_client, account, proxy, cancellationToken),
                account.Email, account.IsOAuth, cancellationToken);
            DiagnosticLog.Write("imap", $"{account.Email} authenticated ({(account.IsOAuth ? "XOAUTH2" : "password")})");
        }

        /// <summary>
        /// 获取需要同步的常用邮件文件夹。
        /// </summary>
        public Task<List<string>> GetFoldersToSyncAsync()
        {
            var folders = new List<string>();
            if (_client.Inbox == null)
                throw new MailSyncException(SyncStage.ListFolders, "服务器没有返回收件箱（INBOX）。");

            AddFolderIfFound(folders, _client.Inbox);
            AddSpecialFolderIfFound(folders, SpecialFolder.Sent);
            AddSpecialFolderIfFound(folders, SpecialFolder.Drafts);
            AddSpecialFolderIfFound(folders, SpecialFolder.Trash);
            AddSpecialFolderIfFound(folders, SpecialFolder.Junk);
            AddSpecialFolderIfFound(folders, SpecialFolder.Archive);

            return Task.FromResult(folders);
        }

        /// <summary>
        /// 把找到的文件夹加入同步列表，并避免重复。
        /// </summary>
        private static void AddFolderIfFound(List<string> folders, IMailFolder? folder)
        {
            if (folder == null)
            {
                return;
            }

            if (!folders.Any(x => x.Equals(folder.FullName, StringComparison.OrdinalIgnoreCase)))
            {
                folders.Add(folder.FullName);
            }
        }

        /// <summary>
        /// 尝试读取服务商标记过的特殊文件夹。
        /// </summary>
        private void AddSpecialFolderIfFound(List<string> folders, SpecialFolder specialFolder)
        {
            try
            {
                AddFolderIfFound(folders, _client.GetFolder(specialFolder));
            }
            catch (FolderNotFoundException)
            {
                System.Diagnostics.Debug.WriteLine($"[ImapService] Special folder not found: {specialFolder}");
            }
            catch (NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine($"[ImapService] Special folder not supported: {specialFolder}");
            }
        }

        /// <summary>
        /// 为同步建立连接：连接 + TLS + 认证（统一代理与 TokenManager）→ 列举需要同步的文件夹 → 创建 UID 增量同步会话。
        /// 返回的会话释放时一并断开本连接。旧的 SyncHeadersAsync（按序号取最近 50 封）与按需正文下载已移除。
        /// </summary>
        public static async Task<AccountSyncConnection> ConnectForSyncAsync(AccountProfile account, CancellationToken cancellationToken = default)
        {
            var service = new ImapService();
            try
            {
                await service.ConnectAsync(account, cancellationToken);

                List<string> folders;
                try
                {
                    folders = await service.GetFoldersToSyncAsync();
                }
                catch (MailSyncException) { throw; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new MailSyncException(SyncStage.ListFolders, $"列举 {account.Email} 的文件夹失败：{ex.Message}", ex);
                }

                var session = await service.CreateSessionAsync(cancellationToken);
                return new AccountSyncConnection(session, folders);
            }
            catch
            {
                service.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 为完整下载 / 打开尚未落地的邮件建立会话：使用邮件所属账号自己的代理配置与 TokenManager（与同步完全相同的连接路径），
        /// 需要联网时也不会绕过代理直连。返回的会话释放时一并断开连接。
        /// </summary>
        public static async Task<IImapMailSession> OpenSessionAsync(AccountProfile account, CancellationToken cancellationToken = default)
        {
            var service = new ImapService();
            try
            {
                await service.ConnectAsync(account, cancellationToken);
                return await service.CreateSessionAsync(cancellationToken);
            }
            catch
            {
                service.Dispose();
                throw;
            }
        }

        private async Task<IImapMailSession> CreateSessionAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await MailKitImapSession.CreateAsync(_client, this, enableQResync: true, cancellationToken);
            }
            catch (ImapCommandException ex)
            {
                // 服务器宣称支持 QRESYNC 但 ENABLE 失败：退回 CONDSTORE / UID 核对策略，不影响同步正确性
                DiagnosticLog.Write("imap", $"ENABLE QRESYNC failed ({ex.Response}), falling back");
                return await MailKitImapSession.CreateAsync(_client, this, enableQResync: false, cancellationToken);
            }
        }

        public void Dispose()
        {
            _client.Dispose();
        }

    }
}
