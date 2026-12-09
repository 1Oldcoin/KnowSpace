namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 一条「已经到点、并且由本进程抢到投递权」的提醒。
///
/// <para>
/// 它<b>不是</b>待办的快照：待办随后可能被改标题、被关闭，而已经响过的提醒应当保持当时的样子。
/// 因此这里把响铃需要的字段全部复制出来，投递链路不再回查数据库。
/// </para>
/// </summary>
/// <param name="Id">待办 ID。</param>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注。</param>
/// <param name="EventTime">事项墙钟时刻，<c>HH:mm</c>。</param>
/// <param name="EndTime">结束时刻，<c>HH:mm</c>；可空。</param>
/// <param name="Occurrence">本次响铃对应的提醒时刻（UTC）。</param>
/// <param name="Priority">优先级，供壳层决定通知排序。</param>
public sealed record TodoReminderNotice(
    Guid Id,
    string Title,
    string? Notes,
    string EventTime,
    string? EndTime,
    DateTimeOffset Occurrence,
    int Priority);
