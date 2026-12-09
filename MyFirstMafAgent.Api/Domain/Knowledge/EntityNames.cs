using System.Globalization;
using System.Text;

namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>
/// 实体名归一化。
///
/// <para>
/// 归一化决定"这两个写法算不算同一个实体"，所以规则必须窄、可预测、可测试。
/// 刻意<b>不做</b>的事：不去复数、不做同义词、不去掉中间的词、不做拼音/编辑距离匹配。
/// 那些都会让"PostgreSQL"和"Postgres"以外的名字也被凑到一起，
/// 而用户看到"我明明有两个不同的概念，它给我合成一个"，就会关掉这个功能。
/// 同义写法交给用户手动合并（这才是"人工纠错"的用途）。
/// </para>
/// </summary>
public static class EntityNames
{
    /// <summary>比较时忽略的字符：两侧的标点、括号、引号、书名号与空白。</summary>
    private static readonly char[] TrimmablePunctuation =
    [
        ' ', '\t', '\r', '\n', '\u3000',
        '.', ',', ';', ':', '!', '?', '"', '\'',
        '。', '，', '；', '：', '！', '？',
        '、', '《', '》', '〈', '〉', '「', '」',
        '『', '』', '（', '）', '(', ')', '[', ']',
        '【', '】', '“', '”', '‘', '’', '-', '—', '·',
    ];

    /// <summary>
    /// 归一化一个实体名。
    /// </summary>
    /// <param name="name">原始名字。</param>
    /// <returns>
    /// 归一化结果；名字不合法（太短、太长、没有字母或汉字）时返回 <c>null</c>。
    /// </returns>
    public static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var trimmed = name.Trim().Trim(TrimmablePunctuation);
        if (trimmed.Length == 0) return null;

        // 内部连续空白压成一个空格：模型常把 "C#  进阶" 写成两个空格。
        var builder = new StringBuilder(trimmed.Length);
        var lastWasSpace = false;
        foreach (var character in trimmed)
        {
            var isSpace = char.IsWhiteSpace(character);
            if (isSpace)
            {
                if (!lastWasSpace) builder.Append(' ');
                lastWasSpace = true;
                continue;
            }

            lastWasSpace = false;
            builder.Append(character);
        }

        var collapsed = builder.ToString().Trim().Trim(TrimmablePunctuation);
        if (collapsed.Length < EntityLimits.MinNameLength) return null;
        if (collapsed.Length > EntityLimits.MaxNameLength) return null;

        // 必须含字母或汉字：纯数字、纯符号（"2024"、"---"）不是概念。
        var hasLetter = false;
        foreach (var character in collapsed)
        {
            if (char.IsLetter(character))
            {
                hasLetter = true;
                break;
            }
        }

        if (!hasLetter) return null;

        // Latin 统一小写，CJK 不受影响；用 InvariantCulture 避免土耳其语 i 之类的区域差异。
        return collapsed.ToLowerInvariant();
    }

    /// <summary>
    /// 生成显示名：保留原始的写法与大小写，只做"去首尾标点 + 压空白 + 截断"。
    /// </summary>
    /// <param name="name">原始名字。</param>
    /// <returns>显示名；不合法时返回 <c>null</c>。</returns>
    public static string? ToDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var trimmed = name.Trim().Trim(TrimmablePunctuation);
        if (trimmed.Length == 0) return null;

        if (trimmed.Length <= EntityLimits.MaxNameLength) return trimmed;
        return trimmed[..EntityLimits.MaxNameLength] + "…";
    }

    /// <summary>截断证据片段。按字符而不是字节，避免把汉字切成半个。</summary>
    /// <param name="snippet">原文片段。</param>
    /// <returns>截断后的片段；空输入返回 null。</returns>
    public static string? TruncateSnippet(string? snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet)) return null;

        var collapsed = snippet.Trim();
        // 换行会破坏界面的单行展示，统一压成空格。
        collapsed = collapsed.ReplaceLineEndings(" ");
        if (collapsed.Length <= EntityLimits.MaxSnippetLength) return collapsed;
        return collapsed[..EntityLimits.MaxSnippetLength] + "…";
    }

    /// <summary>格式化百分比，供提示文案使用。用整数百分比：这是给人看的方向感，不是测量值。</summary>
    /// <param name="value">0~1 的比例。</param>
    /// <returns>形如 <c>45%</c>。</returns>
    public static string Percent(double value) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Round(value * 100):0}%");
}
