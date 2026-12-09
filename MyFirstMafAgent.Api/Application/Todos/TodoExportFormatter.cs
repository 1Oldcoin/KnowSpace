using System.Globalization;
using System.Text;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>导出格式。</summary>
public static class TodoExportFormats
{
    /// <summary>Markdown 表格，给人看。</summary>
    public const string Markdown = "md";

    /// <summary>CSV，给表格软件看。</summary>
    public const string Csv = "csv";

    /// <summary>判断取值是否合法。</summary>
    /// <param name="value">待检查的取值。</param>
    /// <returns>是二者之一时为 true。</returns>
    public static bool IsValid(string? value) =>
        string.Equals(value, Markdown, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, Csv, StringComparison.OrdinalIgnoreCase);

    /// <summary>归一化：非法或留空时回落到 Markdown。</summary>
    /// <param name="value">用户给的取值。</param>
    /// <returns><c>md</c> 或 <c>csv</c>。</returns>
    public static string Normalize(string? value) =>
        IsValid(value) && string.Equals(value, Csv, StringComparison.OrdinalIgnoreCase) ? Csv : Markdown;
}

/// <summary>一次导出的产物。</summary>
/// <param name="Content">文件字节（已含 UTF-8 BOM，方便 Excel 与 Windows 记事本直接打开）。</param>
/// <param name="FileName">建议文件名。</param>
/// <param name="ContentType">MIME 类型。</param>
/// <param name="Count">导出的条数。</param>
public sealed record TodoExport(byte[] Content, string FileName, string ContentType, int Count);

/// <summary>
/// 待办的导出格式。纯函数，不碰数据库——可以用单测钉住转义规则。
///
/// <para>
/// <b>为什么 CSV 必须自己写转义</b>：标题里出现逗号、引号、换行都很正常（「面试：A 公司，10:00」）。
/// 交给字符串拼接会在 Excel 里错列，而错列的导出比导不出来更糟——用户会以为数据坏了。
/// 规则按 RFC 4180：含 <c>,</c> <c>"</c> <c>\r</c> <c>\n</c> 时整体加引号，内部引号翻倍。
/// </para>
///
/// <para>
/// <b>BOM 是刻意的</b>：没有 BOM 时 Excel 会按本地 ANSI 解码，中文全变乱码。
/// 这是"导出功能看起来坏了"最常见的成因，不是编码写错。
/// </para>
/// </summary>
public static class TodoExportFormatter
{
    /// <summary>CSV 表头。顺序对应用户最常看的几列。</summary>
    private static readonly string[] CsvHeaders =
    [
        "标题", "开始", "结束", "提前(分钟)", "提醒时刻", "重复", "星期", "日期", "下次提醒", "启用", "静音", "来源"
    ];

    /// <summary>
    /// 生成 Markdown 表格。
    /// </summary>
    /// <param name="items">待办（已按展示顺序排好）。</param>
    /// <param name="zone">用于把瞬时换算成本地时间显示。</param>
    /// <param name="now">导出时刻，写进文件名与表头。</param>
    /// <returns>导出产物。</returns>
    public static TodoExport FormatMarkdown(IReadOnlyList<TodoItem> items, TimeZoneInfo zone, DateTimeOffset now)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 待办清单");
        builder.AppendLine();
        builder.AppendLine($"导出时间：{Local(now, zone):yyyy-MM-dd HH:mm}　共 {items.Count} 条");
        builder.AppendLine();

        if (items.Count == 0)
        {
            builder.AppendLine("_当前没有待办。_");
        }
        else
        {
            builder.AppendLine("| 标题 | 时间 | 提醒 | 重复 | 下次提醒 | 状态 |");
            builder.AppendLine("| --- | --- | --- | --- | --- | --- |");

            foreach (var item in items)
            {
                builder.Append("| ")
                    .Append(EscapeMarkdown(item.Title))
                    .Append(" | ")
                    .Append(TimeRange(item))
                    .Append(" | 提前 ")
                    .Append(item.LeadMinutes.ToString(CultureInfo.InvariantCulture))
                    .Append(" 分钟 | ")
                    .Append(EscapeMarkdown(RepeatText(item)))
                    .Append(" | ")
                    .Append(item.NextRemindAt is { } next ? Local(next, zone).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : "不再提醒")
                    .Append(" | ")
                    .Append(StatusText(item))
                    .AppendLine(" |");
            }
        }

        return Build(builder.ToString(), TodoExportFormats.Markdown, "text/markdown; charset=utf-8", items.Count, now, zone);
    }

    /// <summary>
    /// 生成 CSV。
    /// </summary>
    /// <param name="items">待办。</param>
    /// <param name="zone">用于把瞬时换算成本地时间显示。</param>
    /// <param name="now">导出时刻。</param>
    /// <returns>导出产物。</returns>
    public static TodoExport FormatCsv(IReadOnlyList<TodoItem> items, TimeZoneInfo zone, DateTimeOffset now)
    {
        var builder = new StringBuilder();
        builder.AppendLine(string.Join(',', CsvHeaders.Select(EscapeCsv)));

        foreach (var item in items)
        {
            builder.AppendLine(string.Join(',', new[]
            {
                EscapeCsv(item.Title),
                EscapeCsv(item.EventTime.ToString("HH:mm", CultureInfo.InvariantCulture)),
                EscapeCsv(item.EndTime?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty),
                EscapeCsv(item.LeadMinutes.ToString(CultureInfo.InvariantCulture)),
                EscapeCsv(item.EventTime.AddMinutes(-item.LeadMinutes).ToString("HH:mm", CultureInfo.InvariantCulture)),
                EscapeCsv(item.RepeatMode),
                EscapeCsv(WeekdaysText(item)),
                EscapeCsv(item.StartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty),
                EscapeCsv(item.NextRemindAt is { } next
                    ? Local(next, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : string.Empty),
                EscapeCsv(item.Enabled ? "是" : "否"),
                EscapeCsv(item.Muted ? "是" : "否"),
                EscapeCsv(item.Source)
            }));
        }

        return Build(builder.ToString(), TodoExportFormats.Csv, "text/csv; charset=utf-8", items.Count, now, zone);
    }

    /// <summary>按格式分发。</summary>
    /// <param name="items">待办。</param>
    /// <param name="format"><c>md</c> 或 <c>csv</c>；非法值按 <c>md</c> 处理。</param>
    /// <param name="zone">时区。</param>
    /// <param name="now">导出时刻。</param>
    /// <returns>导出产物。</returns>
    public static TodoExport Format(IReadOnlyList<TodoItem> items, string? format, TimeZoneInfo zone, DateTimeOffset now) =>
        TodoExportFormats.Normalize(format) == TodoExportFormats.Csv
            ? FormatCsv(items, zone, now)
            : FormatMarkdown(items, zone, now);

    /// <summary>把文本包成带 BOM 的 UTF-8 字节并生成文件名。</summary>
    /// <param name="text">文件正文。</param>
    /// <param name="format">格式标识。</param>
    /// <param name="contentType">MIME 类型。</param>
    /// <param name="count">条数。</param>
    /// <param name="now">导出时刻。</param>
    /// <param name="zone">时区。</param>
    /// <returns>导出产物。</returns>
    private static TodoExport Build(
        string text,
        string format,
        string contentType,
        int count,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        // <b>必须手动拼接 preamble</b>：`new UTF8Encoding(true).GetBytes(s)` 只返回正文，
        // BOM 只在 StreamWriter / GetPreamble() 路径上才会被写出去。
        // 少了这三个字节，Excel 会按本地 ANSI 解码，中文全变乱码——
        // 这是"导出功能看起来坏了"最常见的成因，而且单元测试一眼看不出来。
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(text);
        var content = new byte[preamble.Length + body.Length];
        preamble.CopyTo(content, 0);
        body.CopyTo(content, preamble.Length);

        var name = $"待办-{Local(now, zone):yyyyMMdd-HHmm}.{format}";
        return new TodoExport(content, name, contentType, count);
    }

    /// <summary>把瞬时换算到指定时区的本地时间。</summary>
    /// <param name="value">瞬时。</param>
    /// <param name="zone">目标时区。</param>
    /// <returns>本地时间。</returns>
    private static DateTimeOffset Local(DateTimeOffset value, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(value, zone);

    /// <summary>渲染 <c>08:20–09:20</c> 或 <c>08:20</c>。</summary>
    /// <param name="item">待办。</param>
    /// <returns>时间文本。</returns>
    private static string TimeRange(TodoItem item) =>
        item.EndTime is { } end
            ? $"{item.EventTime.ToString("HH:mm", CultureInfo.InvariantCulture)}–{end.ToString("HH:mm", CultureInfo.InvariantCulture)}"
            : item.EventTime.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>把重复方式翻成人话。</summary>
    /// <param name="item">待办。</param>
    /// <returns>如「周一 周三」或「每天」。</returns>
    private static string RepeatText(TodoItem item) => item.RepeatMode switch
    {
        TodoRepeatModes.Daily => "每天",
        TodoRepeatModes.Weekly => WeekdaysText(item),
        _ => item.StartDate is { } date ? $"{date:yyyy-MM-dd} 一次" : "一次"
    };

    /// <summary>渲染 ISO 星期为中文简称。</summary>
    /// <param name="item">待办。</param>
    /// <returns>如「周一 周三」；没有星期时为空串。</returns>
    private static string WeekdaysText(TodoItem item) =>
        item.Weekdays.Count == 0
            ? string.Empty
            : string.Join(' ', item.Weekdays.Order().Select(day => day switch
            {
                1 => "周一",
                2 => "周二",
                3 => "周三",
                4 => "周四",
                5 => "周五",
                6 => "周六",
                7 => "周日",
                _ => $"周{day}"
            }));

    /// <summary>状态短语。</summary>
    /// <param name="item">待办。</param>
    /// <returns>如「已暂停」「静音」或空串。</returns>
    private static string StatusText(TodoItem item)
    {
        if (!item.Enabled) return "已暂停";
        return item.Muted ? "静音" : "启用";
    }

    /// <summary>Markdown 表格里的单元格转义：竖线与换行会破坏表格结构。</summary>
    /// <param name="value">原文本。</param>
    /// <returns>可安全放进单元格的文本。</returns>
    private static string EscapeMarkdown(string? value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");

    /// <summary>RFC 4180 转义：含逗号/引号/换行时整体加引号，内部引号翻倍。</summary>
    /// <param name="value">原文本。</param>
    /// <returns>可安全放进 CSV 字段的文本。</returns>
    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0
            ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : value;
    }
}
