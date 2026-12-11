using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Windows.UI.Text;

namespace KeeprawMail.Models
{
    /// <summary>左侧文件夹面板的一行：全部收件箱、账号标题、一个文件夹，或只用来分组的上级目录。</summary>
    public sealed class FolderListItem
    {
        public string Key { get; init; } = string.Empty;
        public bool IsHeader { get; init; }
        public bool IsAllInbox { get; init; }
        public string AccountId { get; init; } = string.Empty;
        public string? Mailbox { get; init; }
        public string DisplayName { get; init; } = string.Empty;
        public int UnreadCount { get; init; }
        public Thickness ItemPadding { get; init; }
        /// <summary>服务器上不能打开的上级目录（如 QQ 邮箱的“其他文件夹”）：只显示，不能选中。</summary>
        public bool IsGroup { get; init; }
        public bool IsFolder => !IsHeader && !IsGroup;
        public Core.Imap.RemoteMailboxRole Role { get; init; }
        public string Glyph => IsAllInbox ? Core.Layout.MailboxIcon.Inbox : Core.Layout.MailboxIcon.GlyphFor(Role);
        public Visibility GlyphVisibility => IsHeader ? Visibility.Collapsed : Visibility.Visible;
        public string UnreadText => UnreadCount > 0 ? UnreadCount.ToString() : string.Empty;
        public Visibility UnreadVisibility => UnreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public FontWeight TextFontWeight => IsHeader ? FontWeights.SemiBold : FontWeights.Normal;
        public double TextFontSize => IsHeader ? 12 : 13;
        public double TextOpacity => IsHeader || IsGroup ? 0.65 : 1;
    }
}
