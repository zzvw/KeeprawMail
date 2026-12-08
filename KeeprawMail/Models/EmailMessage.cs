using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Windows.UI.Text;
using System;

namespace KeeprawMail.Models
{
    /// <summary>
    /// 邮件消息模型
    /// 对应数据库中的 Emails 表
    /// </summary>
    public partial class EmailMessage : ObservableObject
    {
        /// <summary>
        /// 唯一标识符
        /// </summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>
        /// 邮件主题
        /// </summary>
        public string Subject { get; set; } = string.Empty;

        /// <summary>
        /// 发件人显示名称
        /// </summary>
        public string SenderName { get; set; } = string.Empty;

        /// <summary>
        /// 发件人邮箱地址
        /// </summary>
        public string SenderAddress { get; set; } = string.Empty;

        /// <summary>收件人姓名与邮箱（搜索索引用）。</summary>
        public string Recipients { get; set; } = string.Empty;

        /// <summary>抄送姓名与邮箱（搜索索引用）。</summary>
        public string Cc { get; set; } = string.Empty;

        /// <summary>
        /// 发送日期
        /// </summary>
        public DateTimeOffset Date { get; set; }

        /// <summary>
        /// 列表中的短时间（替代 Converter）：按 Windows 当前系统时区显示（今天 HH:mm / 昨天 / 星期 / MM-dd / yyyy-MM-dd，按本地日期判断）。
        /// <see cref="Date"/> 保留原始绝对时间与偏移，只在显示时换算，见 <see cref="KeeprawMail.Core.Formatting.MailDateFormatter"/>。
        /// </summary>
        public string DisplayDate => KeeprawMail.Core.Formatting.MailDateFormatter.System.FormatListDate(Date);

        /// <summary>
        /// 完整本地时间（列表 ToolTip、阅读器头部）：yyyy-MM-dd HH:mm:ss，Windows 当前系统时区。
        /// </summary>
        public string FullDateTooltip => KeeprawMail.Core.Formatting.MailDateFormatter.System.FormatFull(Date);

        private string _snippet = string.Empty;
        /// <summary>
        /// 邮件摘要（纯文本；由后台预览任务的有界部分下载或打开正文时生成，支持通知）。绝不包含 HTML。
        /// </summary>
        public string Snippet
        {
            get => _snippet;
            set
            {
                if (SetProperty(ref _snippet, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(SnippetDisplay));
                    OnPropertyChanged(nameof(SnippetOpacity));
                }
            }
        }

        private KeeprawMail.Core.Storage.PreviewState _previewState = KeeprawMail.Core.Storage.PreviewState.Pending;
        /// <summary>
        /// 列表摘要预览状态（Pending / Ready / NoText / Failed / Unavailable），与数据库 Emails.PreviewState 一致。
        /// </summary>
        public KeeprawMail.Core.Storage.PreviewState PreviewState
        {
            get => _previewState;
            set
            {
                if (SetProperty(ref _previewState, value))
                {
                    OnPropertyChanged(nameof(SnippetDisplay));
                    OnPropertyChanged(nameof(SnippetOpacity));
                }
            }
        }

        /// <summary>
        /// 列表中显示的摘要（纯文本 TextBlock，最多 3 行）：有摘要时显示摘要；否则按预览状态显示轻量提示。
        /// 提示文本只用于显示，不写入数据库，也不进入全文索引。
        /// </summary>
        public string SnippetDisplay
        {
            get
            {
                if (!string.IsNullOrEmpty(SearchContext)) return SearchContext;
                if (!string.IsNullOrEmpty(_snippet)) return _snippet;
                return _previewState switch
                {
                    KeeprawMail.Core.Storage.PreviewState.NoText => "无文本预览",
                    KeeprawMail.Core.Storage.PreviewState.Failed => "预览暂不可用",
                    // 旧版有界预览没有得到可用摘要：如实提示打开查看（打开后由完整正文生成摘要）
                    KeeprawMail.Core.Storage.PreviewState.Unavailable => "打开邮件查看内容",
                    _ => "正在加载预览…",
                };
            }
        }

        /// <summary>提示文本（非摘要）以较淡的样式显示。</summary>
        public double SnippetOpacity => string.IsNullOrEmpty(_snippet) ? 0.6 : 1.0;

        /// <summary>
        /// 本地原始 .eml 路径（为空表示尚未完整下载，打开邮件时优先下载这一封）。
        /// </summary>
        public string BodyLocalPath { get; set; } = string.Empty;

        /// <summary>服务器声明或本地实际的原始邮件字节数。</summary>
        public long BodySize { get; set; }

        /// <summary>原始 .eml 下载状态。</summary>
        public KeeprawMail.Core.Storage.MailDownloadState BodyState { get; set; } = KeeprawMail.Core.Storage.MailDownloadState.Pending;

        /// <summary>最近一次完整下载失败原因（不含邮件内容）。</summary>
        public string BodyError { get; set; } = string.Empty;

        /// <summary>搜索命中处的上下文（只在搜索结果中设置，不写数据库）。</summary>
        public string SearchContext { get; set; } = string.Empty;

        /// <summary>搜索上下文里的高亮范围（UTF-16 字符偏移）。</summary>
        public System.Collections.Generic.IReadOnlyList<KeeprawMail.Core.Search.SearchHighlight> SearchHighlights { get; set; } = System.Array.Empty<KeeprawMail.Core.Search.SearchHighlight>();

        /// <summary>本地完整 .eml 含可保存附件时显示回形针。</summary>
        public bool HasAttachment { get; set; }

        /// <summary>RFC 5322 Message-ID，不含尖括号。</summary>
        public string MessageId { get; set; } = string.Empty;

        /// <summary>In-Reply-To 中的第一个 Message-ID。</summary>
        public string InReplyTo { get; set; } = string.Empty;

        /// <summary>References 中的 Message-ID，空格分隔。</summary>
        public string References { get; set; } = string.Empty;

        /// <summary>
        /// IMAP UID（为 null 时从 Id 解析）
        /// </summary>
        public uint? ImapUid { get; set; }

        /// <summary>从 .eml / mbox 导入的本地邮件；没有服务器 UID，已读和星标只保存本地。</summary>
        public bool IsLocal { get; set; }

        private bool _isRead;
        /// <summary>
        /// 是否已读 (支持通知)
        /// </summary>
        public bool IsRead
        {
            get => _isRead;
            set
            {
                if (SetProperty(ref _isRead, value))
                {
                    // 通知相关计算属性更新
                    OnPropertyChanged(nameof(UnreadIndicatorVisibility));
                    OnPropertyChanged(nameof(SubjectFontWeight));
                }
            }
        }

        private bool _isStarred;
        /// <summary>
        /// 是否星标 (Flagged)
        /// </summary>
        public bool IsStarred
        {
            get => _isStarred;
            set
            {
                if (SetProperty(ref _isStarred, value))
                {
                    OnPropertyChanged(nameof(StarGlyph));
                    OnPropertyChanged(nameof(StarForeground));
                }
            }
        }

        public string StarGlyph => IsStarred ? "\uE735" : "\uE734"; // Solid Star : Outline Star
        public Microsoft.UI.Xaml.Media.Brush StarForeground => IsStarred 
            ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gold) 
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray);

        /// <summary>
        /// 未读指示器可见性 (替代 Converter)
        /// </summary>
        public Visibility UnreadIndicatorVisibility => IsRead ? Visibility.Collapsed : Visibility.Visible;

        private bool _conversationExpanded;
        /// <summary>用户是否展开这一行里的会话成员。</summary>
        public bool ConversationExpanded
        {
            get => _conversationExpanded;
            set
            {
                if (SetProperty(ref _conversationExpanded, value))
                {
                    OnPropertyChanged(nameof(ConversationExpansionVisibility));
                    OnPropertyChanged(nameof(ConversationToggleGlyph));
                }
            }
        }

        private int _conversationCount = 1;
        /// <summary>同一会话在当前列表中的邮件数；1 表示不显示会话控件。</summary>
        public int ConversationCount
        {
            get => _conversationCount;
            set
            {
                if (SetProperty(ref _conversationCount, value))
                {
                    OnPropertyChanged(nameof(ConversationToggleVisibility));
                    OnPropertyChanged(nameof(ConversationToggleText));
                }
            }
        }

        private System.Collections.Generic.IReadOnlyList<EmailMessage> _conversationChildren = new System.Collections.Generic.List<EmailMessage>();
        /// <summary>会话中除当前代表邮件外的其它邮件，展开时显示。</summary>
        public System.Collections.Generic.IReadOnlyList<EmailMessage> ConversationChildren
        {
            get => _conversationChildren;
            set => SetProperty(ref _conversationChildren, value);
        }

        public Visibility AttachmentVisibility => HasAttachment ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ConversationToggleVisibility => ConversationCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ConversationExpansionVisibility => ConversationExpanded && ConversationCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        public string ConversationToggleGlyph => ConversationExpanded ? "" : "";
        public string ConversationToggleText => ConversationExpanded ? "收起会话" : $"{ConversationCount} 封邮件的会话";

        /// <summary>
        /// 主题字体粗细 (替代 Converter)
        /// </summary>
        public FontWeight SubjectFontWeight => IsRead ? FontWeights.Normal : FontWeights.SemiBold;

        /// <summary>
        /// 所属邮箱文件夹
        /// </summary>
        public string Mailbox { get; set; } = "Inbox";

        /// <summary>
        /// 所属账号 ID
        /// </summary>
        public string AccountId { get; set; } = string.Empty;

        private string _locationLabel = string.Empty;
        /// <summary>
        /// 搜索结果中显示的“账号 · 文件夹”（例如 me@qq.com · 已发送），让用户分辨跨账号 / 跨文件夹的结果。
        /// 默认首页（统一收件箱）不显示（为空）。只用于显示，不写入数据库。
        /// </summary>
        public string LocationLabel
        {
            get => _locationLabel;
            set
            {
                if (SetProperty(ref _locationLabel, value ?? string.Empty))
                    OnPropertyChanged(nameof(LocationVisibility));
            }
        }

        private string _groupHeader = string.Empty;
        /// <summary>日期分组标题（今天 / 昨天 / …）：只有每组的第一封邮件有值。只用于显示。</summary>
        public string GroupHeader
        {
            get => _groupHeader;
            set
            {
                if (SetProperty(ref _groupHeader, value ?? string.Empty))
                    OnPropertyChanged(nameof(GroupHeaderVisibility));
            }
        }

        public Visibility GroupHeaderVisibility => string.IsNullOrEmpty(_groupHeader) ? Visibility.Collapsed : Visibility.Visible;

        public string AvatarInitial => KeeprawMail.Core.Layout.SenderAvatar.Initial(SenderName, SenderAddress);

        private static readonly Windows.UI.Color[] AvatarColors =
        {
            Windows.UI.Color.FromArgb(255, 0x00, 0x78, 0xD4),
            Windows.UI.Color.FromArgb(255, 0x10, 0x7C, 0x10),
            Windows.UI.Color.FromArgb(255, 0xC2, 0x39, 0xB3),
            Windows.UI.Color.FromArgb(255, 0xCA, 0x50, 0x10),
            Windows.UI.Color.FromArgb(255, 0x03, 0x83, 0x87),
            Windows.UI.Color.FromArgb(255, 0x87, 0x64, 0xB8),
            Windows.UI.Color.FromArgb(255, 0xC5, 0x0F, 0x1F),
            Windows.UI.Color.FromArgb(255, 0x5C, 0x6B, 0x7A),
        };

        public Microsoft.UI.Xaml.Media.Brush AvatarBackground => new Microsoft.UI.Xaml.Media.SolidColorBrush(
            AvatarColors[KeeprawMail.Core.Layout.SenderAvatar.ColorIndex(SenderName, SenderAddress)]);

        public Visibility LocationVisibility => string.IsNullOrEmpty(_locationLabel) ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>文件夹的显示名：INBOX（不区分大小写）显示为“收件箱”，其它文件夹显示服务器上的原始名称。</summary>
        public static string MailboxDisplayName(string? mailbox) =>
            string.Equals(mailbox, "INBOX", StringComparison.OrdinalIgnoreCase) ? "收件箱" : (mailbox ?? string.Empty);
    }
}
