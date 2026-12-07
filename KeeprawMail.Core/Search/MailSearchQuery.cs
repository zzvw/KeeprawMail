using System.Globalization;
using System.Text;

namespace KeeprawMail.Core.Search;

/// <summary>搜索词作用的字段（白名单；字段名绝不来自用户输入）。</summary>
public enum MailSearchField
{
    /// <summary>主题、发件人、收件人、抄送、完整正文、附件文件名。</summary>
    All = 0,
    /// <summary>subject:，只搜主题。</summary>
    Subject = 1,
    /// <summary>from:，发件人姓名与发件人邮箱。</summary>
    From = 2,
    /// <summary>to:，收件人姓名与邮箱。</summary>
    To = 3,
    /// <summary>cc:，抄送姓名与邮箱。</summary>
    Cc = 4,
    /// <summary>filename:，附件文件名。</summary>
    Filename = 5,
}

/// <summary>不是文本词的搜索条件。</summary>
public enum MailSearchFilterKind
{
    HasAttachment = 0,
    Before = 1,
    After = 2,
    InMailbox = 3,
}

public sealed record MailSearchTerm(MailSearchField Field, string Text, bool IsPhrase);
public sealed record MailSearchFilter(MailSearchFilterKind Kind, string Value);

/// <summary>
/// 本地搜索语法：普通词 AND；引号短语按顺序匹配；subject:/from:/to:/cc:/filename: 限定字段；
/// has:attachment、before:yyyy-mm-dd、after:yyyy-mm-dd、in:文件夹 是结构化条件。
/// 用户输入里的 AND、OR、NOT、*、^、括号都只是普通文字，没有 OR / NOT / 括号运算符。
///
/// 中文、日文假名、谚文等连续 CJK 文字在索引和查询两端都切成重叠两字词并按短语匹配
/// （“电子发票”→“电子 子发 发票”）；单个 CJK 字用前缀匹配。这样不使用 LIKE 扫描完整正文，
/// 也不需要加载原生分词扩展。
///
/// 所有输入都只作为参数绑定：FTS5 表达式由本类按固定格式生成（每个词都是双引号字符串，内部的双引号成对转义），列名来自白名单。
/// </summary>
public sealed class MailSearchQuery
{
    /// <summary>输入最大长度（字符）。超过时提示用户缩短，不截断（截断会悄悄改变搜索含义）。</summary>
    public const int MaxInputLength = 256;

    /// <summary>最多搜索词数量。</summary>
    public const int MaxTerms = 16;

    private static readonly Dictionary<string, MailSearchField> FieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["subject"] = MailSearchField.Subject,
        ["from"] = MailSearchField.From,
        ["to"] = MailSearchField.To,
        ["cc"] = MailSearchField.Cc,
        ["filename"] = MailSearchField.Filename,
    };

    public string RawText { get; }
    public IReadOnlyList<MailSearchTerm> Terms { get; }
    public IReadOnlyList<MailSearchFilter> Filters { get; }

    private MailSearchQuery(string raw, IReadOnlyList<MailSearchTerm> terms, IReadOnlyList<MailSearchFilter> filters)
    {
        RawText = raw;
        Terms = terms;
        Filters = filters;
    }

    public IEnumerable<MailSearchTerm> FtsTerms => Terms;

    /// <summary>兼容旧调用方；v7 后所有文本词都走 FTS，不再有 LIKE 子串词。</summary>
    public IEnumerable<MailSearchTerm> SubstringTerms => Enumerable.Empty<MailSearchTerm>();

    /// <summary>解析用户输入。空白输入返回 false 且 <paramref name="error"/> 为 null（调用方据此回到收件箱）。</summary>
    public static bool TryParse(string? input, out MailSearchQuery? query, out string? error)
    {
        query = null;
        error = null;
        // 控制字符（含 NUL）一律视为空格：FTS5 按 C 字符串解析表达式，NUL 会截断字符串
        var raw = new string((input ?? "").Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).Trim();
        if (raw.Length == 0) return false;
        if (raw.Length > MaxInputLength)
        {
            error = $"搜索内容太长（{raw.Length} 个字符），请缩短到 {MaxInputLength} 个字符以内。";
            return false;
        }

        var terms = new List<MailSearchTerm>();
        var filters = new List<MailSearchFilter>();
        var i = 0;
        while (i < raw.Length)
        {
            if (char.IsWhiteSpace(raw[i])) { i++; continue; }

            var field = MailSearchField.All;
            var colon = FindFieldColon(raw, i);
            var fieldName = colon > i ? raw[i..colon] : "";
            if (colon > i && colon + 1 < raw.Length && !char.IsWhiteSpace(raw[colon + 1]))
            {
                if (FieldNames.TryGetValue(fieldName, out var f))
                {
                    field = f;
                    i = colon + 1;
                }
                else if (fieldName.Equals("has", StringComparison.OrdinalIgnoreCase))
                {
                    i = colon + 1;
                    var value = ReadBareToken(raw, ref i);
                    if (!value.Equals("attachment", StringComparison.OrdinalIgnoreCase))
                    {
                        error = "has: 目前只支持 has:attachment。";
                        return false;
                    }
                    filters.Add(new MailSearchFilter(MailSearchFilterKind.HasAttachment, "attachment"));
                    continue;
                }
                else if (fieldName.Equals("before", StringComparison.OrdinalIgnoreCase) || fieldName.Equals("after", StringComparison.OrdinalIgnoreCase))
                {
                    var kind = fieldName.Equals("before", StringComparison.OrdinalIgnoreCase) ? MailSearchFilterKind.Before : MailSearchFilterKind.After;
                    i = colon + 1;
                    var value = ReadBareToken(raw, ref i);
                    if (!DateOnly.TryParseExact(value, new[] { "yyyy-MM-dd", "yyyy/MM/dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    {
                        error = $"{fieldName}: 日期格式应为 yyyy-MM-dd，例如 {fieldName}:2026-01-31。";
                        return false;
                    }
                    filters.Add(new MailSearchFilter(kind, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                    continue;
                }
                else if (fieldName.Equals("in", StringComparison.OrdinalIgnoreCase))
                {
                    i = colon + 1;
                    var value = ReadValue(raw, ref i).text;
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error = "in: 后面请写文件夹名。";
                        return false;
                    }
                    filters.Add(new MailSearchFilter(MailSearchFilterKind.InMailbox, NormalizeSpaces(value)));
                    continue;
                }
            }

            var (text, phrase) = ReadValue(raw, ref i);
            text = NormalizeSpaces(text);
            if (!HasSearchableChar(text)) continue; // 只有标点 / 符号的词无法匹配任何内容，忽略
            terms.Add(new MailSearchTerm(field, text, phrase));
            if (terms.Count > MaxTerms)
            {
                error = $"搜索词太多，请不超过 {MaxTerms} 个。";
                return false;
            }
        }

        if (terms.Count == 0 && filters.Count == 0)
        {
            error = "请输入至少一个文字、字母或数字再搜索。";
            return false;
        }
        query = new MailSearchQuery(raw, terms, filters);
        return true;
    }

    private static string ReadBareToken(string raw, ref int i)
    {
        var start = i;
        while (i < raw.Length && !char.IsWhiteSpace(raw[i]) && raw[i] != '"') i++;
        return raw[start..i];
    }

    private static (string text, bool phrase) ReadValue(string raw, ref int i)
    {
        string text;
        bool phrase;
        if (raw[i] == '"')
        {
            var end = raw.IndexOf('"', i + 1);
            // 缺少结束引号：把剩余部分当作短语（宽容处理，不报错）
            text = end < 0 ? raw[(i + 1)..] : raw[(i + 1)..end];
            i = end < 0 ? raw.Length : end + 1;
            phrase = true;
        }
        else
        {
            var start = i;
            while (i < raw.Length && !char.IsWhiteSpace(raw[i]) && raw[i] != '"') i++;
            text = raw[start..i];
            phrase = false;
        }
        return (text, phrase);
    }

    /// <summary>token 内第一个冒号的位置（遇到空白或引号前）；没有返回 -1。</summary>
    private static int FindFieldColon(string s, int start)
    {
        for (var j = start; j < s.Length; j++)
        {
            var ch = s[j];
            if (ch == ':') return j;
            if (char.IsWhiteSpace(ch) || ch == '"') return -1;
        }
        return -1;
    }

    private static string NormalizeSpaces(string s)
    {
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!space) sb.Append(' ');
                space = true;
            }
            else
            {
                sb.Append(ch);
                space = false;
            }
        }
        return sb.ToString();
    }

    private static bool HasSearchableChar(string s)
    {
        foreach (var rune in s.EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) return true;
        return false;
    }

    /// <summary>
    /// 生成 FTS5 MATCH 表达式（作为参数绑定，不拼进 SQL）。没有文本词时返回 null。
    /// 每个词都是 FTS5 字符串（双引号包裹、内部双引号写成两个），因此 AND / OR / NOT / NEAR / * / ^ / : / 括号都不会被当作运算符。
    /// CJK 先按 <see cref="SearchTextNormalizer"/> 切词；英文普通词保留原来的前缀匹配。
    /// </summary>
    public string? BuildFtsMatchExpression()
    {
        var parts = new List<string>();
        foreach (var t in Terms) parts.Add(BuildFtsTermExpression(t));
        return parts.Count == 0 ? null : string.Join(" AND ", parts);
    }

    internal static string BuildFtsTermExpression(MailSearchTerm term)
    {
        var normalized = SearchTextNormalizer.ToQueryText(term.Text);
        var literal = "\"" + normalized.Replace("\"", "\"\"") + "\"";
        var lastToken = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        var endsWithSingleCjkToken = lastToken != null && ContainsCjk(lastToken) && IsSingleRune(lastToken);
        var prefix = !term.IsPhrase && (!ContainsCjk(term.Text) || endsWithSingleCjkToken);
        if (prefix) literal += "*";
        return term.Field switch
        {
            MailSearchField.Subject => "SubjectIndex : " + literal,
            MailSearchField.From => "{SenderIndex} : " + literal,
            MailSearchField.To => "RecipientIndex : " + literal,
            MailSearchField.Cc => "CcIndex : " + literal,
            MailSearchField.Filename => "AttachmentIndex : " + literal,
            _ => literal,
        };
    }

    /// <summary>LIKE 模式（保留给旧索引兼容测试与界面之外的短文本兜底）：转义 \ % _，前后加 %。</summary>
    public static string ToLikePattern(string text)
    {
        var sb = new StringBuilder(text.Length + 4);
        sb.Append('%');
        foreach (var ch in text)
        {
            if (ch is '\\' or '%' or '_') sb.Append('\\');
            sb.Append(ch);
        }
        sb.Append('%');
        return sb.ToString();
    }

    private static bool IsSingleRune(string text)
    {
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            count++;
            if (count > 1) return false;
        }
        return count == 1;
    }

    /// <summary>是否含中日韩（无空格分词）文字：CJK 统一汉字及扩展、兼容汉字、假名、谚文。</summary>
    public static bool ContainsCjk(string s) => s.EnumerateRunes().Any(IsCjk);

    public static bool IsCjk(Rune rune)
    {
        var cp = rune.Value;
        return cp is >= 0x3040 and <= 0x30FF        // 平假名、片假名
            or >= 0x3400 and <= 0x4DBF              // 扩展 A
            or >= 0x4E00 and <= 0x9FFF              // 基本汉字
            or >= 0xAC00 and <= 0xD7AF              // 谚文音节
            or >= 0xF900 and <= 0xFAFF              // 兼容汉字
            or >= 0x20000 and <= 0x3134F;           // 扩展 B–G
    }

    public override string ToString() => string.Join(" ", Terms.Select(t =>
        (t.Field == MailSearchField.All ? "" : t.Field.ToString().ToLower(CultureInfo.InvariantCulture) + ":") + (t.IsPhrase ? "\"" + t.Text + "\"" : t.Text)));
}

/// <summary>搜索失败时给用户看的异常（消息不含 SQLite 原始错误）。</summary>
public sealed class MailSearchException : Exception
{
    public MailSearchException(string message, Exception? inner = null) : base(message, inner) { }
}
