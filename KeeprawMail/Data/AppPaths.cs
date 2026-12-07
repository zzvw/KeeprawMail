using KeeprawMail.Core.Storage;
using System;
using System.IO;

namespace KeeprawMail.Data
{
    /// <summary>应用数据目录。默认在 %LOCALAPPDATA%\KeeprawMail；便携模式在程序目录 Data；也可由 data-directory.txt 指向自定义目录。</summary>
    public static class AppPaths
    {
        public static DataLocation Location { get; } = DataDirectoryResolver.Resolve(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

        public static string Root { get; } = Location.Root;

        /// <summary>原始邮件目录：按账号 / 文件夹保存完整标准 .eml。删除账号时只清理这里面的文件。</summary>
        public static AppFileCache BodyCache { get; } = new(Path.Combine(Root, "Emails"));

        /// <summary><see cref="BodyCache"/> 的原始邮件路径与遍历接口。</summary>
        public static RawMailStore RawMessages { get; } = new(BodyCache);

        /// <summary>阅读器页面缓存目录（打开邮件时生成的 HTML 页面，启动时清空）。</summary>
        public static AppFileCache ReaderCache { get; } = new(Path.Combine(Root, "ReaderCache"));

        public static string DiagnosticLogPath { get; } = Path.Combine(Root, "logs", "diagnostics.log");
    }
}
