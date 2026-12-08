using Microsoft.Win32;

namespace KeeprawMail.Services;

/// <summary>开机自启只写当前用户 Run 键；不写系统目录，也不需要管理员权限。</summary>
public static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "KeeprawMail";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(ValueName) is string value && value.Length > 0;
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (!enabled)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) throw new InvalidOperationException("无法确定当前程序路径，不能写入开机自启。");
        key.SetValue(ValueName, "\"" + exe + "\"");
    }
}
