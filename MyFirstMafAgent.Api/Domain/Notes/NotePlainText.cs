using System.Text.RegularExpressions;

namespace MyFirstMafAgent.Api.Domain.Notes;

/// <summary>
/// 从 Markdown 正文里剥离标记，得到纯文本，供列表摘要、搜索与日志使用。
///
/// <para>
/// 只剥离标记、保留文字，不追求完整 CommonMark 语义。规则与前端
/// <c>utils/markdown.ts</c> 的 <c>markdownToPlainText</c> 保持一致：两侧结果不一致
/// 最多影响摘要观感，不会影响检索正确性。旧笔记是纯文本，走同一套规则也不会被改写。
/// </para>
/// </summary>
public static class NotePlainText
{
    /// <summary>围栏代码块：去掉围栏与语言标记，保留代码正文。</summary>
    private static readonly Regex FencedCode = new(@"```[^\n]*\n([\s\S]*?)```", RegexOptions.Compiled);

    /// <summary>标题标记（`#` 到 `######`）。</summary>
    /// <remarks>行首缩进用 `[ \t]` 而不是 `\s`：后者会跨行吃掉段落之间的空行。</remarks>
    private static readonly Regex HeadingMarker = new(@"^[ \t]{0,3}#{1,6}[ \t]+", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>引用标记（行首 `>`）。</summary>
    private static readonly Regex QuoteMarker = new(@"^[ \t]{0,3}>[ \t]?", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>列表标记（`- `、`* `、`+ `、`1. `、`1) `）。</summary>
    private static readonly Regex ListMarker = new(@"^[ \t]*(?:\d+[ \t]*[.)]|[-*+])[ \t]+", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>分隔线整行。</summary>
    private static readonly Regex HorizontalRule = new(@"^[ \t]{0,3}([-*_])[ \t]*([-*_])[ \t]*([-*_])[ \t]*$", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>链接与图片：保留方括号里的文字，丢掉地址。</summary>
    private static readonly Regex Link = new(@"!?\[([^\]]*)\]\(([^)]*)\)", RegexOptions.Compiled);

    /// <summary>删除线内容。</summary>
    private static readonly Regex Strikethrough = new(@"~~([^~\n]+)~~", RegexOptions.Compiled);

    /// <summary>粗体（`**` / `__`）。</summary>
    private static readonly Regex StrongAsterisk = new(@"\*\*([^*\n]+)\*\*", RegexOptions.Compiled);

    /// <summary>粗体（双下划线）。</summary>
    private static readonly Regex StrongUnderscore = new(@"__([^_\n]+)__", RegexOptions.Compiled);

    /// <summary>斜体（单星号）。</summary>
    private static readonly Regex EmphasisAsterisk = new(@"\*([^*\n]+)\*", RegexOptions.Compiled);

    /// <summary>斜体（单下划线，要求两侧不是单词字符，避免误伤中文里的下划线）。</summary>
    private static readonly Regex EmphasisUnderscore = new(@"(^|[^\w])_([^_\n]+)_(?=[^\w]|$)", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>行内代码的反引号。</summary>
    private static readonly Regex InlineCode = new(@"`([^`]*)`", RegexOptions.Compiled);

    /// <summary>只由水平空白、`-`、`:`、`|` 组成的行（表格分隔行、分隔线残留）。</summary>
    /// <remarks>
    /// 字符类里用 `[ \t]` 而不是 `\s`：.NET 的 `\s` 包含换行，
    /// 直接用它会把段落之间的空行一起吞掉，摘要就变成连成一片。
    /// </remarks>
    private static readonly Regex MarkerOnlyLine = new(@"^[ \t\-:|]+$", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>连续三个以上换行。</summary>
    private static readonly Regex ExtraBlankLines = new(@"\n{3,}", RegexOptions.Compiled);

    /// <summary>任意连续空白（用于压成单行摘要）。</summary>
    private static readonly Regex AnyWhitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// 把 Markdown 正文转成纯文本（保留原有换行结构）。
    /// </summary>
    /// <param name="content">笔记正文，允许为 null（返回空字符串）。</param>
    /// <returns>剥离标记后的文本，已去掉首尾空白。</returns>
    public static string ToPlainText(string? content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;

        var text = content.Replace("\r\n", "\n").Replace('\r', '\n');
        text = FencedCode.Replace(text, "$1");
        text = HeadingMarker.Replace(text, string.Empty);
        text = QuoteMarker.Replace(text, string.Empty);
        text = ListMarker.Replace(text, string.Empty);
        text = HorizontalRule.Replace(text, string.Empty);
        text = Link.Replace(text, "$1");
        text = Strikethrough.Replace(text, "$1");
        text = StrongAsterisk.Replace(text, "$1");
        text = StrongUnderscore.Replace(text, "$1");
        text = EmphasisAsterisk.Replace(text, "$1");
        text = EmphasisUnderscore.Replace(text, "$1$2");
        text = InlineCode.Replace(text, "$1");
        // 表格竖线变成空格，避免“标题列二内容”这种粘连。
        text = text.Replace('|', ' ');
        text = MarkerOnlyLine.Replace(text, string.Empty);
        text = ExtraBlankLines.Replace(text, "\n\n");

        return text.Trim();
    }

    /// <summary>
    /// 生成单行摘要：先剥离标记，再把所有空白压成一个空格，最后按字符数截断。
    /// </summary>
    /// <param name="content">笔记正文，允许为 null。</param>
    /// <param name="maxLength">摘要最大字符数，小于 1 时按 1 处理。</param>
    /// <returns>不超过 <paramref name="maxLength"/> 个字符的摘要；超长时以 `…` 结尾。</returns>
    public static string ToExcerpt(string? content, int maxLength)
    {
        var limit = Math.Max(1, maxLength);
        var plain = AnyWhitespace.Replace(ToPlainText(content), " ").Trim();
        if (plain.Length <= limit) return plain;
        // 截断时扣掉省略号占的那一位，保证结果不超过上限。
        return plain[..(limit - 1)] + "…";
    }
}
