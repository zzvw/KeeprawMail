namespace KeeprawMail.Core.Search;

/// <summary>搜索命中在显示文本中的范围（UTF-16 字符偏移与长度）。</summary>
public sealed record SearchHighlight(int Start, int Length);
