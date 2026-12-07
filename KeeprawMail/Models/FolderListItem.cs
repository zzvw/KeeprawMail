using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Windows.UI.Text;

namespace KeeprawMail.Models
{
    /// <summary>左侧文件夹面板的一行：全部收件箱、账号标题或一个文件夹。</summary>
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
        public bool IsFolder => !IsHeader;
        public string UnreadText => UnreadCount > 0 ? UnreadCount.ToString() : string.Empty;
        public Visibility UnreadVisibility => UnreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public FontWeight TextFontWeight => IsHeader ? FontWeights.SemiBold : FontWeights.Normal;
    }
}
