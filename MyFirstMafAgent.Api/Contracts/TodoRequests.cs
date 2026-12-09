using System.Globalization;
using MyFirstMafAgent.Api.Application.Todos;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Contracts;

/// <summary>
/// 新建待办请求。
///
/// <para>
/// 时刻与日期用字符串（<c>HH:mm</c> / <c>yyyy-MM-dd</c>）：与存储、界面三处格式一致，
/// 且不接受 <c>DateTime</c>——那会引入 Kind 与时区歧义，正是仓库踩过的坑。
/// </para>
/// </summary>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注，可空。</param>
/// <param name="EventTime">事项墙钟时刻，<c>HH:mm</c>。</param>
/// <param name="EndTime">结束时刻，<c>HH:mm</c>；可空。</param>
/// <param name="LeadMinutes">提前量（分钟）；不传按 10。</param>
/// <param name="StartDate">一次性待办日期，<c>yyyy-MM-dd</c>；循环待办留空。</param>
/// <param name="RepeatMode">重复模式：<c>none</c> / <c>daily</c> / <c>weekly</c>；不传按不重复。</param>
/// <param name="Weekdays">自定义周几的 ISO 星期集合（周一=1）。</param>
/// <param name="Muted">是否静音。</param>
/// <param name="Priority">优先级。</param>
public sealed record CreateTodoRequest(
    string Title,
    string? Notes,
    string EventTime,
    string? EndTime,
    int? LeadMinutes,
    string? StartDate,
    string? RepeatMode,
    List<int>? Weekdays,
    bool? Muted,
    int? Priority)
{
    /// <summary>转换成应用层命令。</summary>
    /// <returns>新建命令。</returns>
    /// <exception cref="TodoValidationException">时刻或日期格式非法时抛出。</exception>
    public CreateTodoCommand ToCommand() => new(
        Title,
        Notes,
        TodoTimeText.ParseTime(EventTime, "开始时间"),
        EndTime is null ? null : TodoTimeText.ParseTime(EndTime, "结束时间"),
        LeadMinutes ?? 10,
        StartDate is null ? null : TodoTimeText.ParseDate(StartDate, "日期"),
        RepeatMode ?? TodoRepeatModes.None,
        Weekdays,
        Muted ?? false,
        Priority ?? 0,
        null);
}

/// <summary>修改待办请求；字段语义与 <see cref="CreateTodoRequest"/> 一致。</summary>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注，可空。</param>
/// <param name="EventTime">事项墙钟时刻，<c>HH:mm</c>。</param>
/// <param name="EndTime">结束时刻，<c>HH:mm</c>；可空。</param>
/// <param name="LeadMinutes">提前量（分钟）。</param>
/// <param name="StartDate">一次性待办日期，<c>yyyy-MM-dd</c>；循环待办留空。</param>
/// <param name="RepeatMode">重复模式。</param>
/// <param name="Weekdays">ISO 星期集合。</param>
/// <param name="Muted">是否静音。</param>
/// <param name="Priority">优先级。</param>
public sealed record UpdateTodoRequest(
    string Title,
    string? Notes,
    string EventTime,
    string? EndTime,
    int? LeadMinutes,
    string? StartDate,
    string? RepeatMode,
    List<int>? Weekdays,
    bool? Muted,
    int? Priority)
{
    /// <summary>转换成应用层命令。</summary>
    /// <returns>修改命令。</returns>
    /// <exception cref="TodoValidationException">时刻或日期格式非法时抛出。</exception>
    public UpdateTodoCommand ToCommand() => new(
        Title,
        Notes,
        TodoTimeText.ParseTime(EventTime, "开始时间"),
        EndTime is null ? null : TodoTimeText.ParseTime(EndTime, "结束时间"),
        LeadMinutes ?? 10,
        StartDate is null ? null : TodoTimeText.ParseDate(StartDate, "日期"),
        RepeatMode ?? TodoRepeatModes.None,
        Weekdays,
        Muted ?? false,
        Priority ?? 0);
}

/// <summary>切换提醒开关的请求。</summary>
/// <param name="Enabled">目标状态。</param>
public sealed record SetTodoEnabledRequest(bool Enabled);

/// <summary>延后提醒的请求。</summary>
/// <param name="Minutes">延后分钟数。</param>
public sealed record SnoozeTodoRequest(int Minutes);

/// <summary>导出请求。</summary>
/// <param name="Format">
/// <c>md</c>（默认）或 <c>csv</c>。非法值按 <c>md</c> 处理，而不是报错：
/// 导出是个只读辅助功能，为了一个格式串把它拦下来对用户没有任何好处。
/// </param>
/// <param name="IncludeDisabled">是否包含已暂停提醒的待办。</param>
public sealed record ExportTodosRequest(string? Format, bool? IncludeDisabled);

/// <summary>
/// 契约层的时刻/日期解析。
///
/// <para>
/// 统一在这里做格式校验并转成业务异常：让「<c>8:5</c>」这种输入得到 400 与一句中文说明，
/// 而不是 500 堆栈。刻意<b>不</b>用宽松解析——<c>TimeOnly.Parse("8")</c> 会成功并当成 08:00，
/// 用户少打一个字段就静默取到错误时间比报错更糟。
/// </para>
/// </summary>
internal static class TodoTimeText
{
    /// <summary>解析 <c>HH:mm</c>。</summary>
    /// <param name="value">请求里的文本。</param>
    /// <param name="field">字段中文名，用于错误信息。</param>
    /// <returns>时刻。</returns>
    /// <exception cref="TodoValidationException">格式非法时抛出。</exception>
    internal static TimeOnly ParseTime(string? value, string field) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : throw new TodoValidationException($"{field}必须使用 24 小时制 HH:mm 格式，例如 08:20。");

    /// <summary>解析 <c>yyyy-MM-dd</c>。</summary>
    /// <param name="value">请求里的文本。</param>
    /// <param name="field">字段中文名，用于错误信息。</param>
    /// <returns>日期。</returns>
    /// <exception cref="TodoValidationException">格式非法时抛出。</exception>
    internal static DateOnly ParseDate(string? value, string field) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : throw new TodoValidationException($"{field}必须使用 yyyy-MM-dd 格式，例如 2026-11-25。");
}
