using System.Collections.Generic;

namespace KeeprawMail.Views
{
    /// <summary>
    /// 自己画窗口最上面那一条（没有单独标题栏）的页面。
    /// 那一条默认整条用来拖动窗口；页面在这里报出其中要点的矩形（按钮、搜索框、标签），坐标相对整个窗口。
    /// </summary>
    public interface ITitleBarContent
    {
        IEnumerable<Windows.Foundation.Rect> TitleBarClickableRects();
    }
}
