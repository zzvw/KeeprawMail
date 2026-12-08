using System.Globalization;

namespace KeeprawMail.Core.Layout;

/// <summary>主界面三栏（导航栏、邮件列表、阅读区）的宽度和折叠状态；保存在设置表里，下次启动恢复。</summary>
public sealed record PaneLayout(double NavWidth, double ListWidth, bool NavCollapsed, bool ListCollapsed)
{
    public const double NavMinWidth = 180;
    public const double NavMaxWidth = 420;
    public const double ListMinWidth = 260;
    public const double ListMaxWidth = 760;

    /// <summary>导航栏折叠后只剩一列图标按钮的宽度。</summary>
    public const double NavCompactWidth = 48;

    public static PaneLayout Default { get; } = new(264, 392, false, false);

    /// <summary>界面上导航栏那一列实际该用的宽度。</summary>
    public double EffectiveNavWidth => NavCollapsed ? NavCompactWidth : NavWidth;

    /// <summary>界面上邮件列表那一列实际该用的宽度；折叠时为 0，阅读区占满。</summary>
    public double EffectiveListWidth => ListCollapsed ? 0 : ListWidth;

    public PaneLayout DragNav(double delta) =>
        NavCollapsed ? this : this with { NavWidth = Math.Clamp(NavWidth + delta, NavMinWidth, NavMaxWidth) };

    public PaneLayout DragList(double delta) =>
        ListCollapsed ? this : this with { ListWidth = Math.Clamp(ListWidth + delta, ListMinWidth, ListMaxWidth) };

    public string Serialize() => string.Join(';',
        NavWidth.ToString("0.#", CultureInfo.InvariantCulture),
        ListWidth.ToString("0.#", CultureInfo.InvariantCulture),
        NavCollapsed ? "1" : "0",
        ListCollapsed ? "1" : "0");

    /// <summary>读取保存的布局；没有保存过或内容无法识别时用默认布局，超出范围的宽度收回到范围内。</summary>
    public static PaneLayout Parse(string? text)
    {
        var parts = text?.Split(';');
        if (parts is not { Length: 4 }
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var nav)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var list)
            || !double.IsFinite(nav) || !double.IsFinite(list)
            || parts[2] is not ("0" or "1") || parts[3] is not ("0" or "1"))
            return Default;
        return new PaneLayout(
            Math.Clamp(nav, NavMinWidth, NavMaxWidth),
            Math.Clamp(list, ListMinWidth, ListMaxWidth),
            parts[2] == "1",
            parts[3] == "1");
    }
}
