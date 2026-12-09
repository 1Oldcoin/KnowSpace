using MyFirstMafAgent.Api.Domain.Notes;
using Xunit;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 笔记正文改成 Markdown 之后，列表摘要必须给出“人话”，不能把 ** / # / | 当成正文。
/// 这里钉住 <see cref="NotePlainText"/> 的剥离规则，以及 <see cref="Note.Excerpt"/> 的单行截断口径。
/// </summary>
public sealed class NotePlainTextTests
{
    [Fact]
    public void Heading_and_emphasis_markers_are_stripped()
    {
        var text = NotePlainText.ToPlainText("## 复习要点\n\n这是 **重点**，那是 *次要*。");

        Assert.Equal("复习要点\n\n这是 重点，那是 次要。", text);
    }

    [Fact]
    public void Code_fence_keeps_content_but_drops_language_marker()
    {
        var text = NotePlainText.ToPlainText("```csharp\nvar x = 1; // 注释里的 * 不该被当斜体\n```");

        Assert.Equal("var x = 1; // 注释里的 * 不该被当斜体", text);
    }

    [Fact]
    public void Links_keep_label_and_drop_url()
    {
        var text = NotePlainText.ToPlainText("参考 [官方文档](https://example.com/a_b) 与 ![图](https://example.com/x.png)");

        Assert.Equal("参考 官方文档 与 图", text);
    }

    [Fact]
    public void List_and_quote_markers_are_removed()
    {
        var text = NotePlainText.ToPlainText("> 一句结论\n\n- 条目一\n- 条目二\n\n1. 第一步\n2) 第二步");

        Assert.Equal("一句结论\n\n条目一\n条目二\n\n第一步\n第二步", text);
    }

    [Fact]
    public void Table_row_keeps_cell_text_and_drops_divider()
    {
        var text = NotePlainText.ToPlainText("| 概念 | 说明 |\n| --- | --- |\n| 向量 | 相似度检索 |");

        Assert.DoesNotContain("---", text);
        Assert.DoesNotContain("|", text);
        Assert.Contains("概念", text);
        Assert.Contains("相似度检索", text);
    }

    [Fact]
    public void Plain_text_notes_are_unchanged()
    {
        // 旧笔记是纯文本，剥离规则不能把中文里的下划线/星号当语法吃掉。
        var text = NotePlainText.ToPlainText("用 user_name 这个变量，注意 2*3=6。");

        Assert.Equal("用 user_name 这个变量，注意 2*3=6。", text);
    }

    [Fact]
    public void Excerpt_collapses_whitespace_into_one_line()
    {
        var excerpt = NotePlainText.ToExcerpt("## 标题\n\n- 第一行\n- 第二行\n\n| a | b |", 180);

        Assert.DoesNotContain("\n", excerpt);
        Assert.StartsWith("标题 第一行 第二行", excerpt);
    }

    [Fact]
    public void Excerpt_truncates_within_limit()
    {
        var content = new string('字', 300);

        var excerpt = NotePlainText.ToExcerpt(content, 20);

        Assert.Equal(20, excerpt.Length);
        Assert.EndsWith("…", excerpt);
    }

    [Fact]
    public void Note_excerpt_matches_plain_text_rule()
    {
        var now = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
        var note = Note.Create(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "标题",
            "## 小标题\n\n**粗体**与 [链接](https://example.com)",
            null,
            null,
            null,
            null,
            now);

        Assert.Equal("小标题 粗体与 链接", note.Excerpt);
    }
}
