using System.Text;
using MyFirstMafAgent.Api.Application.Todos;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 导出格式的回归测试。
///
/// <para>
/// 这两类问题都"看起来能用"，只能靠断言钉住：
/// </para>
/// <list type="bullet">
///   <item><b>UTF-8 BOM 缺失</b>：文件本身是合法 UTF-8，程序里读回来一切正常，
///   只有 Excel / 记事本会按本地 ANSI 解码，中文全变乱码。而
///   <c>new UTF8Encoding(true).GetBytes(text)</c> <b>不</b>会带 BOM——必须手动拼 preamble。</item>
///   <item><b>CSV 字段未转义</b>：标题里出现逗号就会错列，而错列的导出比导不出来更糟，
///   用户会以为数据坏了。</item>
/// </list>
/// </summary>
public sealed class TodoExportFormatterTests
{
    /// <summary>固定 UTC+8、无夏令时。</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("todo-export-test", TimeSpan.FromHours(8), "todo-export-test", "todo-export-test");

    /// <summary>固定导出时刻：2026-11-22 09:05（UTC+8）。</summary>
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 1, 5, 0, TimeSpan.Zero);

    [Fact]
    public void Csv_starts_with_a_utf8_bom()
    {
        var export = TodoExportFormatter.FormatCsv([Item("早会")], Zone, Now);

        Assert.True(export.Content.Length > 3);
        Assert.Equal(0xEF, export.Content[0]);
        Assert.Equal(0xBB, export.Content[1]);
        Assert.Equal(0xBF, export.Content[2]);
    }

    [Fact]
    public void Csv_quotes_fields_containing_commas_and_doubles_inner_quotes()
    {
        var export = TodoExportFormatter.FormatCsv([Item("面试：A 公司，10:00 \"线上\"")], Zone, Now);
        var text = Encoding.UTF8.GetString(export.Content);

        Assert.Contains("\"面试：A 公司，10:00 \"\"线上\"\"\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Csv_uses_the_documented_header_and_one_row_per_item()
    {
        var export = TodoExportFormatter.FormatCsv([Item("早会"), Item("晚会")], Zone, Now);
        var lines = Encoding.UTF8.GetString(export.Content)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // 首行开头的 BOM 是导出契约的一部分（另有用例扣住），比较表头时去掉它。
        Assert.Equal("标题,开始,结束,提前(分钟),提醒时刻,重复,星期,日期,下次提醒,启用,静音,来源", lines[0].TrimStart('\uFEFF').TrimEnd('\r'));
        Assert.Equal(3, lines.Length);
        Assert.Equal(2, export.Count);
    }

    [Fact]
    public void Markdown_escapes_pipes_so_the_table_survives()
    {
        var export = TodoExportFormatter.FormatMarkdown([Item("早会 | 例行")], Zone, Now);
        var text = Encoding.UTF8.GetString(export.Content);

        Assert.Contains("早会 \\| 例行", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Markdown_with_no_items_says_so_instead_of_emitting_an_empty_table()
    {
        var export = TodoExportFormatter.FormatMarkdown([], Zone, Now);

        Assert.Contains("当前没有待办", Encoding.UTF8.GetString(export.Content), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_format_falls_back_to_markdown_instead_of_failing()
    {
        // 导出是只读辅助功能：为了一个格式串把它拦成 400 对用户没有任何好处。
        var export = TodoExportFormatter.Format([], "xml", Zone, Now);

        Assert.EndsWith(".md", export.FileName, StringComparison.Ordinal);
        Assert.StartsWith("text/markdown", export.ContentType, StringComparison.Ordinal);
    }

    [Fact]
    public void The_file_name_carries_the_local_month_day_and_extension()
    {
        var export = TodoExportFormatter.Format([], "csv", Zone, Now);

        Assert.Equal("待办-20261122-0905.csv", export.FileName);
    }

    /// <summary>构造一条用于导出的待办。</summary>
    /// <param name="title">标题（含逗号/竖线等需要转义的字符时才有意义）。</param>
    /// <returns>待办聚合。</returns>
    private static TodoItem Item(string title) =>
        TodoItem.Restore(
            Guid.NewGuid(),
            title,
            null,
            new TimeOnly(9, 0),
            null,
            10,
            null,
            TodoRepeatModes.Daily,
            [],
            Now.AddHours(1),
            null,
            null,
            enabled: true,
            muted: false,
            priority: 0,
            TodoSources.Manual,
            Now.AddDays(-1),
            Now.AddDays(-1));
}
