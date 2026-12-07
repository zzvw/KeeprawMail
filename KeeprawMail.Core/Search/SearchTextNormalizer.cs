using System.Text;

namespace KeeprawMail.Core.Search;

/// <summary>
/// 全文索引文本规范化。连续中日韩文字在写入索引前切成重叠两字词；
/// 每个连续段的最后一个字额外作为单字 token 写入，保证单字查询无论命中在词首还是词尾都能找到。
/// 中文标点不切断这个连续段（“你好，世界”与“你好世界”使用同一种索引形式）；空白和英文 / 数字会切断。
/// 英文、数字、邮箱地址仍交给 FTS5 unicode61 按原规则分词。
/// </summary>
public static class SearchTextNormalizer
{
    /// <summary>生成写入索引的文本（含每段末尾的单字 token）。</summary>
    public static string ToIndexText(string? text) => Normalize(text, includeFinalUnigram: true);

    /// <summary>生成查询用的文本（两字词只需要重叠 bigram；单字保留单字，由查询层加前缀匹配）。</summary>
    public static string ToQueryText(string? text) => Normalize(text, includeFinalUnigram: false);

    private static string Normalize(string? text, bool includeFinalUnigram)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var output = new StringBuilder(text.Length * 2);
        var run = new List<Rune>();
        var finalUnigrams = new List<Rune>();
        foreach (var rune in text.EnumerateRunes())
        {
            if (MailSearchQuery.IsCjk(rune))
            {
                run.Add(rune);
                continue;
            }

            if (Rune.IsLetterOrDigit(rune))
            {
                FlushRun(run, output, includeFinalUnigram, finalUnigrams);
                output.Append(rune.ToString());
                continue;
            }

            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                FlushRun(run, output, includeFinalUnigram, finalUnigrams);
                AppendSpace(output);
                continue;
            }

            // unicode61 本来就把标点当成分隔符。中文标点不切断 CJK 连续段；
            // 不在 CJK 段里时输出空格，避免把标点两侧的英文粘成一个词。
            if (run.Count == 0) AppendSpace(output);
        }
        FlushRun(run, output, includeFinalUnigram, finalUnigrams);
        // 单字 token 集中放在字段末尾：单字前缀查询仍能命中，但不会插在 bigram 与后续英文之间破坏短语顺序。
        foreach (var rune in finalUnigrams)
        {
            AppendSpace(output);
            output.Append(rune.ToString());
        }
        return output.ToString().Trim();
    }

    private static void FlushRun(List<Rune> run, StringBuilder output, bool includeFinalUnigram, List<Rune> finalUnigrams)
    {
        if (run.Count == 0) return;
        AppendSpace(output);
        if (run.Count == 1)
        {
            output.Append(run[0].ToString());
            output.Append(' ');
        }
        else
        {
            for (var i = 0; i + 1 < run.Count; i++)
            {
                output.Append(run[i].ToString()).Append(run[i + 1].ToString());
                output.Append(' ');
            }
            if (includeFinalUnigram) finalUnigrams.Add(run[^1]);
        }
        run.Clear();
    }

    private static void AppendSpace(StringBuilder output)
    {
        if (output.Length > 0 && output[^1] != ' ') output.Append(' ');
    }

    /// <summary>刚好一个 CJK 字符（允许前后空白）。</summary>
    public static bool IsSingleCjk(string text)
    {
        var count = 0;
        foreach (var rune in text.Trim().EnumerateRunes())
        {
            if (!MailSearchQuery.IsCjk(rune)) return false;
            count++;
        }
        return count == 1;
    }
}
