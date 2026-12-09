using MyFirstMafAgent.Api.Application.Common;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>批量创建时的一条输入。与 <see cref="CreateTodoCommand"/> 同形，但允许逐条失败。</summary>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注，可空。</param>
/// <param name="EventTime">事项墙钟时刻。</param>
/// <param name="EndTime">可选的结束时刻。</param>
/// <param name="LeadMinutes">提前量（分钟）。</param>
/// <param name="StartDate">一次性待办的日期；循环待办传 null。</param>
/// <param name="RepeatMode">重复模式。</param>
/// <param name="Weekdays">ISO 星期集合。</param>
/// <param name="Muted">是否静音。</param>
/// <param name="Priority">优先级。</param>
public sealed record TodoBatchItem(
    string Title,
    string? Notes,
    TimeOnly EventTime,
    TimeOnly? EndTime,
    int LeadMinutes = 10,
    DateOnly? StartDate = null,
    string? RepeatMode = TodoRepeatModes.None,
    IReadOnlyList<int>? Weekdays = null,
    bool Muted = false,
    int Priority = 0);

/// <summary>
/// 批量创建的一条入参：要么是待构造的合法条目，要么是契约层就已经失败的条目。
///
/// <para>
/// 之所以把"失败"也做成入参而不是在契约层直接抛异常：用户确认的一批里如果第 3 条格式错了，
/// 剩下 7 条必须照常建，界面还需要知道第 3 条为什么不建。<see cref="Error"/> 非空即跳过。
/// </para>
/// </summary>
/// <param name="Item">合法条目；为 null 时 <paramref name="Error"/> 必非空。</param>
/// <param name="Error">契约层给出的失败原因。</param>
/// <param name="Title">原样标题，用于错误信息回显。</param>
public sealed record TodoBatchEntry(TodoBatchItem? Item, string? Error, string? Title);

/// <summary>
/// 批量创建待办（AI 草稿确认后落库的第二步）。
///
/// <para>
/// 两个必须守住的语义：
/// </para>
/// <list type="number">
///   <item><b>逐条容错</b>：用户一次确认了 8 条，第 3 条时间写错时不能把整批退回。
///   所以在这里<b>先</b>逐条构造 <see cref="TodoItem"/>，把失败项收进 <c>Skipped</c>，
///   再把剩下的合法项一次性交给仓储。</item>
///   <item><b>幂等</b>：桌面端连点两下、前端重试、SSE 重连，都可能把同一个
///   <c>clientBatchId</c> 提交两次。批次号由仓储层用主键冲突去重，这里只负责把
///   「重放」与「同一批正在写」区分开。</item>
/// </list>
/// </summary>
/// <param name="repository">待办仓储。</param>
/// <param name="zone">用于把墙钟换算成瞬时的时区；默认本机。</param>
/// <param name="now">时钟。</param>
/// <param name="signal">变更信号：批量写入后叫醒调度器，否则新待办要等下一轮轮询才提醒。</param>
public sealed class TodoBatchService(
    ITodoRepository repository,
    TimeZoneInfo? zone = null,
    TimeProvider? now = null,
    TodoReminderSignal? signal = null)
{
    /// <summary>一批的上限。再多就不是"确认草稿"而是导入了。</summary>
    public const int MaxBatchSize = 200;

    /// <summary>
    /// 创建一批待办。
    /// </summary>
    /// <param name="entries">待创建条目；允许含已在契约层失败的项。</param>
    /// <param name="clientBatchId">客户端批次号；为空则本次不做幂等保护。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已创建待办与被跳过条目。</returns>
    /// <exception cref="TodoValidationException">整批为空、超长，或所有条目都不合法时抛出。</exception>
    /// <exception cref="ConflictException">同一批次号正在被另一个请求写入时抛出。</exception>
    public async Task<TodoBatchResult> CreateAsync(
        IReadOnlyList<TodoBatchEntry>? entries,
        Guid? clientBatchId,
        CancellationToken cancellationToken)
    {
        if (entries is null || entries.Count == 0)
            throw new TodoValidationException("没有要创建的待办。");
        if (entries.Count > MaxBatchSize)
            throw new TodoValidationException($"一次最多创建 {MaxBatchSize} 条，当前 {entries.Count} 条。");

        var zoneInfo = zone ?? TimeZoneInfo.Local;
        var moment = (now ?? TimeProvider.System).GetUtcNow();

        var built = new List<TodoItem>(entries.Count);
        var skipped = new List<TodoBatchSkip>();

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];

            if (entry.Item is null)
            {
                skipped.Add(new TodoBatchSkip(index, entry.Title ?? string.Empty, entry.Error ?? "内容不完整。"));
                continue;
            }

            var item = entry.Item;
            try
            {
                built.Add(TodoItem.Create(
                    item.Title,
                    item.Notes,
                    item.EventTime,
                    item.EndTime,
                    item.LeadMinutes,
                    item.StartDate,
                    item.RepeatMode,
                    item.Weekdays,
                    item.Muted,
                    item.Priority,
                    // 来源固定标记为 ai：回头能统计"AI 建的待办后来被改得多不多"。
                    source: TodoSources.Ai,
                    zoneInfo,
                    moment));
            }
            catch (TodoValidationException ex)
            {
                skipped.Add(new TodoBatchSkip(index, item.Title ?? string.Empty, ex.Message));
            }
        }

        if (built.Count == 0)
            throw new TodoValidationException(skipped.Count > 0 ? skipped[0].Reason : "没有可创建的待办。");

        // 没给批次号就临时生成一个：仓储层仍然按"抢主键"的方式写，
        // 这样批量插入走的是同一条代码路径，不会出现两套事务分支。
        var batchId = clientBatchId ?? Guid.NewGuid();
        var added = await repository.AddBatchAsync(batchId, built, cancellationToken);

        if (!added.Created && added.TodoIds.Count == 0)
            throw new ConflictException("这批待办正在创建中，请稍后刷新列表。");

        signal?.Pulse();

        var created = await LoadCreatedAsync(added.TodoIds, cancellationToken);
        return new TodoBatchResult(added.Created, created, skipped);
    }

    /// <summary>
    /// 按 ID 读回落库结果。
    ///
    /// <para>
    /// 幂等重放时这些行是<b>上一次</b>事务写的，内存里的 <see cref="TodoItem"/> 已经是旧对象，
    /// 所以统一按 ID 重读，保证「重放」与「首次」返回的 JSON 完全一致。
    /// </para>
    /// </summary>
    /// <param name="ids">待办 ID，按创建顺序。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>DTO 列表；读不到的 ID 直接跳过（例如用户抢在响应前删掉了）。</returns>
    private async Task<IReadOnlyList<TodoDto>> LoadCreatedAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken)
    {
        var zoneInfo = zone ?? TimeZoneInfo.Local;
        var moment = (now ?? TimeProvider.System).GetUtcNow();

        var results = new List<TodoDto>(ids.Count);
        foreach (var id in ids)
        {
            var item = await repository.GetAsync(id, cancellationToken);
            if (item is not null) results.Add(TodoDto.FromDomain(item, zoneInfo, moment));
        }

        return results;
    }
}
