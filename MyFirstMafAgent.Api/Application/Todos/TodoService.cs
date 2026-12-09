using MyFirstMafAgent.Api.Application.Common;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>新建待办的命令。</summary>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注，可空。</param>
/// <param name="EventTime">事项墙钟时刻。</param>
/// <param name="EndTime">可选的结束时刻，仅展示。</param>
/// <param name="LeadMinutes">提前量（分钟），默认 10。</param>
/// <param name="StartDate">一次性待办的日期；循环待办传 null。</param>
/// <param name="RepeatMode">重复模式，默认不重复。</param>
/// <param name="Weekdays">自定义周几的 ISO 星期集合。</param>
/// <param name="Muted">是否静音。</param>
/// <param name="Priority">优先级。</param>
/// <param name="Source">来源；手工新建传 null。</param>
public sealed record CreateTodoCommand(
    string Title,
    string? Notes,
    TimeOnly EventTime,
    TimeOnly? EndTime,
    int LeadMinutes = 10,
    DateOnly? StartDate = null,
    string? RepeatMode = TodoRepeatModes.None,
    IReadOnlyList<int>? Weekdays = null,
    bool Muted = false,
    int Priority = 0,
    string? Source = null);

/// <summary>修改待办的命令（来源不随编辑变化）。</summary>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注，可空。</param>
/// <param name="EventTime">事项墙钟时刻。</param>
/// <param name="EndTime">可选的结束时刻，仅展示。</param>
/// <param name="LeadMinutes">提前量（分钟）。</param>
/// <param name="StartDate">一次性待办的日期；循环待办传 null。</param>
/// <param name="RepeatMode">重复模式。</param>
/// <param name="Weekdays">自定义周几的 ISO 星期集合。</param>
/// <param name="Muted">是否静音。</param>
/// <param name="Priority">优先级。</param>
public sealed record UpdateTodoCommand(
    string Title,
    string? Notes,
    TimeOnly EventTime,
    TimeOnly? EndTime,
    int LeadMinutes,
    DateOnly? StartDate,
    string? RepeatMode,
    IReadOnlyList<int>? Weekdays,
    bool Muted,
    int Priority);

/// <summary>
/// 待办的对外形状。
///
/// <para>
/// 时刻与日期用字符串往返（<c>HH:mm</c> / <c>yyyy-MM-dd</c>），与存储层保持一致：
/// 前端本来就是按这两个格式填的，用 <see cref="TimeOnly"/> 序列化反而会多出一层
/// <c>"08:20:00"</c> 的尾随零需要前端裁剪。
/// </para>
/// </summary>
/// <param name="Id">主键。</param>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注。</param>
/// <param name="EventTime">事项墙钟时刻，<c>HH:mm</c>。</param>
/// <param name="EndTime">结束时刻，<c>HH:mm</c>；可空。</param>
/// <param name="LeadMinutes">提前量（分钟）。</param>
/// <param name="RemindTime">由提前量推出的提醒时刻，<c>HH:mm</c>；界面直接显示它，避免前端重复算。</param>
/// <param name="StartDate">一次性待办日期，<c>yyyy-MM-dd</c>；可空。</param>
/// <param name="RepeatMode">重复模式。</param>
/// <param name="Weekdays">ISO 星期集合。</param>
/// <param name="NextRemindAt">下一次提醒的瞬时；null 表示不会再提醒。</param>
/// <param name="LastFiredAt">上次响铃时刻。</param>
/// <param name="CompletedToday">循环待办今天是否已完成。</param>
/// <param name="Enabled">提醒开关。</param>
/// <param name="Muted">是否静音。</param>
/// <param name="Priority">优先级。</param>
/// <param name="Source">来源。</param>
/// <param name="CreatedAt">创建时刻。</param>
/// <param name="UpdatedAt">最后修改时刻。</param>
public sealed record TodoDto(
    Guid Id,
    string Title,
    string? Notes,
    string EventTime,
    string? EndTime,
    int LeadMinutes,
    string RemindTime,
    string? StartDate,
    string RepeatMode,
    IReadOnlyList<int> Weekdays,
    DateTimeOffset? NextRemindAt,
    DateTimeOffset? LastFiredAt,
    bool CompletedToday,
    bool Enabled,
    bool Muted,
    int Priority,
    string Source,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>把领域对象投影成 DTO。<c>CompletedToday</c> 需要「今天」，所以必须传入时区与当前时刻。</summary>
    /// <param name="item">待办聚合。</param>
    /// <param name="zone">用于确定「今天」的时区。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>对外 DTO。</returns>
    public static TodoDto FromDomain(TodoItem item, TimeZoneInfo zone, DateTimeOffset now) => new(
        item.Id,
        item.Title,
        item.Notes,
        item.EventTime.ToString("HH:mm"),
        item.EndTime?.ToString("HH:mm"),
        item.LeadMinutes,
        item.EventTime.AddMinutes(-item.LeadMinutes).ToString("HH:mm"),
        item.StartDate?.ToString("yyyy-MM-dd"),
        item.RepeatMode,
        item.Weekdays,
        item.NextRemindAt,
        item.LastFiredAt,
        item.IsCompletedToday(zone, now),
        item.Enabled,
        item.Muted,
        item.Priority,
        item.Source,
        item.CreatedAt,
        item.UpdatedAt);
}

/// <summary>待办不存在。</summary>
/// <param name="todoId">待办 ID。</param>
public sealed class TodoNotFoundException(Guid todoId) : NotFoundException($"待办 {todoId} 不存在。")
{
    /// <summary>缺失的待办 ID。</summary>
    public Guid TodoId { get; } = todoId;
}

/// <summary>
/// 待办应用服务：编排领域规则与仓储，不包含持久化细节。
///
/// <para>
/// 时区与时钟都可注入（默认本机 + 系统时钟）：判断「今天是否已完成」和「下一次提醒」都依赖它们，
/// 写死会让单测只能靠真实时间等待。
/// </para>
/// </summary>
/// <param name="repository">仓储端口。</param>
/// <param name="timeZone">用于把墙钟换算成瞬时的时区；默认本机时区。</param>
/// <param name="timeProvider">时钟；默认系统时钟。</param>
/// <param name="signal">调度器的「立即重算」信号；未接入调度器时为 null。</param>
public sealed class TodoService(
    ITodoRepository repository,
    TimeZoneInfo? timeZone = null,
    TimeProvider? timeProvider = null,
    TodoReminderSignal? signal = null)
{
    private readonly TimeZoneInfo zone = timeZone ?? TimeZoneInfo.Local;
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    /// <summary>列出待办。</summary>
    /// <param name="includeDisabled">是否包含已关闭提醒的待办。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>按下次提醒时刻升序的待办列表。</returns>
    public async Task<IReadOnlyList<TodoDto>> ListAsync(bool includeDisabled, CancellationToken cancellationToken)
    {
        var items = await repository.ListAsync(new TodoQuery(includeDisabled), cancellationToken);
        var now = time.GetUtcNow();
        return items.Select(item => TodoDto.FromDomain(item, zone, now)).ToList();
    }

    /// <summary>
    /// 读取单条待办。
    ///
    /// <para>
    /// MCP 的「部分更新」需要先拿到现状再合并：外部 Agent 说"把那条提前量改成 30 分钟"时，
    /// 不该要求它把标题、星期、日期一并重发一遍——重发就意味着它可能用旧值覆盖掉用户刚改的东西。
    /// </para>
    /// </summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>待办 DTO。</returns>
    /// <exception cref="TodoNotFoundException">待办不存在时抛出。</exception>
    public async Task<TodoDto> GetAsync(Guid todoId, CancellationToken cancellationToken)
    {
        var item = await LoadAsync(todoId, cancellationToken);
        return TodoDto.FromDomain(item, zone, time.GetUtcNow());
    }

    /// <summary>新建待办。</summary>
    /// <param name="command">新建命令。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>新建后的待办。</returns>
    /// <exception cref="TodoValidationException">输入不满足业务约束时抛出。</exception>
    public async Task<TodoDto> CreateAsync(CreateTodoCommand command, CancellationToken cancellationToken)
    {        var now = time.GetUtcNow();
        var item = TodoItem.Create(
            command.Title,
            command.Notes,
            command.EventTime,
            command.EndTime,
            command.LeadMinutes,
            command.StartDate,
            command.RepeatMode,
            command.Weekdays,
            command.Muted,
            command.Priority,
            command.Source,
            zone,
            now);

        await repository.AddAsync(item, cancellationToken);
        signal?.Pulse();
        return TodoDto.FromDomain(item, zone, now);
    }

    /// <summary>修改待办。</summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="command">修改命令。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>修改后的待办。</returns>
    /// <exception cref="TodoNotFoundException">待办不存在时抛出。</exception>
    /// <exception cref="TodoValidationException">输入不满足业务约束时抛出。</exception>
    public async Task<TodoDto> UpdateAsync(Guid todoId, UpdateTodoCommand command, CancellationToken cancellationToken)
    {
        var item = await LoadAsync(todoId, cancellationToken);
        var now = time.GetUtcNow();

        item.Update(
            command.Title,
            command.Notes,
            command.EventTime,
            command.EndTime,
            command.LeadMinutes,
            command.StartDate,
            command.RepeatMode,
            command.Weekdays,
            command.Muted,
            command.Priority,
            zone,
            now);

        await repository.UpdateAsync(item, cancellationToken);
        signal?.Pulse();
        return TodoDto.FromDomain(item, zone, now);
    }

    /// <summary>删除待办。</summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="TodoNotFoundException">待办不存在时抛出。</exception>
    public async Task DeleteAsync(Guid todoId, CancellationToken cancellationToken)
    {
        if (!await repository.DeleteAsync(todoId, cancellationToken))
            throw new TodoNotFoundException(todoId);

        signal?.Pulse();
    }

    /// <summary>
    /// 打开或关闭提醒。
    ///
    /// <para>
    /// 单独一个入口而不是走 <see cref="UpdateAsync"/>：界面上那是个开关，
    /// 让前端为了切换一个布尔值把整条待办重发一遍，容易出现「前端手里的旧值覆盖后端」。
    /// </para>
    /// </summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="enabled">目标状态。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>切换后的待办。</returns>
    /// <exception cref="TodoNotFoundException">待办不存在时抛出。</exception>
    public async Task<TodoDto> SetEnabledAsync(Guid todoId, bool enabled, CancellationToken cancellationToken)
    {
        var item = await LoadAsync(todoId, cancellationToken);
        var now = time.GetUtcNow();

        item.SetEnabled(enabled, zone, now);
        await repository.UpdateAsync(item, cancellationToken);
        signal?.Pulse();
        return TodoDto.FromDomain(item, zone, now);
    }

    /// <summary>
    /// 标记完成。循环待办只算今天这一次，明天照常提醒。
    /// </summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>完成后的待办。</returns>
    /// <exception cref="TodoNotFoundException">待办不存在时抛出。</exception>
    public async Task<TodoDto> CompleteAsync(Guid todoId, CancellationToken cancellationToken)
    {
        var item = await LoadAsync(todoId, cancellationToken);
        var now = time.GetUtcNow();

        item.Complete(now);
        await repository.UpdateAsync(item, cancellationToken);
        signal?.Pulse();
        return TodoDto.FromDomain(item, zone, now);
    }

    /// <summary>延后提醒。</summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="minutes">延后分钟数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>延后后的待办。</returns>
    /// <exception cref="TodoNotFoundException">待办不存在时抛出。</exception>
    /// <exception cref="TodoValidationException">分钟数越界时抛出。</exception>
    public async Task<TodoDto> SnoozeAsync(Guid todoId, int minutes, CancellationToken cancellationToken)
    {
        var item = await LoadAsync(todoId, cancellationToken);
        var now = time.GetUtcNow();

        item.Snooze(minutes, now);
        await repository.UpdateAsync(item, cancellationToken);
        signal?.Pulse();
        return TodoDto.FromDomain(item, zone, now);
    }

    /// <summary>读取一条待办；不存在时抛 <see cref="TodoNotFoundException"/>。</summary>
    /// <param name="todoId">待办 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>领域聚合。</returns>
    private async Task<TodoItem> LoadAsync(Guid todoId, CancellationToken cancellationToken) =>
        await repository.GetAsync(todoId, cancellationToken) ?? throw new TodoNotFoundException(todoId);

    /// <summary>
    /// 导出待办。
    ///
    /// <para>
    /// 放在服务层而不是端点里直接取仓储：导出要用到「时区」与「现在」两个东西来把
    /// <c>next_remind_at</c> 渲染成本地时间，这两个依赖已经在这里配好了，
    /// 在端点里再取一次就有两份口径，早晚会不一致。
    /// </para>
    /// </summary>
    /// <param name="format"><c>md</c> 或 <c>csv</c>；非法值按 <c>md</c> 处理。</param>
    /// <param name="includeDisabled">是否包含已暂停提醒的待办。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>导出产物（字节 + 文件名 + 条数）。</returns>
    public async Task<TodoExport> ExportAsync(string? format, bool includeDisabled, CancellationToken cancellationToken)
    {
        var items = await repository.ListAsync(new TodoQuery(includeDisabled), cancellationToken);
        return TodoExportFormatter.Format(items, format, zone, time.GetUtcNow());
    }
}
