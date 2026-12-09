using System.Text;

namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>
/// 文本的编码与归一化安全清洗：移除孤立 UTF-16 代理项与 Unicode 非字符码点。
///
/// <para>
/// 存在的理由是两个真实故障：
/// 1. 按字符数切片时边界可能正好落在代理对（emoji、CJK 扩展区汉字）中间，出现半对代理项。
///    Npgsql 写 <c>text</c> 参数时使用严格 UTF-8 编码，遇到孤立代理项直接抛
///    <c>Unable to translate Unicode character \uDF3B at index …</c>，整篇资料永远发不出去。
/// 2. 文本里的 Unicode 非字符（<c>U+FDD0–FDEF</c>、<c>U+xFFFE</c>、<c>U+xFFFF</c>，多来自 PDF/字体导出的
///    Arabic Presentation Forms 之类字符）能被 PostgreSQL 存下，却会让
///    <c>String.Normalize</c>（ICU）抛 <c>ArgumentException: String contains invalid Unicode code points</c>。
///    向量模型在 <c>BertNormalizer</c> 里做归一化，于是一条脏切片就让索引重放永远卡在同一个 Outbox 事件上，
///    每轮都重算整篇资料的向量，CPU 被长期打满。
/// </para>
///
/// <para>
/// 清洗策略是「把不安全码点替换成 U+FFFD」而不是直接删掉：保留字符位置，切片长度与页码估算不会跳变。
/// 成对的代理项与合法字符码点原样保留。
/// </para>
/// </summary>
public static class TextSanitizer
{
    /// <summary>孤立代理项的替换字符。</summary>
    public const char ReplacementCharacter = '\uFFFD';

    /// <summary>
    /// 把孤立的 UTF-16 代理项替换为 <see cref="ReplacementCharacter"/>；没有异常字符时原样返回同一实例。
    /// </summary>
    /// <param name="value">待清洗的文本。</param>
    /// <returns>保证可被严格 UTF-8 编码的文本。</returns>
    public static string RemoveLoneSurrogates(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        var firstBroken = IndexOfLoneSurrogate(value);
        if (firstBroken < 0) return value;

        var builder = new StringBuilder(value.Length);
        builder.Append(value, 0, firstBroken);
        for (var index = firstBroken; index < value.Length; index++)
        {
            var current = value[index];
            if (char.IsHighSurrogate(current) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
            {
                builder.Append(current).Append(value[index + 1]);
                index++;
            }
            else if (char.IsSurrogate(current))
            {
                builder.Append(ReplacementCharacter);
            }
            else
            {
                builder.Append(current);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// 判断文本里是否有孤立代理项。写库边界可以先用它做一次廉价的快路径判断。
    /// </summary>
    /// <param name="value">待检查的文本。</param>
    /// <returns>存在孤立代理项时为 true。</returns>
    public static bool ContainsLoneSurrogate(string value) => IndexOfLoneSurrogate(value) >= 0;

    /// <summary>
    /// 把孤立代理项与 Unicode 非字符码点都替换为 <see cref="ReplacementCharacter"/>；
    /// 没有不安全码点时原样返回同一实例。
    ///
    /// <para>
    /// 与 <see cref="RemoveLoneSurrogates"/> 的区别：非字符码点能被 PostgreSQL 存下，
    /// 但会让 ICU 归一化抛异常。向量化（<c>BertNormalizer</c>）之前必须过一遍本方法，
    /// 否则一条脏切片会卡死整个索引重放。
    /// </para>
    /// </summary>
    /// <param name="value">待清洗的文本。</param>
    /// <returns>可安全写入数据库并参与 ICU 归一化的文本。</returns>
    public static string RemoveUnsafeCodePoints(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        var firstBroken = IndexOfUnsafeCodePoint(value);
        if (firstBroken < 0) return value;

        var builder = new StringBuilder(value.Length);
        builder.Append(value, 0, firstBroken);
        for (var index = firstBroken; index < value.Length; index++)
        {
            var current = value[index];
            if (char.IsHighSurrogate(current) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
            {
                var codePoint = char.ConvertToUtf32(current, value[index + 1]);
                if (IsNonCharacter(codePoint))
                {
                    builder.Append(ReplacementCharacter);   // 一个替代字符顶替整个代理对
                }
                else
                {
                    builder.Append(current).Append(value[index + 1]);
                }

                index++;
            }
            else if (char.IsSurrogate(current) || IsNonCharacter(current))
            {
                builder.Append(ReplacementCharacter);
            }
            else
            {
                builder.Append(current);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// 判断文本里是否有无法参与 ICU 归一化的码点（孤立代理项或 Unicode 非字符）。
    /// </summary>
    /// <param name="value">待检查的文本。</param>
    /// <returns>存在不安全码点时为 true。</returns>
    public static bool ContainsUnsafeCodePoint(string value) => IndexOfUnsafeCodePoint(value) >= 0;

    /// <summary>Unicode 非字符：<c>U+FDD0–FDEF</c> 与每个平面末尾的 <c>U+xFFFE</c>/<c>U+xFFFF</c>。</summary>
    /// <param name="codePoint">待判定的码点。</param>
    /// <returns>是非字符时为 true。</returns>
    private static bool IsNonCharacter(int codePoint) =>
        (codePoint >= 0xFDD0 && codePoint <= 0xFDEF)
        || (codePoint & 0xFFFE) == 0xFFFE;

    /// <summary>返回第一个不安全码点（孤立代理项或非字符）的下标；没有则返回 -1。</summary>
    /// <param name="value">待检查的文本。</param>
    private static int IndexOfUnsafeCodePoint(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                {
                    var codePoint = char.ConvertToUtf32(current, value[index + 1]);
                    if (IsNonCharacter(codePoint)) return index;

                    index++;    // 成对代理项跳过，继续找下一个
                    continue;
                }

                return index;
            }

            // 低代理项只有作为上一项的高代理项配对才合法，走到这里说明它是孤立的。
            if (char.IsLowSurrogate(current) || IsNonCharacter(current)) return index;
        }

        return -1;
    }

    /// <summary>返回第一个孤立代理项的下标；没有则返回 -1。</summary>
    /// <param name="value">待检查的文本。</param>
    private static int IndexOfLoneSurrogate(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                {
                    index++;    // 成对代理项跳过，继续找下一个
                    continue;
                }

                return index;
            }

            // 低代理项只有作为上一项的高代理项配对才合法，走到这里说明它是孤立的。
            if (char.IsLowSurrogate(current)) return index;
        }

        return -1;
    }
}
