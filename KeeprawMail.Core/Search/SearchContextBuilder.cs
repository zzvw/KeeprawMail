using System.Text;

namespace KeeprawMail.Core.Search;

public sealed record SearchResultContext(string Text, IReadOnlyList<SearchHighlight> Highlights);

/// <summary>从原始可搜索文本生成搜索结果里的命中上下文与高亮范围。只在本地已有索引文档上运行，不访问网络。</summary>
public static class SearchContextBuilder
{
    private const int Radius = 70;

    public static SearchResultContext Build(
        MailSearchQuery query,
        string subject,
        string sender,
        string recipients,
        string cc,
        string body,
        string attachmentNames)
    {
        var fields = new (MailSearchField Field, string Text)[]
        {
            (MailSearchField.Subject, subject),
            (MailSearchField.From, sender),
            (MailSearchField.To, recipients),
            (MailSearchField.Cc, cc),
            (MailSearchField.All, body),
            (MailSearchField.Filename, attachmentNames),
        };
        string source = body;
        var position = -1;
        var length = 0;
        foreach (var term in query.Terms)
        {
            foreach (var (field, text) in fields)
            {
                if (!FieldMatches(term.Field, field) || string.IsNullOrEmpty(text)) continue;
                var found = FindMatch(text, term.Text, out var len);
                if (found < 0) continue;
                source = text;
                position = found;
                length = len;
                break;
            }
            if (position >= 0) break;
        }

        string context;
        if (position >= 0)
        {
            var start = Math.Max(0, position - Radius);
            var end = Math.Min(source.Length, position + Math.Max(length, 1) + Radius);
            context = source[start..end];
            if (start > 0) context = "…" + context;
            if (end < source.Length) context += "…";
        }
        else
        {
            context = body.Length > Radius * 2 ? body[..(Radius * 2)] + "…" : body;
            if (context.Length == 0) context = subject;
        }

        var highlights = new List<SearchHighlight>();
        foreach (var term in query.Terms)
        {
            var at = 0;
            while (highlights.Count < 32 && at < context.Length)
            {
                var found = FindMatch(context, term.Text, out var len, at);
                if (found < 0) break;
                if (len > 0) highlights.Add(new SearchHighlight(found, len));
                at = found + Math.Max(1, len);
            }
        }
        var merged = new List<SearchHighlight>();
        foreach (var h in highlights.OrderBy(h => h.Start))
        {
            if (merged.Count > 0 && h.Start <= merged[^1].Start + merged[^1].Length)
            {
                var last = merged[^1];
                var end = Math.Max(last.Start + last.Length, h.Start + h.Length);
                merged[^1] = last with { Length = end - last.Start };
            }
            else
            {
                merged.Add(h);
            }
        }
        return new SearchResultContext(context, merged);
    }

    private static bool FieldMatches(MailSearchField wanted, MailSearchField candidate) =>
        wanted == MailSearchField.All || wanted == candidate;

    /// <summary>
    /// 查找命中。先按 ordinal ignore-case 精确找；找不到时对 CJK 查询忽略标点与空白再找
    /// （索引端的“你好，世界”与“你好！世界”视为同一连续中文段）。返回 UTF-16 起点与长度。
    /// </summary>
    public static int FindMatch(string text, string needle, out int length, int startAt = 0)
    {
        length = 0;
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(needle) || startAt >= text.Length) return -1;
        var exact = text.IndexOf(needle, startAt, StringComparison.OrdinalIgnoreCase);
        if (exact >= 0)
        {
            length = needle.Length;
            return exact;
        }
        if (!MailSearchQuery.ContainsCjk(needle)) return -1;

        var wanted = Canonical(needle);
        if (wanted.Length == 0) return -1;
        for (var start = startAt; start < text.Length; start++)
        {
            if (!IsSearchChar(text[start])) continue;
            var ti = start;
            var ni = 0;
            while (ni < wanted.Length)
            {
                while (ti < text.Length && !IsSearchChar(text[ti])) ti++;
                if (ti >= text.Length || char.ToLowerInvariant(text[ti]) != wanted[ni]) break;
                ti++;
                ni++;
            }
            if (ni == wanted.Length)
            {
                length = ti - start;
                return start;
            }
        }
        return -1;
    }

    private static string Canonical(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
            if (IsSearchChar(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    private static bool IsSearchChar(char ch) => char.IsLetterOrDigit(ch) || char.IsSurrogate(ch);
}
