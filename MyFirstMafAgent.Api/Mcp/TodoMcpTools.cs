using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Server;
using MyFirstMafAgent.Api.Application.Todos;
using MyFirstMafAgent.Api.Domain.Todos;
using MyFirstMafAgent.Api.Hosting;

namespace MyFirstMafAgent.Api.Mcp;

/// <summary>
/// 把待办通过 MCP 暴露给其他智能体，让「帮我把周三下午的会挪到四点」这类请求能真正落地。
///
/// <para>
/// <b>为什么单独一组工具而不是塞进知识库工具</b>：待办是全局日程，不挂在任何知识库下；
/// 能力上也是独立的 <c>todo:read</c> / <c>todo:write</c>——
/// 待办暴露的是作息、看病、开会时间，比资料更能拼出一个人在干什么，
/// 没理由让一个只想检索资料的客户端顺手拿到。
/// </para>
///
/// <para>
/// <b>工具出错一律回 JSON 而不是抛异常</b>：外部 Agent 看到 <c>{"error":"…"}</c>
/// 能直接转述给用户；抛出栈只会变成一句「工具调用失败」。
/// </para>
///
/// <para>
/// 这里<b>不</b>做鉴权判定：能力、白名单、限流、审计都在 <see cref="AgentClientGate"/> 里，
/// 工具只管把合法调用翻译成应用层命令。工具名必须登记在 <c>McpToolCatalog</c>，
/// 否则闸门会按"清单外默认拒绝"挡住——这是刻意的：忘记登记时是"不可用"，不是"对所有人开放"。
/// </para>
///
/// <para>
/// 与 <see cref="ChatHistoryMcpTools"/> 不同，这里<b>不需要</b> <c>IHttpContextAccessor</c>：
/// 待办是全局的，不按客户端限范围，能力判定完全在闸门里做完。
/// 多注入一个不用的依赖只会徒增一个“看起来应该有用途”的困惑。
/// </para>
/// </summary>
[McpServerToolType]
public sealed class TodoMcpTools(TodoService todos)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>时刻输入格式。</summary>
    private const string TimeFormat = "HH:mm";

    /// <summary>日期输入格式。</summary>
    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>
    /// 列出待办（按下次提醒时刻升序）。
    /// </summary>
    /// <param name="includeDisabled">是否包含已暂停提醒的待办，默认不包含。</param>
    /// <param name="limit">返回条数上限，默认 50。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>JSON 数组与条数。</returns>
    [McpServerTool(Name = "todo_list")]
    [Description("列出本机待办（用户日程 / 到点提醒），按下次提醒时刻升序。默认只返回启用提醒的。回答\"我今天有什么事\"之前应先调用。")]
    public async Task<string> ListAsync(
        [Description("是否包含已暂停提醒的待办，默认 false")] bool includeDisabled = false,
        [Description("返回条数上限，默认 50，最大 200")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var items = await todos.ListAsync(includeDisabled, cancellationToken);
        var take = Math.Clamp(limit, 1, 200);
        var page = items.Take(take).ToList();

        return JsonSerializer.Serialize(new
        {
            count = page.Count,
            total = items.Count,
            truncated = items.Count > page.Count,
            todos = page.Select(Project)
        }, JsonOptions);
    }

    /// <summary>
    /// 新建一条待办。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <param name="eventTime">事项时刻，24 小时制 <c>HH:mm</c>。</param>
    /// <param name="date">一次性待办的日期 <c>yyyy-MM-dd</c>；循环待办留空。</param>
    /// <param name="repeatMode"><c>none</c> / <c>daily</c> / <c>weekly</c>，默认 <c>none</c>。</param>
    /// <param name="weekdays">自定义周几，ISO 星期（周一=1…周日=7）；仅 <c>weekly</c> 需要。</param>
    /// <param name="leadMinutes">提前量（分钟），默认 10。</param>
    /// <param name="notes">备注。</param>
    /// <param name="muted">是否静音（仍然推进提醒时间，只是不弹）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>新建后的待办，或带 <c>error</c> 的对象。</returns>
    [McpServerTool(Name = "todo_create")]
    [Description("新建一条待办并自动算出下次提醒时间（写操作）。课程表请用 repeatMode=weekly 并给出 weekdays；一次性事情用 repeatMode=none 并给出 date。")]
    public async Task<string> CreateAsync(
        [Description("待办标题，例如「英语课」")] string title,
        [Description("事项时刻，24 小时制 HH:mm，例如 08:20")] string eventTime,
        [Description("一次性待办的日期 yyyy-MM-dd；循环待办留空")] string? date = null,
        [Description("重复方式：none / daily / weekly，默认 none")] string? repeatMode = null,
        [Description("自定义周几（仅 weekly 需要），ISO 星期：周一=1…周日=7")] int[]? weekdays = null,
        [Description("提前提醒分钟数，默认 10")] int? leadMinutes = null,
        [Description("备注，可留空")] string? notes = null,
        [Description("是否静音，默认 false")] bool? muted = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var command = new CreateTodoCommand(
                title,
                notes,
                ParseTime(eventTime, "eventTime"),
                null,
                leadMinutes ?? 10,
                ParseDate(date),
                string.IsNullOrWhiteSpace(repeatMode) ? TodoRepeatModes.None : repeatMode,
                weekdays,
                muted ?? false,
                0,
                // 来源标记为 Ai：这条是外部智能体代建的，回头看"AI 建的待办质量"时要用到。
                TodoSources.Ai);

            return JsonSerializer.Serialize(Project(await todos.CreateAsync(command, cancellationToken)), JsonOptions);
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            return Error(ex.Message);
        }
    }

    /// <summary>
    /// 部分更新一条待办：只改调用方明确给出的字段。
    /// </summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="title">新标题；留空表示不改。</param>
    /// <param name="eventTime">新时刻；留空表示不改。</param>
    /// <param name="date">新日期；<c>"-"</c> 表示清空（改回循环待办）。</param>
    /// <param name="repeatMode">新重复方式；留空表示不改。</param>
    /// <param name="weekdays">新星期集合；给空数组表示清空。</param>
    /// <param name="leadMinutes">新提前量；留空表示不改。</param>
    /// <param name="notes">新备注；<c>"-"</c> 表示清空。</param>
    /// <param name="muted">新静音状态；留空表示不改。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>更新后的待办，或带 <c>error</c> 的对象。</returns>
    [McpServerTool(Name = "todo_update")]
    [Description("修改一条待办（写操作），只改传了值的字段。要把日期或备注清空，请显式传 \"-\"。")]
    public async Task<string> UpdateAsync(
        [Description("待办 ID")] string todoId,
        [Description("新标题；留空表示不改")] string? title = null,
        [Description("新时刻 HH:mm；留空表示不改")] string? eventTime = null,
        [Description("新日期 yyyy-MM-dd；传 \"-\" 表示清空")] string? date = null,
        [Description("新重复方式：none / daily / weekly；留空表示不改")] string? repeatMode = null,
        [Description("新星期集合（ISO，周一=1）；给空数组表示清空")] int[]? weekdays = null,
        [Description("新提前量（分钟）；留空表示不改")] int? leadMinutes = null,
        [Description("新备注；传 \"-\" 表示清空")] string? notes = null,
        [Description("新静音状态；留空表示不改")] bool? muted = null,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(todoId, out var id)) return Error("todoId 不是有效的 GUID。");

        try
        {
            var current = await todos.GetAsync(id, cancellationToken);

            var command = new UpdateTodoCommand(
                string.IsNullOrWhiteSpace(title) ? current.Title : title,
                notes is null ? current.Notes : Clearable(notes),
                eventTime is null ? ParseTime(current.EventTime, "eventTime") : ParseTime(eventTime, "eventTime"),
                current.EndTime is null ? null : ParseTime(current.EndTime, "endTime"),
                leadMinutes ?? current.LeadMinutes,
                date is null ? ParseDate(current.StartDate) : ParseDate(Clearable(date)),
                string.IsNullOrWhiteSpace(repeatMode) ? current.RepeatMode : repeatMode,
                weekdays ?? current.Weekdays,
                muted ?? current.Muted,
                current.Priority);

            return JsonSerializer.Serialize(Project(await todos.UpdateAsync(id, command, cancellationToken)), JsonOptions);
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            return Error(ex.Message);
        }
    }

    /// <summary>
    /// 延后一条待办的提醒。到点弹出后用户说"十分钟后再说"时用这个，比改时间更贴近原意。
    /// </summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="minutes">延后分钟数，1–1440。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>延后后的待办，或带 <c>error</c> 的对象。</returns>
    [McpServerTool(Name = "todo_snooze")]
    [Description("把一条待办的提醒延后若干分钟（写操作）。注意它改的是「下次提醒时刻」，不改变事项本身的开始时间。")]
    public async Task<string> SnoozeAsync(
        [Description("待办 ID")] string todoId,
        [Description("延后分钟数，1-1440，默认 10")] int minutes = 10,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(todoId, out var id)) return Error("todoId 不是有效的 GUID。");

        try
        {
            return JsonSerializer.Serialize(Project(await todos.SnoozeAsync(id, minutes, cancellationToken)), JsonOptions);
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            return Error(ex.Message);
        }
    }

    /// <summary>
    /// 对外投影：把 DTO 压成一张外部 Agent 真正用得上的窄表。
    ///
    /// <para>
    /// 刻意不直接序列化 <see cref="TodoDto"/>：那里的 <c>CreatedAt</c>/<c>UpdatedAt</c>
    /// 对外部 Agent 没有意义，但会稳定占据 token；而 <c>remindTime</c> 是它最需要的一个
    /// ——"什么时候会响"不该让模型自己减。
    /// </para>
    /// </summary>
    /// <param name="todo">待办 DTO。</param>
    /// <returns>匿名投影。</returns>
    private static object Project(TodoDto todo) => new
    {
        id = todo.Id,
        todo.Title,
        todo.Notes,
        todo.EventTime,
        todo.EndTime,
        todo.LeadMinutes,
        todo.RemindTime,
        todo.StartDate,
        todo.RepeatMode,
        todo.Weekdays,
        todo.NextRemindAt,
        todo.CompletedToday,
        todo.Enabled,
        todo.Muted,
        todo.Source
    };

    /// <summary>
    /// 只有「用户输入有问题」才翻译成 error 字段；其余异常（数据库断了、取消）必须往上抛，
    /// 否则一次连接故障会被伪装成"你的标题不合法"。
    /// </summary>
    /// <param name="exception">捕获到的异常。</param>
    /// <returns>是否属于用户可修正的错误。</returns>
    private static bool IsUserError(Exception exception) =>
        exception is TodoValidationException or TodoNotFoundException;

    /// <summary>把 <c>"-"</c> 解释成"清空"；其余原样返回（含空串）。</summary>
    /// <param name="value">调用方传入的文本。</param>
    /// <returns>清空时为 null，否则为原值。</returns>
    private static string? Clearable(string value) =>
        string.Equals(value.Trim(), "-", StringComparison.Ordinal) ? null : value;

    /// <summary>解析 <c>HH:mm</c>；比业务层宽松一点（接受 <c>H:mm</c>，模型常省前导零）。</summary>
    /// <param name="value">时刻文本。</param>
    /// <param name="field">字段名，用于错误信息。</param>
    /// <returns>时刻。</returns>
    /// <exception cref="TodoValidationException">格式非法时抛出。</exception>
    private static TimeOnly ParseTime(string? value, string field)
    {
        var text = (value ?? string.Empty).Trim();
        foreach (var format in new[] { TimeFormat, "H:mm", "HH:mm:ss", "H:mm:ss" })
        {
            if (TimeOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return parsed;
        }

        throw new TodoValidationException($"{field} 必须使用 24 小时制 HH:mm 格式，例如 08:20。");
    }

    /// <summary>解析 <c>yyyy-MM-dd</c>；空或 <c>"-"</c> 返回 null。</summary>
    /// <param name="value">日期文本。</param>
    /// <returns>日期或 null。</returns>
    /// <exception cref="TodoValidationException">格式非法时抛出。</exception>
    private static DateOnly? ParseDate(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0 || text == "-") return null;

        foreach (var format in new[] { DateFormat, "yyyy/M/d", "yyyy-M-d" })
        {
            if (DateOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return parsed;
        }

        throw new TodoValidationException($"日期必须使用 yyyy-MM-dd 格式，例如 2026-11-25。");
    }

    /// <summary>统一的错误返回形状。</summary>
    /// <param name="message">面向用户的中文说明。</param>
    /// <returns>JSON 文本。</returns>
    private static string Error(string message) =>
        JsonSerializer.Serialize(new { error = message }, JsonOptions);
}
