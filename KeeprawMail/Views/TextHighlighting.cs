using KeeprawMail.Core.Search;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using System.Collections.Generic;

namespace KeeprawMail.Views
{
    /// <summary>把 Core 计算出的搜索命中范围接到 TextBlock.TextHighlighters 上；界面只负责显示，不重新计算搜索。</summary>
    public static class TextHighlighting
    {
        public static readonly DependencyProperty RangesProperty = DependencyProperty.RegisterAttached(
            "Ranges",
            typeof(IReadOnlyList<SearchHighlight>),
            typeof(TextHighlighting),
            new PropertyMetadata(null, OnRangesChanged));

        public static void SetRanges(TextBlock element, IReadOnlyList<SearchHighlight>? value) => element.SetValue(RangesProperty, value);
        public static IReadOnlyList<SearchHighlight>? GetRanges(TextBlock element) => (IReadOnlyList<SearchHighlight>?)element.GetValue(RangesProperty);

        private static void OnRangesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBlock textBlock) return;
            textBlock.TextHighlighters.Clear();
            if (e.NewValue is not IReadOnlyList<SearchHighlight> ranges || ranges.Count == 0) return;

            var highlighter = new TextHighlighter();
            foreach (var range in ranges)
            {
                if (range.Length <= 0 || range.Start < 0 || range.Start >= textBlock.Text.Length) continue;
                var length = System.Math.Min(range.Length, textBlock.Text.Length - range.Start);
                highlighter.Ranges.Add(new TextRange(range.Start, length));
            }
            if (highlighter.Ranges.Count > 0) textBlock.TextHighlighters.Add(highlighter);
        }
    }
}
