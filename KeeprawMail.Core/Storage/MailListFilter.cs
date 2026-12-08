namespace KeeprawMail.Core.Storage;

/// <summary>邮件列表顶部的筛选：在当前文件夹范围内再按状态收窄。</summary>
public enum MailListFilter
{
    All,
    Unread,
    Starred,
    HasAttachment,
}
