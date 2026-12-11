namespace KeeprawMail.Core.Layout;

/// <summary>发件人头像里的那个字。只由发件人名字和地址算出，不联网取真实头像。</summary>
public static class SenderAvatar
{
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
}
