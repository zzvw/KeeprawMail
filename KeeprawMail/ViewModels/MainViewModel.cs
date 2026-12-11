using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeeprawMail.Data;
using KeeprawMail.Models;
using KeeprawMail.Core.Sync;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace KeeprawMail.ViewModels
{
#pragma warning disable MVVMTK0045 // Ignore AOT warning for MVP

    /// <summary>
    /// 主视图模型
    /// 负责 MainWindow 的业务逻辑
    /// </summary>
    public partial class MainViewModel : ObservableObject
    {
        private readonly DatabaseContext _databaseContext;
        private readonly Services.ImapService _imapService;
        private bool _conversationGroupingEnabled = true;
        private readonly System.Collections.Generic.List<EmailMessage> _listItems = new();

        public MainViewModel(DatabaseContext databaseContext)
        {
            _databaseContext = databaseContext;
            _imapService = new Services.ImapService();
            // 在 UI 线程上构造：后台完整下载的进度通过它回到 UI 线程更新状态栏
            _uiContext = System.Threading.SynchronizationContext.Current;
            Emails = new ObservableCollection<EmailMessage>();
            FolderItems = new ObservableCollection<FolderListItem>();
            // 列表增删（含删除命令）后刷新搜索空状态 / “加载更多”的可见性
            Emails.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(ListEmptyVisibility));
                if (_listMode != ListMode.Inbox && !_searchRunning) RaiseSearchUiChanged();
            };
            
            // 从数据库加载邮件；同时启动完整正文索引后台队列（迁移 / 新邮件 / 新下载都会经过这个队列）
            Services.AppServices.Plugins.OutboxEnqueued += accountId => { _ = ProcessOutboxAsync(); };
            StartSearchIndexer();
            _ = InitializeOutboxAsync();
            _ = LoadLocalEmailsAsync();
        }

        /// <summary>
        /// 邮件列表集合
        /// </summary>
        [ObservableProperty]
        private ObservableCollection<EmailMessage> emails;

        /// <summary>左侧文件夹面板：顶部“全部收件箱”，下面按账号分组。</summary>
        [ObservableProperty]
        private ObservableCollection<FolderListItem> folderItems = new();

        /// <summary>文件夹面板当前选中的行。</summary>
        [ObservableProperty]
        private FolderListItem? selectedFolderItem;

        /// <summary>搜索是否限定在当前列表范围（全部收件箱或所选文件夹）。</summary>
        [ObservableProperty]
        private bool searchOnlyCurrentFolder;

        /// <summary>
        /// 账号列表集合
        /// </summary>
        [ObservableProperty]
        private ObservableCollection<AccountProfile> accounts = new();

        /// <summary>
        /// 当前选中的账号
        /// </summary>
        [ObservableProperty]
        private AccountProfile? selectedAccount;

        /// <summary>
        /// 当前选中的邮件
        /// </summary>
        [ObservableProperty]
        private EmailMessage? selectedEmail;

        partial void OnSelectedEmailChanged(EmailMessage? value)
        {
            if (value != null && Accounts.Count > 0)
            {
                SelectedAccount = Accounts.FirstOrDefault(a => a.Id == value.AccountId);
            }
        }

        /// <summary>
        /// 搜索查询关键词
        /// </summary>
        [ObservableProperty]
        private string searchQuery = string.Empty;

        /// <summary>
        /// 状态信息 (用于调试或底部状态栏)
        /// </summary>
        [ObservableProperty]
        private string statusMessage = "Ready";

        [ObservableProperty]
        private string downloadProgressText = string.Empty;

        [ObservableProperty]
        private bool isDownloadPaused;

        [ObservableProperty]
        private string outboxStatusText = string.Empty;

        public Microsoft.UI.Xaml.Visibility OutboxStatusVisibility =>
            string.IsNullOrEmpty(OutboxStatusText) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

        partial void OnOutboxStatusTextChanged(string value) => OnPropertyChanged(nameof(OutboxStatusVisibility));

        [ObservableProperty]
        private string autoReceiveStatusText = string.Empty;

        public Microsoft.UI.Xaml.Visibility AutoReceiveStatusVisibility =>
            string.IsNullOrEmpty(AutoReceiveStatusText) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

        partial void OnAutoReceiveStatusTextChanged(string value) => OnPropertyChanged(nameof(AutoReceiveStatusVisibility));

        /// <summary>托盘图标未读数（只统计所有账号 INBOX）。</summary>
        public event EventHandler<int>? UnreadTotalChanged;

        /// <summary>
        /// 从数据库重新加载账号与当前列表：默认首页时加载统一收件箱；搜索状态下保留搜索关键词并重新执行本地搜索（不会悄悄跳回收件箱）。
        /// 同步结束、设置页删除 / 修改账号后都调用这里。
        /// </summary>
        /// <param name="updateStatus">
        /// 为 false 时不改写状态栏：同步结束后重载列表，不能用“已加载 N 封邮件”覆盖刚产生的同步错误。
        /// </param>
        public async Task LoadLocalEmailsAsync(bool updateStatus = true)
        {
            try
            {
                _conversationGroupingEnabled = await App.SettingsService.GetConversationGroupingEnabledAsync();
                var localAccounts = await _databaseContext.GetAccountsAsync();
                Accounts.Clear();
                foreach (var account in localAccounts)
                {
                    Accounts.Add(account);
                }
            }
            catch (System.Exception ex)
            {
                StatusMessage = $"加载失败: {ex.Message}";
                System.Diagnostics.Debug.WriteLine($"LoadLocalEmailsAsync Error: {ex}");
                return;
            }

            try
            {
                await LoadFolderPanelAsync();
            }
            catch (System.Exception ex)
            {
                StatusMessage = $"加载文件夹失败: {ex.Message}";
                DiagnosticLog.Write("folders", $"load folder panel failed: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            try
            {
                await EnsureAutoReceiveAsync();
            }
            catch (System.Exception ex)
            {
                StatusMessage = "启动自动收信失败：" + ex.Message;
            }

            switch (_listMode)
            {
                case ListMode.Search when _activeSearch != null:
                    await RunSearchAsync(_activeSearch, KeepLoadedSearchCount(), updateStatus);
                    break;
                case ListMode.SearchError:
                    break; // 保持输入错误提示与空列表，等待用户修改搜索内容
                default:
                    await LoadInboxAsync(updateStatus);
                    break;
            }
        }

        private Core.Storage.MailListScope _currentScope = Core.Storage.MailListScope.AllInboxes;

        private System.Collections.Generic.Dictionary<string, Core.Imap.RemoteMailboxRole> _mailboxRoles = new();

        /// <summary>文件夹的显示名（常用文件夹显示中文名，带上级目录）；用在不显示层级的地方。</summary>
        public string MailboxDisplayName(string accountId, string? mailbox)
        {
            _mailboxRoles.TryGetValue(accountId + "\n" + mailbox, out var role);
            return Core.Layout.MailboxNames.DisplayPath(mailbox, role);
        }

        /// <summary>从数据库重读文件夹目录与未读数；文件夹改名 / 删除后这里反映最新状态。</summary>
        private async Task LoadFolderPanelAsync()
        {
            var (mailboxes, unread) = await _databaseContext.GetFolderPanelDataAsync();
            _mailboxRoles = mailboxes.ToDictionary(m => m.AccountId + "\n" + m.Name, m => m.Role, System.StringComparer.Ordinal);
            FolderItems.Clear();

            var inboxUnread = unread.Where(x => x.Key.EndsWith("\nINBOX", System.StringComparison.OrdinalIgnoreCase)).Sum(x => x.Value);
            UnreadTotalChanged?.Invoke(this, inboxUnread);
            var allInbox = new FolderListItem
            {
                Key = "all-inbox",
                IsAllInbox = true,
                DisplayName = "全部收件箱",
                UnreadCount = inboxUnread,
                ItemPadding = new Microsoft.UI.Xaml.Thickness(4, 8, 4, 8),
            };
            FolderItems.Add(allInbox);

            foreach (var account in Accounts)
            {
                var rows = mailboxes.Where(m => m.AccountId == account.Id).ToList();
                if (rows.Count == 0) continue;
                FolderItems.Add(new FolderListItem
                {
                    Key = "account:" + account.Id,
                    IsHeader = true,
                    AccountId = account.Id,
                    DisplayName = account.Email,
                    ItemPadding = new Microsoft.UI.Xaml.Thickness(4, 14, 4, 4),
                });
                var position = 0;
                foreach (var row in Core.Layout.MailboxNames.BuildNavigation(rows.Select(m => (m.Name, m.Role))))
                {
                    var count = 0;
                    if (row.Name != null) unread.TryGetValue(account.Id + "\n" + row.Name, out count);
                    FolderItems.Add(new FolderListItem
                    {
                        Key = row.Name != null ? account.Id + "\n" + row.Name : $"group:{account.Id}:{position}",
                        IsGroup = row.Name == null,
                        AccountId = account.Id,
                        Mailbox = row.Name,
                        Role = row.Role,
                        DisplayName = row.DisplayName,
                        UnreadCount = count,
                        ItemPadding = new Microsoft.UI.Xaml.Thickness(16 + 16 * row.Depth, 6, 4, 6),
                    });
                    position++;
                }
            }

            var selected = FolderItems.FirstOrDefault(MatchesCurrentScope);
            if (selected == null && !_currentScope.IsAllInboxes)
            {
                // 服务器上删除或改名后旧范围已不存在：回到“全部收件箱”，不能继续显示已消失文件夹的旧缓存。
                _currentScope = Core.Storage.MailListScope.AllInboxes;
                selected = allInbox;
            }
            SelectedFolderItem = selected ?? allInbox;
        }

        private bool MatchesCurrentScope(FolderListItem item)
        {
            if (_currentScope.IsAllInboxes) return item.IsAllInbox;
            return item.IsFolder && !item.IsAllInbox
                && item.AccountId == _currentScope.AccountId
                && item.Mailbox == _currentScope.Mailbox;
        }

        /// <summary>点击左侧文件夹：清除搜索状态并显示该文件夹；点击“全部收件箱”恢复所有账号 INBOX。</summary>
        public async Task SelectFolderAsync(FolderListItem item)
        {
            if (item.IsHeader) return;
            var nextScope = item.IsAllInbox
                ? Core.Storage.MailListScope.AllInboxes
                : new Core.Storage.MailListScope(item.AccountId, item.Mailbox);
            if (_listMode == ListMode.Inbox
                && _currentScope.AccountId == nextScope.AccountId
                && _currentScope.Mailbox == nextScope.Mailbox)
                return;
            _currentScope = nextScope;
            SelectedFolderItem = item;
            _listLoads.Invalidate();
            _listMode = ListMode.Inbox;
            _activeSearch = null;
            _searchTotal = 0;
            _searchRunning = false;
            _searchMessage = string.Empty;
            RaiseSearchUiChanged();
            await LoadInboxAsync(updateStatus: true);
        }

        /// <summary>
        /// 加载默认首页（统一收件箱：所有账号的 INBOX 第一页，按真实时间倒序；滚动到底部继续分页）。
        /// 经过 <see cref="_listLoads"/>：若加载期间用户开始了搜索，这次（较旧的）结果被丢弃，不会覆盖搜索结果。
        /// </summary>
        private async Task LoadInboxAsync(bool updateStatus)
        {
            try
            {
                // 重新读取 Windows 系统时区：用户切换时区后，刷新列表即按新时区显示时间
                Core.Formatting.MailDateFormatter.RefreshSystemTimeZone();
                var result = await _listLoads.RunAsync(ct => Task.Run(() => _databaseContext.GetEmailPageAsync(Core.Storage.EmailStore.DefaultPageSize, 0, ct, _currentScope, _listFilter), ct));
                if (!result.IsCurrent || !_listLoads.IsCurrentVersion(result.Version) || _listMode != ListMode.Inbox)
                    return;

                var (items, total) = result.Value;
                _inboxTotal = total;
                ReplaceEmails(items, labelLocation: false);

                // 启动后第一次加载列表：为每个账号恢复 / 启动后台完整下载（已完成的 .eml 不会重复下载）。
                if (!_startupDownloadsScheduled)
                {
                    _startupDownloadsScheduled = true;
                    foreach (var accountId in Accounts.Select(a => a.Id).Distinct().ToList())
                        ScheduleFullDownload(accountId);
                }

                if (updateStatus)
                    StatusMessage = $"已加载 {_listItems.Count} 封邮件到列表";
                System.Diagnostics.Debug.WriteLine($"LoadInboxAsync: 加载了 {_listItems.Count} 封邮件");
            }
            catch (System.Exception ex)
            {
                StatusMessage = $"加载失败: {ex.Message}";
                System.Diagnostics.Debug.WriteLine($"LoadInboxAsync Error: {ex}");
            }
            finally
            {
                RaiseSearchUiChanged();
            }
        }

        /// <summary>用新结果替换底层列表（UI 线程）。Emails 是显示集合；会话折叠的成员只放在代表行的 ConversationChildren 中。</summary>
        private void ReplaceEmails(System.Collections.Generic.IReadOnlyList<EmailMessage> items, bool labelLocation)
        {
            _listItems.Clear();
            foreach (var email in items)
            {
                email.LocationLabel = labelLocation ? LocationLabelFor(email) : string.Empty;
                _listItems.Add(email);
            }
            ApplyConversationGrouping();
        }

        /// <summary>设置页关闭或开启会话归并后，立即按同一批本地邮件重新计算显示状态。</summary>
        public void SetConversationGroupingEnabled(bool enabled)
        {
            _conversationGroupingEnabled = enabled;
            ApplyConversationGrouping();
        }

        /// <summary>
        /// 用 Core.Conversations.ConversationThreader 的结果折叠列表视觉行。
        /// 被折叠的邮件仍保留在分页集合中，这样删除 / 撤销和搜索计数不需要另一套索引；代表行展开后能看到每一封成员邮件。
        /// </summary>
        private void ApplyConversationGrouping()
        {
            var items = _listItems.ToList();
            var expandedIds = items.Where(x => x.ConversationExpanded).Select(x => x.Id).ToHashSet(System.StringComparer.Ordinal);
            foreach (var email in items)
            {
                email.ConversationCount = 1;
                email.ConversationChildren = new System.Collections.Generic.List<EmailMessage>();
            }

            System.Collections.Generic.List<EmailMessage> display;
            if (!_conversationGroupingEnabled || items.Count == 0)
            {
                display = items;
            }
            else
            {
                var groups = Core.Conversations.ConversationThreader.Group(
                    items,
                    x => x.MessageId,
                    x => x.InReplyTo,
                    x => x.References,
                    x => x.Date);
                display = new System.Collections.Generic.List<EmailMessage>(groups.Count);
                foreach (var group in groups)
                {
                    var representative = group.Representative;
                    representative.ConversationCount = group.Count;
                    representative.ConversationChildren = group.Messages
                        .Where(x => !ReferenceEquals(x, representative))
                        .OrderByDescending(x => x.Date)
                        .ToList();
                    representative.ConversationExpanded = expandedIds.Contains(representative.Id);
                    display.Add(representative);
                }
            }

            if (!display.SequenceEqual(Emails))
            {
                Emails.Clear();
                foreach (var email in display) Emails.Add(email);
            }
            UpdateGroupHeaders();
        }

        /// <summary>每个日期分组的第一封邮件带上分组标题（今天 / 昨天 / …）；搜索结果不分组。</summary>
        private void UpdateGroupHeaders()
        {
            var previous = string.Empty;
            foreach (var email in Emails)
            {
                var group = _listMode == ListMode.Inbox
                    ? Core.Formatting.MailDateFormatter.System.FormatGroup(email.Date)
                    : string.Empty;
                email.GroupHeader = group == previous ? string.Empty : group;
                previous = group;
            }
        }

        private Core.Storage.MailListFilter _listFilter = Core.Storage.MailListFilter.All;

        /// <summary>列表顶部的筛选（全部 / 未读 / 星标 / 有附件）：在当前文件夹范围内重新读取第一页。</summary>
        public async Task SetListFilterAsync(Core.Storage.MailListFilter filter)
        {
            if (_listFilter == filter) return;
            _listFilter = filter;
            if (_listMode != ListMode.Inbox) return;
            _listLoads.Invalidate();
            await LoadInboxAsync(updateStatus: true);
        }

        /// <summary>没在搜索、当前文件夹（或筛选结果）里一封邮件都没有时的提示。</summary>
        public Microsoft.UI.Xaml.Visibility ListEmptyVisibility =>
            _listMode == ListMode.Inbox && Emails.Count == 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        public string ListEmptyText => _listFilter == Core.Storage.MailListFilter.All ? "这里还没有邮件" : "没有符合筛选条件的邮件";

        public Microsoft.UI.Xaml.Visibility ListFilterVisibility =>
            _listMode == ListMode.Inbox ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        /// <summary>“账号邮箱 · 文件夹”；账号已不存在时显示账号 ID。</summary>
        private string LocationLabelFor(EmailMessage email)
        {
            var account = Accounts.FirstOrDefault(a => a.Id == email.AccountId);
            var name = account != null && !string.IsNullOrEmpty(account.Email) ? account.Email : email.AccountId;
            return $"{name} · {MailboxDisplayName(email.AccountId, email.Mailbox)}";
        }

        /// <summary>同步出现失败（含部分失败）时触发，界面据此弹出详细说明。</summary>
        public event System.EventHandler<System.Collections.Generic.IReadOnlyList<AccountSyncReport>>? SyncFinishedWithProblems;

        /// <summary>最近一次同步的报告（每个账号一条）。</summary>
        public System.Collections.Generic.IReadOnlyList<AccountSyncReport> LastSyncReports { get; private set; } = System.Array.Empty<AccountSyncReport>();

        [RelayCommand]
        private async Task RefreshAsync()
        {
            StatusMessage = "正在同步...";
            try
            {
                var accounts = await _databaseContext.GetAccountsAsync();
                if (accounts.Count == 0)
                {
                    StatusMessage = "请先添加邮箱账号";
                    return;
                }

                // 并发同步所有账号；每个账号得到一份带阶段信息的报告
                var reports = await Task.WhenAll(accounts.Select(account => SyncAccountAsync(account)));
                await FinishSyncAsync(reports);
            }
            catch (System.Exception ex)
            {
                StatusMessage = $"同步失败: {ex.Message}";
                DiagnosticLog.Write("sync", $"RefreshAsync crashed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// 只同步一个账号（重新授权成功后由设置页调用），返回该账号的同步报告。
        /// </summary>
        public async Task<AccountSyncReport> SyncSingleAccountAsync(string accountId)
        {
            var account = (await _databaseContext.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId);
            if (account == null)
            {
                var missing = new AccountSyncReport(accountId, accountId)
                {
                    Fatal = new MailSyncException(SyncStage.ResolveProxy, "找不到该账号。"),
                };
                return missing;
            }

            StatusMessage = $"正在同步 {account.Email}...";
            var report = await SyncAccountAsync(account);
            await FinishSyncAsync(new[] { report }, raiseEvent: false);
            return report;
        }

        private async Task FinishSyncAsync(System.Collections.Generic.IReadOnlyList<AccountSyncReport> reports, bool raiseEvent = true)
        {
            LastSyncReports = reports;
            var summary = SyncSummary.Format(reports);

            // 先重载列表（不改写状态栏），再写同步结论，保证错误不会被“已加载 N 封”覆盖
            try
            {
                await LoadLocalEmailsAsync(updateStatus: false);
            }
            catch (System.Exception ex)
            {
                summary += $" [{SyncStageNames.Display(SyncStage.RefreshUi)}] 刷新列表失败：{ex.Message}";
            }

            StatusMessage = summary;
            DiagnosticLog.Write("sync", summary);

            if (raiseEvent && reports.Any(r => r.Status != AccountSyncStatus.Success))
                SyncFinishedWithProblems?.Invoke(this, reports);
        }

        // ---- 增量同步、后台完整下载与阅读优先下载（实现见 KeeprawMail.Core.Sync）----

        private readonly Core.Sync.AccountCriticalSection _accountCriticalSection = new();
        private Core.Sync.AccountSyncService? _syncService;
        private Core.Sync.RawMessageDownloader? _rawDownloader;
        private Core.Sync.FullDownloadService? _downloadService;
        private bool _searchIndexerStarted;
        private bool _startupDownloadsScheduled;
        private Core.Receiving.AutoReceiveService? _autoReceiveService;
        private readonly System.Threading.SemaphoreSlim _autoReceiveGate = new(1, 1);
        private readonly System.Collections.Generic.Dictionary<string, Core.Receiving.AutoReceiveAccountStatus> _autoReceiveStates = new();
        private readonly System.Threading.SynchronizationContext? _uiContext;
        private readonly System.Collections.Generic.Dictionary<string, Core.Sync.FullDownloadProgress> _downloadStates = new();

        /// <summary>同一个服务实例在整个应用内按账号串行化同步（不同账号仍并发）。</summary>
        private Core.Sync.AccountSyncService SyncService => _syncService ??= new Core.Sync.AccountSyncService(
            new Core.Sync.MailboxSyncEngine(
                _databaseContext.CreateEmailStore(),
                _databaseContext.CreateSyncStateStore(),
                Data.AppPaths.BodyCache,
                log: line => DiagnosticLog.Write("sync", line)),
            line => DiagnosticLog.Write("sync", line),
            _accountCriticalSection);

        private Core.Sync.RawMessageDownloader RawDownloader => _rawDownloader ??= new Core.Sync.RawMessageDownloader(
            _databaseContext.CreateEmailStore(),
            Data.AppPaths.RawMessages,
            OpenAccountSessionAsync,
            line => DiagnosticLog.Write("reader", line));

        private Core.Sync.FullDownloadService DownloadService
        {
            get
            {
                if (_downloadService != null) return _downloadService;
                var service = new Core.Sync.FullDownloadService(
                    _databaseContext.CreateEmailStore(),
                    Data.AppPaths.RawMessages,
                    RawDownloader,
                    OpenAccountSessionAsync,
                    log: line => DiagnosticLog.Write("download", line));
                service.ProgressChanged += OnFullDownloadProgress;
                _downloadService = service;
                return service;
            }
        }


        /// <summary>后台处理完整正文索引队列；失败写状态栏，不用 Debug.WriteLine 吞掉。</summary>
        private void StartSearchIndexer()
        {
            if (_searchIndexerStarted) return;
            _searchIndexerStarted = true;
            _ = Task.Run(async () =>
            {
                var lastError = string.Empty;
                while (true)
                {
                    try
                    {
                        var progress = await _databaseContext.CreateSearchIndexer().ProcessPendingAsync();
                        if (progress.Failed > 0)
                        {
                            var detail = progress.ErrorSummary.Length == 0 ? "" : $"（{progress.ErrorSummary}）";
                            var message = $"有 {progress.Failed} 封邮件暂时无法建立全文索引{detail}，搜索结果可能不全。";
                            if (!string.Equals(lastError, message, System.StringComparison.Ordinal))
                            {
                                lastError = message;
                                void Show(object? _) => StatusMessage = message;
                                if (_uiContext != null) _uiContext.Post(Show, null); else Show(null);
                            }
                        }
                        else
                        {
                            lastError = string.Empty;
                        }
                    }
                    catch (System.Exception ex)
                    {
                        var message = $"全文索引建立失败：{ex.Message}";
                        if (!string.Equals(lastError, message, System.StringComparison.Ordinal))
                        {
                            lastError = message;
                            DiagnosticLog.Write("search", $"indexer failed: {ex.GetType().Name}: {ex.Message}");
                            void Show(object? _) => StatusMessage = message;
                            if (_uiContext != null) _uiContext.Post(Show, null); else Show(null);
                        }
                    }
                    await Task.Delay(1000);
                }
            });
        }

        /// <summary>
        /// 按账号建立已认证会话（完整下载与打开邮件共用同一连接路径）：
        /// 按邮件所属账号连接（不是当前选中的账号），走该账号自己的代理与 TokenManager。
        /// </summary>
        private async System.Threading.Tasks.Task<Core.Imap.IImapMailSession> OpenAccountSessionAsync(string accountId, System.Threading.CancellationToken ct)
        {
            var account = (await _databaseContext.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId)
                ?? throw new MailSyncException(SyncStage.ResolveProxy, "找不到这封邮件所属的账号（可能已被删除）。");
            return await Services.ImapService.OpenSessionAsync(account, ct);
        }

        /// <summary>下载策略修改后重启动该账号的完整下载；已完成的 .eml 仍不会重复下载。</summary>
        public void RestartFullDownload(string accountId)
        {
            DownloadService.Cancel(accountId);
            _ = Task.Run(async () =>
            {
                await DownloadService.WaitForAccountAsync(accountId);
                ScheduleFullDownload(accountId);
            });
        }

        /// <summary>为账号启动或恢复后台完整下载；同一账号重复启动会被服务合并。</summary>
        private void ScheduleFullDownload(string accountId)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var policy = await _databaseContext.GetDownloadPolicyAsync(accountId);
                    DownloadService.Start(accountId, policy);
                }
                catch (System.Exception ex)
                {
                    void Show(object? _) => StatusMessage = $"启动完整下载失败：{ex.Message}";
                    if (_uiContext != null) _uiContext.Post(Show, null); else Show(null);
                }
            });
        }

        private void OnFullDownloadProgress(object? sender, Core.Sync.FullDownloadProgress progress)
        {
            void Apply(object? _)
            {
                if (progress.Active) _downloadStates[progress.AccountId] = progress;
                else _downloadStates.Remove(progress.AccountId);
                var active = _downloadStates.Values.ToList();
                if (active.Count == 0)
                {
                    DownloadProgressText = string.Empty;
                }
                else
                {
                    var done = active.Sum(x => x.Completed);
                    var total = active.Sum(x => x.Total);
                    var failed = active.Sum(x => x.Failed);
                    DownloadProgressText = $"完整下载 {done}/{total}" + (failed > 0 ? $"，失败 {failed} 封" : "") + (active.Any(x => x.Paused) ? "（已暂停）" : "");
                }
                IsDownloadPaused = DownloadService.AnyPaused;
                RaiseDownloadUiChanged();
                if (!progress.Active)
                {
                    if (progress.Failed > 0)
                        StatusMessage = progress.Message;
                    _ = LoadLocalEmailsAsync(updateStatus: false);
                }
            }
            if (_uiContext != null) _uiContext.Post(Apply, null);
            else Apply(null);
        }

        public Microsoft.UI.Xaml.Visibility DownloadProgressVisibility =>
            _downloadStates.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        private void RaiseDownloadUiChanged() => OnPropertyChanged(nameof(DownloadProgressVisibility));

        [RelayCommand]
        private void PauseFullDownload()
        {
            DownloadService.PauseAll();
            IsDownloadPaused = true;
        }

        [RelayCommand]
        private void ResumeFullDownload()
        {
            DownloadService.ResumeAll();
            IsDownloadPaused = false;
        }

        [RelayCommand]
        private void CancelFullDownload()
        {
            DownloadService.CancelAll();
            DownloadProgressText = "正在取消完整下载…";
        }

        /// <summary>状态栏同时显示每个账号的收信状态和 Windows 通知注册失败原因。</summary>
        private void UpdateAutoReceiveStatusText()
        {
            var parts = _autoReceiveStates.Values
                .OrderBy(x => x.Email, System.StringComparer.OrdinalIgnoreCase)
                .Select(x =>
                {
                    var state = x.State switch
                    {
                        Core.Receiving.AutoReceiveState.Online => "在线",
                        Core.Receiving.AutoReceiveState.Reconnecting => "重连中",
                        _ => "需要重新授权",
                    };
                    if (x.State == Core.Receiving.AutoReceiveState.Online || string.IsNullOrEmpty(x.Error)) return x.Email + "：" + state;
                    var detail = Core.Sync.DiagnosticLog.Redact(x.Error);
                    if (detail.Length > 120) detail = detail[..120] + "…";
                    return x.Email + "：" + state + "（" + detail + "）";
                }).ToList();
            if (!string.IsNullOrEmpty(App.NotificationRegistrationError)) parts.Insert(0, App.NotificationRegistrationError!);
            AutoReceiveStatusText = string.Join("；", parts);
        }

        /// <summary>启动 / 校对自动收信后台循环；账号删除后停止，新增账号自动开始。自动同步与手动同步共用同一个 SyncService。</summary>
        private async System.Threading.Tasks.Task EnsureAutoReceiveAsync()
        {
            await _autoReceiveGate.WaitAsync();
            try
            {
                await EnsureAutoReceiveCoreAsync();
            }
            finally
            {
                _autoReceiveGate.Release();
            }
        }

        /// <summary>调用者必须持有 _autoReceiveGate；否则并发列表刷新可能创建两个后台服务。</summary>
        private async System.Threading.Tasks.Task EnsureAutoReceiveCoreAsync()
        {
            UpdateAutoReceiveStatusText();
            if (Accounts.Count == 0)
            {
                if (_autoReceiveService != null)
                {
                    await _autoReceiveService.DisposeAsync();
                    _autoReceiveService = null;
                    _autoReceiveStates.Clear();
                    UpdateAutoReceiveStatusText();
                }
                return;
            }

            if (_autoReceiveService == null)
            {
                var pollMinutes = await App.SettingsService.GetAutoReceivePollMinutesAsync();
                var service = new Core.Receiving.AutoReceiveService(
                    OpenAutoReceiveIdleSessionAsync,
                    SyncAutoReceiveAccountAsync,
                    new Core.Receiving.AutoReceiveOptions { PollInterval = System.TimeSpan.FromMinutes(pollMinutes) });
                service.StateChanged += OnAutoReceiveStateChanged;
                service.NewMailDetected += OnAutoReceiveNewMail;
                _autoReceiveService = service;
            }

            var desired = Accounts.Select(a => new { a.Id, a.Email }).ToList();
            foreach (var account in desired) _autoReceiveService.StartAccount(account.Id, account.Email);
            foreach (var running in _autoReceiveService.RunningAccountIds)
                if (!desired.Any(a => a.Id == running)) await _autoReceiveService.StopAccountAsync(running);
        }

        private async System.Threading.Tasks.Task<Core.Receiving.IImapIdleSession> OpenAutoReceiveIdleSessionAsync(string accountId, System.Threading.CancellationToken ct)
        {
            var account = (await _databaseContext.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId)
                ?? throw new MailSyncException(SyncStage.ResolveProxy, "找不到该账号（可能已被删除）。");
            var session = await Services.ImapService.OpenSessionAsync(account, ct);
            if (session is Core.Receiving.IImapIdleSession idle) return idle;
            await session.DisposeAsync();
            throw new NotSupportedException("当前 IMAP 会话实现不支持自动收信等待。");
        }

        /// <summary>自动收信触发的普通增量同步。连接、文件夹选择与手动同步完全一致，因此游标仍只在账号临界区内推进。</summary>
        private async System.Threading.Tasks.Task<AccountSyncReport> SyncAutoReceiveAccountAsync(string accountId, System.Threading.CancellationToken ct)
        {
            var account = (await _databaseContext.GetAccountsAsync()).FirstOrDefault(a => a.Id == accountId)
                ?? throw new MailSyncException(SyncStage.ResolveProxy, "找不到该账号（可能已被删除）。");
            var report = await SyncService.SyncAsync(account.Id, account.Email,
                async token =>
                {
                    var includeAllMail = await App.SettingsService.GetIncludeGmailAllMailAsync(account.Id);
                    return await Services.ImapService.ConnectForSyncAsync(account, includeAllMail, token);
                }, null, ct);
            if (report.Status != AccountSyncStatus.Failed)
                ScheduleFullDownload(account.Id);
            if (report.EmailCount > 0 || report.FlagUpdates > 0 || report.RemovedLocal > 0)
            {
                void Refresh(object? _) => _ = LoadLocalEmailsAsync(updateStatus: false);
                if (_uiContext != null) _uiContext.Post(Refresh, null); else Refresh(null);
            }
            return report;
        }

        private void OnAutoReceiveStateChanged(object? sender, Core.Receiving.AutoReceiveAccountStatus status)
        {
            void Apply(object? _)
            {
                _autoReceiveStates[status.AccountId] = status;
                foreach (var stopped in _autoReceiveStates.Keys.Where(id => _autoReceiveService?.RunningAccountIds.Contains(id) != true).ToList())
                    _autoReceiveStates.Remove(stopped);
                UpdateAutoReceiveStatusText();
            }
            if (_uiContext != null) _uiContext.Post(Apply, null); else Apply(null);
        }

        /// <summary>新邮件通知：先把新邮件完整 .eml 拉到本机以生成摘要；下载失败仍通知发件人和主题，下载错误由状态栏 / 邮件正文页呈现。</summary>
        private void OnAutoReceiveNewMail(object? sender, Core.Receiving.AutoReceiveNewMailEventArgs args)
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    var enabled = await App.SettingsService.GetNotificationsEnabledAsync();
                    if (!enabled) return;
                    var store = _databaseContext.CreateEmailStore();
                    var rows = await store.GetByIdsAsync(args.MessageIds, System.Threading.CancellationToken.None);
                    foreach (var row in rows.Where(r => r.AccountId == args.AccountId && r.Mailbox.Equals("INBOX", System.StringComparison.OrdinalIgnoreCase)))
                    {
                        var snippet = row.Snippet;
                        if (row.BodyState != Core.Storage.MailDownloadState.Complete && row.ImapUid is uint uid)
                        {
                            var raw = await RawDownloader.EnsureAsync(
                                new Core.Sync.RawMessageRequest(row.Id, row.AccountId, row.Mailbox, uid),
                                System.Threading.CancellationToken.None);
                            if (raw.Success && !string.IsNullOrEmpty(raw.Snippet)) snippet = raw.Snippet;
                        }
                        var sender = string.IsNullOrWhiteSpace(row.SenderName) ? row.SenderAddress : row.SenderName;
                        Services.WindowsNotificationService.ShowNewMail(row.Id, sender, row.Subject, snippet);
                    }
                }
                catch (System.Exception ex)
                {
                    void Show(object? _) => StatusMessage = "新邮件通知失败：" + ex.Message;
                    if (_uiContext != null) _uiContext.Post(Show, null); else Show(null);
                }
            });
        }

        /// <summary>轮询间隔修改后重建自动收信后台循环。</summary>
        public async System.Threading.Tasks.Task RestartAutoReceiveAsync()
        {
            await _autoReceiveGate.WaitAsync();
            try
            {
                if (_autoReceiveService != null)
                {
                    await _autoReceiveService.DisposeAsync();
                    _autoReceiveService = null;
                    _autoReceiveStates.Clear();
                    AutoReceiveStatusText = string.Empty;
                }
                await EnsureAutoReceiveCoreAsync();
            }
            finally
            {
                _autoReceiveGate.Release();
            }
        }

        /// <summary>重新授权成功后恢复该账号的自动收信循环。</summary>
        public async System.Threading.Tasks.Task RestartAutoReceiveAccountAsync(string accountId, string email)
        {
            if (_autoReceiveService == null) return;
            await _autoReceiveService.RestartAccountAsync(accountId, email);
        }

        /// <summary>窗口真正退出时停止后台 IDLE 连接；最小化到托盘时不调用。</summary>
        public async System.Threading.Tasks.Task ShutdownAsync()
        {
            await Services.AppServices.Plugins.DisposeAsync();
            if (_autoReceiveService != null)
            {
                await _autoReceiveService.DisposeAsync();
                _autoReceiveService = null;
            }
        }

        /// <summary>
        /// 同步单个账号：连接 → 认证 → 列举文件夹 → 每个文件夹按 UIDVALIDITY + UID 游标增量同步元数据与 Flags。
        /// 普通同步不下载任何正文或附件。每一步失败都带上阶段；所有文件夹都失败时报告为失败，不会报“同步成功”。
        /// 同一账号同时只有一个同步在运行，重复触发会合并到正在进行的同步。
        /// </summary>
        private Task<AccountSyncReport> SyncAccountAsync(Models.AccountProfile account)
        {
            // Progress<T> 在 UI 线程上创建，回调回到 UI 线程更新状态栏
            var inboxListRefreshed = false;
            var progress = new System.Progress<MailboxSyncProgress>(p =>
            {
                StatusMessage = p.Phase switch
                {
                    MailboxSyncPhase.Baseline => $"正在同步 {account.Email} / {p.Mailbox}：首次同步邮件头 {p.Processed}/{p.Total}",
                    MailboxSyncPhase.NewMessages => $"正在同步 {account.Email} / {p.Mailbox}：新邮件 {p.Processed}/{p.Total}",
                    MailboxSyncPhase.Flags => $"正在同步 {account.Email} / {p.Mailbox}：检查已读 / 星标变化",
                    MailboxSyncPhase.Reconcile => $"正在同步 {account.Email} / {p.Mailbox}：核对服务器已删除的邮件",
                    _ => $"正在同步 {account.Email} / {p.Mailbox}...",
                };
                // 首次同步有很多文件夹时，INBOX 一完成就先刷新列表；其它文件夹继续在后台同步。
                if (!inboxListRefreshed && p.Phase == MailboxSyncPhase.Done && p.Mailbox.Equals("INBOX", System.StringComparison.OrdinalIgnoreCase))
                {
                    inboxListRefreshed = true;
                    _ = LoadLocalEmailsAsync(updateStatus: false);
                }
            });
            return SyncThenStartDownloadAsync(account, progress);
        }

        /// <summary>
        /// 元数据同步完成后启动该账号的后台完整下载：同步结果与耗时不等完整下载，下载失败也不会把成功的同步变成失败。
        /// </summary>
        private async Task<AccountSyncReport> SyncThenStartDownloadAsync(Models.AccountProfile account, System.IProgress<MailboxSyncProgress> progress)
        {
            var report = await SyncService.SyncAsync(account.Id, account.Email,
                async ct =>
                {
                    var includeAllMail = await App.SettingsService.GetIncludeGmailAllMailAsync(account.Id);
                    return await Services.ImapService.ConnectForSyncAsync(account, includeAllMail, ct);
                }, progress);
            if (report.Status != AccountSyncStatus.Failed)
                ScheduleFullDownload(account.Id);
            return report;
        }

        /// <summary>
        /// 打开邮件前确保完整 .eml 已落地：已有本地文件时直接使用（不联网）；否则按邮件所属账号立即优先下载这一封完整原始邮件。
        /// 同一封邮件与后台完整下载的并发请求只下载一次。
        /// </summary>
        public async Task<Core.Sync.RawMessageResult> EnsureBodyAvailableAsync(EmailMessage email, System.Threading.CancellationToken cancellationToken)
        {
            if (email.ImapUid is not uint uid)
                return Core.Sync.RawMessageResult.Fail("这封邮件没有可下载的 IMAP UID。");
            var result = await RawDownloader.EnsureAsync(
                new Core.Sync.RawMessageRequest(email.Id, email.AccountId, email.Mailbox, uid),
                cancellationToken);
            if (result.Success)
            {
                email.BodyLocalPath = result.BodyLocalPath;
                email.BodySize = result.Size;
                email.BodyState = Core.Storage.MailDownloadState.Complete;
                email.BodyError = string.Empty;
                if (!string.IsNullOrEmpty(result.Snippet) && (!result.FromCache || string.IsNullOrEmpty(email.Snippet)))
                    email.Snippet = result.Snippet;
                if (!result.FromCache)
                    email.PreviewState = string.IsNullOrEmpty(email.Snippet) ? Core.Storage.PreviewState.NoText : Core.Storage.PreviewState.Ready;
            }
            else
            {
                email.BodyState = Core.Storage.MailDownloadState.Failed;
                email.BodyError = result.Error ?? "完整下载失败";
                DiagnosticLog.Write("reader", $"[{SyncStageNames.Display(result.FailedStage ?? SyncStage.FetchBody)}] raw unavailable: {result.Error}");
            }
            return result;
        }

        /// <summary>首页滚动到底部时加载下一页；不按账号保留名额，按时间全局排序。</summary>
        public async Task LoadNextInboxPageAsync()
        {
            if (_listMode != ListMode.Inbox || _inboxLoadingMore || _listItems.Count >= _inboxTotal) return;
            _inboxLoadingMore = true;
            try
            {
                var offset = _listItems.Count;
                var result = await _listLoads.RunAsync(ct => Task.Run(() => _databaseContext.GetEmailPageAsync(Core.Storage.EmailStore.DefaultPageSize, offset, ct, _currentScope, _listFilter), ct));
                if (!result.IsCurrent || !_listLoads.IsCurrentVersion(result.Version) || _listMode != ListMode.Inbox)
                    return;
                var (items, total) = result.Value;
                _inboxTotal = total;
                var existing = new System.Collections.Generic.HashSet<string>(_listItems.Select(e => e.Id));
                foreach (var email in items)
                {
                    if (!existing.Add(email.Id)) continue;
                    email.LocationLabel = string.Empty;
                    _listItems.Add(email);
                }
                ApplyConversationGrouping();
            }
            catch (System.Exception ex)
            {
                StatusMessage = $"加载更多邮件失败：{ex.Message}";
                DiagnosticLog.Write("inbox", $"load more failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _inboxLoadingMore = false;
            }
        }

        // ---- 本地邮件搜索（实现见 KeeprawMail.Core.Search.MailSearchQuery / Core.Storage.EmailStore.SearchAsync）----
        //
        // 列表有三种状态：默认首页（统一收件箱）/ 搜索结果 / 搜索输入错误。搜索只读本地 SQLite，不连接邮件服务器、不下载正文或附件。
        // 收件箱加载、搜索、加载更多都经过同一个 LatestOnlyRunner：新请求开始时取消并作废旧请求，旧结果即使晚到也不会覆盖新结果。

        private enum ListMode { Inbox, Search, SearchError }

        private readonly Core.Search.LatestOnlyRunner _listLoads = new();
        private ListMode _listMode = ListMode.Inbox;
        private int _inboxTotal;
        private bool _inboxLoadingMore;
        private Core.Search.MailSearchQuery? _activeSearch;
        private int _searchTotal;
        private bool _searchRunning;
        private string _searchMessage = string.Empty;
        private bool _clearingSearch;

        /// <summary>每次加载的搜索结果数（“加载更多”每次追加同样数量）。</summary>
        public const int SearchPageSize = Core.Storage.EmailStore.DefaultSearchPageSize;

        /// <summary>当前是否显示搜索结果（含搜索输入错误提示）。</summary>
        public bool IsSearchActive => _listMode != ListMode.Inbox;

        /// <summary>列表上方的搜索结果说明：共几封、已显示几封、或输入错误 / 搜索失败的提示。</summary>
        public string SearchSummary => _searchMessage;

        public Microsoft.UI.Xaml.Visibility SearchBannerVisibility =>
            _listMode != ListMode.Inbox ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        /// <summary>搜索没有匹配结果（或输入无法搜索）时的空状态，避免旧结果造成误解。</summary>
        public Microsoft.UI.Xaml.Visibility SearchEmptyVisibility =>
            _listMode != ListMode.Inbox && !_searchRunning && Emails.Count == 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        public string SearchEmptyText => _listMode == ListMode.SearchError
            ? "无法搜索：请修改搜索内容后按 Enter。"
            : $"没有找到匹配的邮件。\n搜索范围：{(SearchOnlyCurrentFolder ? "当前文件夹中" : "全部已同步文件夹中")}已同步到本机的主题、发件人、收件人、抄送、完整正文和附件文件名。";

        public Microsoft.UI.Xaml.Visibility LoadMoreVisibility =>
            _listMode == ListMode.Search && !_searchRunning && _listItems.Count < _searchTotal ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        public Microsoft.UI.Xaml.Visibility SearchProgressVisibility =>
            _searchRunning ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        private void RaiseSearchUiChanged()
        {
            OnPropertyChanged(nameof(IsSearchActive));
            OnPropertyChanged(nameof(SearchSummary));
            OnPropertyChanged(nameof(SearchBannerVisibility));
            OnPropertyChanged(nameof(SearchEmptyVisibility));
            OnPropertyChanged(nameof(SearchEmptyText));
            OnPropertyChanged(nameof(LoadMoreVisibility));
            OnPropertyChanged(nameof(SearchProgressVisibility));
            OnPropertyChanged(nameof(ListEmptyVisibility));
            OnPropertyChanged(nameof(ListEmptyText));
            OnPropertyChanged(nameof(ListFilterVisibility));
        }

        partial void OnSearchOnlyCurrentFolderChanged(bool value)
        {
            RaiseSearchUiChanged();
            if (_listMode == ListMode.Search && _activeSearch != null)
                _ = RunSearchAsync(_activeSearch, KeepLoadedSearchCount(), updateStatus: true);
        }

        /// <summary>搜索框被清空（含点击搜索框的 × 按钮）时恢复统一收件箱；输入过程中不会自动搜索，按 Enter 才搜索。</summary>
        partial void OnSearchQueryChanged(string value)
        {
            if (string.IsNullOrWhiteSpace(value) && _listMode != ListMode.Inbox && !_clearingSearch)
                _ = ClearSearchAsync();
        }

        /// <summary>执行搜索（按 Enter / 点击搜索图标）。空白内容等同于清除搜索。</summary>
        [RelayCommand]
        private Task SearchAsync() => SubmitSearchAsync(SearchQuery);

        /// <summary>提交一次搜索：解析 → 本地 SQLite 查询第一页。</summary>
        public async Task SubmitSearchAsync(string? text)
        {
            if (!Core.Search.MailSearchQuery.TryParse(text, out var query, out var error))
            {
                if (error == null)
                {
                    await ClearSearchAsync();
                    return;
                }
                // 无法搜索的输入：显示友好提示并清空列表（不保留旧结果，不显示 SQLite 原始错误）
                ShowSearchError(error);
                return;
            }

            _listMode = ListMode.Search;
            _activeSearch = query;
            await RunSearchAsync(query!, SearchPageSize, updateStatus: true);
        }

        /// <summary>同步 / 账号变化后重新执行当前搜索时保留已加载的数量（不超过单次上限）。</summary>
        private int KeepLoadedSearchCount() =>
            System.Math.Clamp(System.Math.Max(SearchPageSize, _listItems.Count), 1, Core.Storage.EmailStore.MaxSearchPageSize);

        private Core.Storage.MailListScope? SearchScope => SearchOnlyCurrentFolder ? _currentScope : null;

        private async Task RunSearchAsync(Core.Search.MailSearchQuery query, int limit, bool updateStatus)
        {
            long requestVersion = 0;
            _searchRunning = true;
            RaiseSearchUiChanged();
            if (updateStatus) StatusMessage = $"正在本地搜索“{query.RawText}”…";
            try
            {
                var pending = _listLoads.RunAsync(ct => Task.Run(() => _databaseContext.SearchEmailsAsync(query, limit, 0, ct, SearchScope), ct));
                requestVersion = _listLoads.Version;
                var result = await pending;
                if (!result.IsCurrent || !_listLoads.IsCurrentVersion(result.Version) || !ReferenceEquals(_activeSearch, query) || _listMode != ListMode.Search)
                    return; // 已被更新的搜索 / 清除搜索取代

                var (items, total, indexing) = result.Value;
                ReplaceEmails(items, labelLocation: true);
                _searchTotal = total;
                _searchRunning = false;
                _searchMessage = DescribeSearch(query, _listItems.Count, total, indexing);
                if (updateStatus) StatusMessage = total == 0 ? $"没有找到与“{query.RawText}”匹配的邮件" : $"本地搜索完成：共 {total} 封";
            }
            catch (System.Exception ex)
            {
                if (!ReferenceEquals(_activeSearch, query)) return;
                FailSearch(ex);
            }
            finally
            {
                if (_listLoads.IsCurrentVersion(requestVersion) && ReferenceEquals(_activeSearch, query)) _searchRunning = false;
                RaiseSearchUiChanged();
            }
        }

        /// <summary>加载更多搜索结果（追加下一页；按 Id 去重，同步插入新邮件导致的偏移不会产生重复行）。</summary>
        [RelayCommand]
        private async Task LoadMoreSearchResultsAsync()
        {
            if (_listMode != ListMode.Search || _activeSearch == null || _searchRunning) return;
            var query = _activeSearch;
            var offset = _listItems.Count;
            long requestVersion = 0;
            _searchRunning = true;
            RaiseSearchUiChanged();
            try
            {
                var pending = _listLoads.RunAsync(ct => Task.Run(() => _databaseContext.SearchEmailsAsync(query, SearchPageSize, offset, ct, SearchScope), ct));
                requestVersion = _listLoads.Version;
                var result = await pending;
                if (!result.IsCurrent || !_listLoads.IsCurrentVersion(result.Version) || !ReferenceEquals(_activeSearch, query) || _listMode != ListMode.Search)
                    return;
                var (items, total, indexing) = result.Value;
                var existing = new System.Collections.Generic.HashSet<string>(_listItems.Select(e => e.Id));
                foreach (var email in items)
                {
                    if (!existing.Add(email.Id)) continue;
                    email.LocationLabel = LocationLabelFor(email);
                    _listItems.Add(email);
                }
                ApplyConversationGrouping();
                _searchTotal = total;
                _searchRunning = false;
                _searchMessage = DescribeSearch(query, _listItems.Count, total, indexing);
                StatusMessage = $"已显示 {_listItems.Count} / {total} 封";
            }
            catch (System.Exception ex)
            {
                if (!ReferenceEquals(_activeSearch, query)) return;
                FailSearch(ex);
            }
            finally
            {
                if (_listLoads.IsCurrentVersion(requestVersion) && ReferenceEquals(_activeSearch, query)) _searchRunning = false;
                RaiseSearchUiChanged();
            }
        }

        /// <summary>清除搜索，回到当前文件夹的普通邮件列表。正在进行的搜索被作废。</summary>
        [RelayCommand]
        public async Task ClearSearchAsync()
        {
            _listLoads.Invalidate();
            _listMode = ListMode.Inbox;
            _activeSearch = null;
            _searchTotal = 0;
            _searchRunning = false;
            _searchMessage = string.Empty;
            if (!string.IsNullOrEmpty(SearchQuery))
            {
                _clearingSearch = true;
                try { SearchQuery = string.Empty; }
                finally { _clearingSearch = false; }
            }
            RaiseSearchUiChanged();
            await LoadInboxAsync(updateStatus: true);
        }

        private void ShowSearchError(string message)
        {
            _listLoads.Invalidate();
            _listMode = ListMode.SearchError;
            _activeSearch = null;
            _searchTotal = 0;
            _searchRunning = false;
            _searchMessage = message;
            _listItems.Clear();
            Emails.Clear();
            StatusMessage = message;
            RaiseSearchUiChanged();
        }

        /// <summary>搜索失败：如实提示并清空列表（不显示假成功，也不保留上一次的结果）。</summary>
        private void FailSearch(System.Exception ex)
        {
            var message = ex is Core.Search.MailSearchException mse ? mse.Message : "搜索失败：读取本地邮件数据库时出错，请稍后重试。";
            DiagnosticLog.Write("search", $"search failed: {ex.GetType().Name}: {ex.Message}");
            ShowSearchError(message);
        }

        private string DescribeSearch(Core.Search.MailSearchQuery query, int shown, int total, bool indexing)
        {
            var text = total == 0 ? $"“{query.RawText}”：没有匹配的邮件"
                : shown < total ? $"“{query.RawText}”：共 {total} 封，已显示最新的 {shown} 封"
                : $"“{query.RawText}”：共 {total} 封";
            if (SearchOnlyCurrentFolder) text += "；范围：当前文件夹";
            return indexing ? text + "；索引建立中，结果可能不全" : text;
        }

        // ---- 邮件操作（服务器成功后本地事务落库；实现见 KeeprawMail.Core.Operations.MailOperationService）----

        private Core.Operations.MailOperationService? _mailOperationService;

        private Core.Operations.MailOperationService MailOperations => _mailOperationService ??= new Core.Operations.MailOperationService(
            _databaseContext.CreateEmailStore(),
            Data.AppPaths.RawMessages,
            OpenAccountSessionAsync,
            _accountCriticalSection);

        /// <summary>操作失败时弹出逐封原因；状态栏只显示摘要。</summary>
        public event System.EventHandler<System.Collections.Generic.IReadOnlyList<string>>? MailOperationFailed;

        /// <summary>邮件因为删除 / 归档 / 移动而从当前 ID 消失；界面用它关闭已打开的旧标签页。</summary>
        public event System.EventHandler<System.Collections.Generic.IReadOnlyList<string>>? MailEntriesRemoved;

        public Task DeleteMessagesAsync(System.Collections.Generic.IReadOnlyList<EmailMessage> selected) =>
            RunMailOperationAsync(selected, "删除", targets => MailOperations.DeleteAsync(targets), removesFromList: true, applySuccess: null, serverOnly: true);

        public Task ArchiveMessagesAsync(System.Collections.Generic.IReadOnlyList<EmailMessage> selected) =>
            RunMailOperationAsync(selected, "归档", targets => MailOperations.ArchiveAsync(targets,
                accountId => Accounts.FirstOrDefault(a => a.Id == accountId)?.Provider == EmailProvider.Gmail), removesFromList: true, applySuccess: null, serverOnly: true);

        public Task MoveMessagesAsync(System.Collections.Generic.IReadOnlyList<EmailMessage> selected, string destinationMailbox) =>
            RunMailOperationAsync(selected, "移动", targets => MailOperations.MoveAsync(targets, destinationMailbox), removesFromList: true, applySuccess: null, serverOnly: true);

        public Task SetMessagesReadAsync(System.Collections.Generic.IReadOnlyList<EmailMessage> selected, bool read) =>
            RunMailOperationAsync(selected, read ? "标记已读" : "标记未读", targets => MailOperations.SetReadAsync(targets, read), removesFromList: false, email => email.IsRead = read);

        public Task SetMessagesStarredAsync(System.Collections.Generic.IReadOnlyList<EmailMessage> selected, bool starred) =>
            RunMailOperationAsync(selected, starred ? "加星标" : "去星标", targets => MailOperations.SetStarredAsync(targets, starred), removesFromList: false, email => email.IsStarred = starred);

        public async Task<System.Collections.Generic.IReadOnlyList<Core.Imap.RemoteMailboxInfo>> GetMailboxesAsync(string accountId)
        {
            return await MailOperations.ListMailboxesAsync(accountId);
        }

        /// <summary>
        /// 执行一批邮件操作。删除 / 归档 / 移动先从列表乐观移除；任何失败邮件按原位置放回，
        /// 成功邮件保持移除并通过数据库刷新得到服务器返回的新 UID / 新文件夹。标记类不先改 UI，服务器与本地都成功后才改。
        /// </summary>
        private async Task RunMailOperationAsync(
            System.Collections.Generic.IReadOnlyList<EmailMessage> selected,
            string actionName,
            System.Func<System.Collections.Generic.List<Core.Operations.MailOperationTarget>, Task<Core.Operations.MailOperationResult>> execute,
            bool removesFromList,
            System.Action<EmailMessage>? applySuccess,
            bool serverOnly = false)
        {
            var selection = selected.DistinctBy(e => e.Id).ToList();
            if (selection.Count == 0)
            {
                StatusMessage = $"请先选择要{actionName}的邮件";
                return;
            }

            var executable = new System.Collections.Generic.List<(EmailMessage Email, int Index, Core.Operations.MailOperationTarget Target)>();
            var failureLines = new System.Collections.Generic.List<string>();
            foreach (var email in selection)
            {
                if (serverOnly && email.IsLocal)
                    failureLines.Add($"《{email.Subject}》：本地导入邮件只在本地，不能执行服务器删除 / 移动。");
                else if (email.ImapUid is uint uid)
                    executable.Add((email, Emails.IndexOf(email), new Core.Operations.MailOperationTarget(email.AccountId, email.Id, email.Mailbox, uid, email.IsLocal)));
                else
                    failureLines.Add($"《{email.Subject}》：没有 IMAP UID，不能执行服务器操作。");
            }
            if (executable.Count == 0)
            {
                MailOperationFailed?.Invoke(this, failureLines);
                StatusMessage = $"{actionName}失败：所选邮件没有可操作的 IMAP UID";
                return;
            }

            if (removesFromList)
            {
                foreach (var item in executable) Emails.Remove(item.Email);
                UpdateGroupHeaders();
            }

            Core.Operations.MailOperationResult result;
            try
            {
                StatusMessage = $"正在{actionName} {executable.Count} 封邮件…";
                result = await execute(executable.Select(x => x.Target).ToList());
            }
            catch (System.Exception ex)
            {
                if (removesFromList) RestoreRemovedEmails(executable, executable.Select(x => x.Email.Id).ToHashSet());
                var lines = executable.Select(x => $"《{x.Email.Subject}》：{ex.GetType().Name}: {ex.Message}").ToList();
                lines.AddRange(failureLines);
                MailOperationFailed?.Invoke(this, lines);
                StatusMessage = $"{actionName}失败：{ex.Message}";
                return;
            }

            var failedIds = result.Failures.Select(f => f.Target.EmailId).ToHashSet(System.StringComparer.Ordinal);
            foreach (var failure in result.Failures)
            {
                var email = executable.FirstOrDefault(x => x.Email.Id == failure.Target.EmailId).Email;
                failureLines.Add($"《{email?.Subject ?? failure.Target.EmailId}》：{failure.Error}");
            }

            if (removesFromList)
            {
                var succeeded = result.SucceededIds.ToHashSet(System.StringComparer.Ordinal);
                _listItems.RemoveAll(x => succeeded.Contains(x.Id));
                RestoreRemovedEmails(executable, failedIds);
            }
            else if (applySuccess != null)
            {
                var succeeded = result.SucceededIds.ToHashSet(System.StringComparer.Ordinal);
                foreach (var item in executable.Where(x => succeeded.Contains(x.Email.Id))) applySuccess(item.Email);
            }

            var successCount = result.SucceededIds.Count;
            if (successCount > 0 && removesFromList)
            {
                MailEntriesRemoved?.Invoke(this, result.SucceededIds);
                await LoadLocalEmailsAsync(updateStatus: false);
            }
            else if (successCount > 0)
            {
                await LoadFolderPanelAsync(); // 已读 / 未读立即反映到文件夹未读数
            }

            if (failureLines.Count > 0)
            {
                MailOperationFailed?.Invoke(this, failureLines);
                StatusMessage = successCount > 0
                    ? $"{actionName}部分成功：{successCount} 封成功，{failureLines.Count} 封失败"
                    : $"{actionName}失败：{result.Failures.FirstOrDefault()?.Error ?? failureLines[0]}";
            }
            else
            {
                StatusMessage = $"{actionName}完成：{successCount} 封邮件";
            }
        }

        private void RestoreRemovedEmails(
            System.Collections.Generic.List<(EmailMessage Email, int Index, Core.Operations.MailOperationTarget Target)> executable,
            System.Collections.Generic.HashSet<string> idsToRestore)
        {
            foreach (var item in executable.Where(x => idsToRestore.Contains(x.Email.Id)).OrderBy(x => x.Index))
            {
                if (!Emails.Contains(item.Email))
                    Emails.Insert(System.Math.Clamp(item.Index, 0, Emails.Count), item.Email);
            }
            ApplyConversationGrouping();
        }

        /// <summary>打开邮件时标记已读：先改服务器，成功后核心服务同事务改本地；失败时邮件保持未读并显示原因。</summary>
        public async Task MarkAsReadAsync(EmailMessage email)
        {
            if (email == null || email.IsRead) return;
            await SetMessagesReadAsync(new System.Collections.Generic.List<EmailMessage> { email }, read: true);
        }

        // ---- 本地发件箱队列（实现见 KeeprawMail.Core.Sending.OutboxService）----

        private Core.Sending.OutboxService? _outboxService;
        private readonly System.Threading.SemaphoreSlim _outboxProcessLock = new(1, 1);

        private Core.Sending.OutboxService OutboxService => _outboxService ??= new Core.Sending.OutboxService(
            new Core.Sending.OutboxStore(_databaseContext.ConnectionString), Data.AppPaths.Root);

        private async System.Threading.Tasks.Task InitializeOutboxAsync()
        {
            try
            {
                await OutboxService.RecoverInterruptedAsync();
                await RefreshOutboxStatusAsync();
                _ = ProcessOutboxAsync();
            }
            catch (System.Exception ex)
            {
                StatusMessage = $"恢复发件箱失败：{ex.Message}";
                DiagnosticLog.Write("outbox", $"recover failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>写信点击发送后先完整入队；只有入队成功后界面才关闭标签页。后台随后按账号串行发送。</summary>
        public async System.Threading.Tasks.Task<Core.Sending.OutboxItem> EnqueueOutgoingAsync(AccountProfile account, MimeKit.MimeMessage message, System.Threading.CancellationToken ct = default)
        {
            var item = await OutboxService.EnqueueAsync(account.Id, message, ct);
            await RefreshOutboxStatusAsync();
            _ = ProcessOutboxAsync();
            return item;
        }

        public System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<Core.Sending.OutboxItem>> GetOutboxItemsAsync() =>
            OutboxService.ListAsync(null, System.Threading.CancellationToken.None);

        public async System.Threading.Tasks.Task RetryFailedOutboxAsync()
        {
            var failed = (await OutboxService.ListAsync()).Where(x => x.State == Core.Sending.OutboxState.Failed).ToList();
            foreach (var item in failed) await OutboxService.RetryAsync(item.Id);
            await RefreshOutboxStatusAsync();
            _ = ProcessOutboxAsync();
        }

        /// <summary>用户对“不知道是否已发出”的邮件做决定：重新发送，或确认已发出（只补已发送副本，不再发信）。</summary>
        public async System.Threading.Tasks.Task ResolveUnconfirmedOutboxAsync(string id, bool resend)
        {
            if (resend) await OutboxService.RetryAsync(id);
            else await OutboxService.ConfirmSentAsync(id);
            await RefreshOutboxStatusAsync();
            _ = ProcessOutboxAsync();
        }

        /// <summary>处理全部账号队列。SMTP 成功后立即持久化 SmtpDone，随后 APPEND 失败时重试不会重发。</summary>
        public async System.Threading.Tasks.Task ProcessOutboxAsync()
        {
            if (!await _outboxProcessLock.WaitAsync(0)) return;
            try
            {
                var queued = await OutboxService.ListAsync();
                foreach (var group in queued.GroupBy(x => x.AccountId))
                {
                    var account = (await _databaseContext.GetAccountsAsync()).FirstOrDefault(a => a.Id == group.Key);
                    if (account == null) continue;
                    await _accountCriticalSection.RunAsync(account.Id, async ct =>
                    {
                        return await OutboxService.ProcessAsync(account.Id,
                            _ => System.Threading.Tasks.Task.FromResult<Core.Sending.IMimeMailSender>(new SmtpMailSender(account)),
                            async cct => await OpenAccountSessionAsync(account.Id, cct),
                            account.Provider == EmailProvider.Gmail,
                            ct);
                    });
                }
            }
            catch (System.Exception ex)
            {
                StatusMessage = $"处理发件箱失败：{ex.Message}";
                DiagnosticLog.Write("outbox", $"process failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _outboxProcessLock.Release();
                await RefreshOutboxStatusAsync();
            }
        }

        private async System.Threading.Tasks.Task RefreshOutboxStatusAsync()
        {
            OutboxStatusText = Core.Sending.OutboxService.DescribeStatus(await OutboxService.ListAsync());
        }

        private sealed class SmtpMailSender(AccountProfile account) : Core.Sending.IMimeMailSender
        {
            public async System.Threading.Tasks.Task SendAsync(MimeKit.MimeMessage message, System.Threading.CancellationToken ct)
            {
                using var smtp = new Services.SmtpService();
                await smtp.SendEmailAsync(account, message, ct);
            }
        }

        /// <summary>
        /// 清理重复数据
        /// </summary>
        [RelayCommand]
        private async Task CleanupDuplicatesAsync()
        {
            StatusMessage = "正在清理重复数据...";
            try
            {
                await _databaseContext.CleanupDuplicateAccountsAsync();
                await _databaseContext.CleanupDuplicateEmailsAsync();
                await LoadLocalEmailsAsync();
                StatusMessage = "重复数据清理完成";
            }
            catch (System.Exception ex)
            {
                StatusMessage = $"清理失败: {ex.Message}";
            }
        }
    }
}
