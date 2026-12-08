namespace KeeprawMail.Core.Conversations;

/// <summary>一组按 RFC 5322 回信头连接起来的邮件。Messages 按时间升序，Representative 是最新一封。</summary>
public sealed record ConversationGroup<T>(T Representative, IReadOnlyList<T> Messages)
{
    public int Count => Messages.Count;
}

/// <summary>
/// 会话归并算法。只使用 Message-ID、In-Reply-To、References，不用主题猜测；
/// 任意一个标识符相同就把邮件并入同一会话，因此 References 链中缺少直接父邮件时仍能连通。
/// </summary>
public static class ConversationThreader
{
    public static IReadOnlyList<ConversationGroup<T>> Group<T>(
        IEnumerable<T> items,
        Func<T, string?> messageId,
        Func<T, string?> inReplyTo,
        Func<T, string?> references,
        Func<T, DateTimeOffset> date)
    {
        var rows = items.ToList();
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keysByItem = new List<(T Item, List<string> Keys)>(rows.Count);

        string Find(string key)
        {
            var current = key;
            while (parents.TryGetValue(current, out var parent) && !StringComparer.OrdinalIgnoreCase.Equals(parent, current))
                current = parent;
            return current;
        }

        void Union(string a, string b)
        {
            if (!parents.ContainsKey(a)) parents[a] = a;
            if (!parents.ContainsKey(b)) parents[b] = b;
            var ra = Find(a);
            var rb = Find(b);
            if (!StringComparer.OrdinalIgnoreCase.Equals(ra, rb)) parents[rb] = ra;
        }

        foreach (var item in rows)
        {
            var keys = new List<string>();
            Add(keys, messageId(item));
            Add(keys, inReplyTo(item));
            foreach (var reference in SplitReferences(references(item))) Add(keys, reference);
            keys = keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            keysByItem.Add((item, keys));
            if (keys.Count > 1)
            {
                foreach (var key in keys.Skip(1)) Union(keys[0], key);
            }
        }

        var groups = new Dictionary<string, List<T>>(StringComparer.OrdinalIgnoreCase);
        var singles = new List<List<T>>();
        foreach (var (item, keys) in keysByItem)
        {
            if (keys.Count == 0)
            {
                singles.Add(new List<T> { item });
                continue;
            }
            var root = Find(keys[0]);
            if (!groups.TryGetValue(root, out var list)) groups[root] = list = new List<T>();
            list.Add(item);
        }

        var result = groups.Values.Concat(singles).Select(messages =>
        {
            var ordered = messages.OrderBy(date).ThenBy(x => x?.ToString(), StringComparer.Ordinal).ToList();
            return new ConversationGroup<T>(ordered[^1], ordered);
        }).ToList();
        return result.OrderByDescending(g => g.Messages.Max(date)).ToList();
    }

    /// <summary>把 References 头拆成不含尖括号的 Message-ID；兼容逗号和空白分隔。</summary>
    public static IReadOnlyList<string> SplitReferences(string? references) =>
        (references ?? "")
            .Split(new[] { ' ', '\t', '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeMessageId)
            .Where(x => x.Length > 0)
            .ToList();

    public static string NormalizeMessageId(string? value) =>
        (value ?? "").Trim().Trim('<', '>', '(', ')').Trim();

    private static void Add(List<string> keys, string? value)
    {
        var normalized = NormalizeMessageId(value);
        if (normalized.Length > 0) keys.Add(normalized);
    }
}
