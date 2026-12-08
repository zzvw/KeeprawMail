namespace KeeprawMail.Core.Layout;

/// <summary>邮件列表里发件人头像的字和底色序号。只由发件人名字和地址算出，不联网取真实头像。</summary>
public static class SenderAvatar
{
    /// <summary>头像底色的种数；界面按 <see cref="ColorIndex"/> 的结果选色。</summary>
    public const int ColorCount = 8;

    /// <summary>头像底色（#RRGGBB），共 <see cref="ColorCount"/> 种；白字在上面都看得清。</summary>
    public static IReadOnlyList<string> Colors { get; } = new[]
    {
        "#0078D4", "#107C10", "#C239B3", "#CA5010", "#038387", "#8764B8", "#C50F1F", "#5C6B7A",
    };

    /// <summary>名字里第一个字母、数字或汉字（字母转大写）；名字里没有就用地址的；都没有返回 "?"。</summary>
    public static string Initial(string? name, string? address)
    {
        foreach (var text in new[] { name, address })
        {
            if (string.IsNullOrEmpty(text)) continue;
            var runes = text.EnumerateRunes();
            foreach (var rune in runes)
                if (System.Text.Rune.IsLetterOrDigit(rune))
                    return System.Text.Rune.ToUpperInvariant(rune).ToString();
        }
        return "?";
    }

    /// <summary>同一个发件人地址（不分大小写）每次得到同一个序号；没有地址时按名字算。</summary>
    public static int ColorIndex(string? name, string? address)
    {
        var key = string.IsNullOrWhiteSpace(address) ? name ?? string.Empty : address;
        uint hash = 2166136261;
        foreach (var ch in key.Trim().ToLowerInvariant())
            hash = (hash ^ ch) * 16777619;
        return (int)(hash % ColorCount);
    }
}
