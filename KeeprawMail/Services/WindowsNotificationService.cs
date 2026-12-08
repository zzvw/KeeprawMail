using System.Security;
using Microsoft.Windows.AppNotifications;

namespace KeeprawMail.Services;

/// <summary>
/// Windows App SDK 应用通知。通知内容只放发件人、主题、摘要和本地邮件 Id；不写诊断日志。
/// 点击通知时通过 OpenEmailRequested 把本地邮件 Id 交回主窗口。
/// </summary>
public static class WindowsNotificationService
{
    private static bool _registered;
    private static readonly object Gate = new();

    public static event EventHandler<string>? OpenEmailRequested;

    /// <summary>注册通知激活回调。返回 null 表示成功；否则是让用户能看到的原因。</summary>
    public static string? Initialize()
    {
        lock (Gate)
        {
            if (_registered) return null;
            try
            {
                var manager = AppNotificationManager.Default;
                manager.NotificationInvoked += OnNotificationInvoked;
                manager.Register();
                _registered = true;
                return null;
            }
            catch (Exception ex)
            {
                return "Windows 通知注册失败：" + ex.Message;
            }
        }
    }

    public static bool ShowNewMail(string emailId, string sender, string subject, string snippet)
    {
        if (!_registered) return false;
        var launch = "keeprawmail:open-email?id=" + Uri.EscapeDataString(emailId);
        var xml =
            "<toast launch=\"" + Escape(launch) + "\">" +
            "<visual><binding template=\"ToastGeneric\">" +
            "<text>" + Escape(sender) + "</text>" +
            "<text>" + Escape(subject) + "</text>" +
            "<text>" + Escape(snippet) + "</text>" +
            "</binding></visual></toast>";
        var notification = new AppNotification(xml)
        {
            Tag = emailId,
            Group = "new-mail",
            ExpiresOnReboot = false,
        };
        AppNotificationManager.Default.Show(notification);
        return true;
    }

    private static void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        var argument = args.Argument ?? string.Empty;
        const string prefix = "keeprawmail:open-email?id=";
        if (!argument.StartsWith(prefix, StringComparison.Ordinal)) return;
        var id = Uri.UnescapeDataString(argument[prefix.Length..]);
        if (id.Length > 0) OpenEmailRequested?.Invoke(null, id);
    }

    private static string Escape(string value) => SecurityElement.Escape(value) ?? string.Empty;
}
