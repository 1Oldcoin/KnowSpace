using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 「到点提醒」的推进器：把已经到点的待办逐条原子推进，并把抢到的提醒投递给订阅者。
///
/// <para>
/// 单独抽出来而不是塞进 <see cref="TodoReminderScheduler"/>：常驻循环很难写确定性单测，
/// 而这里的推进逻辑可以用假仓储 + 假时钟完全钉住（CAS 语义、muted 语义、一次性待办穷尽）。
/// </para>
/// </summary>
/// <param name="repository">仓储端口。</param>
/// <param name="stream">提醒广播器。</param>
/// <param name="timeZone">墙钟换算用的时区；默认本机。</param>
/// <param name="timeProvider">时钟；默认系统时钟。</param>
public sealed class TodoReminderProcessor(
    ITodoRepository repository,
    TodoReminderStream stream,
    TimeZoneInfo? timeZone = null,
    TimeProvider? timeProvider = null)
{
    /// <summary>单次追赶的最大条数：超出的靠「循环再查一次」接上，不写第二套分页。</summary>
    private const int CatchUpLimit = 500;

    /// <summary>墙钟换算用的时区。</summary>
    private readonly TimeZoneInfo zone = timeZone ?? TimeZoneInfo.Local;

    /// <summary>时钟。</summary>
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    /// <summary>当前 UTC 时刻。</summary>
    public DateTimeOffset Now => time.GetUtcNow();

    /// <summary>
    /// 把当前所有已到点的待办推进一轮，返回本轮抢到投递权的提醒（已静音的不会出现）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本轮需要弹出的提醒，按查询顺序（提醒时刻升序）。</returns>
    public async Task<IReadOnlyList<TodoReminderNotice>> CatchUpAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var due = await repository.ListDueAsync(now, CatchUpLimit, cancellationToken);
        if (due.Count == 0) return Array.Empty<TodoReminderNotice>();

        var notices = new List<TodoReminderNotice>(due.Count);
        foreach (var item in due)
        {
            var notice = await AdvanceAsync(item, now, cancellationToken);
            if (notice is not null) notices.Add(notice);
        }

        return notices;
    }

    /// <summary>
    /// 读出一条待办的「下一次提醒」并原子推进；抢不到（并发 / 重复触发）返回 null。
    /// </summary>
    /// <param name="item">已到点的待办。</param>
    /// <param name="now">当前 UTC 时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>抢到且未静音时返回提醒；否则 null。</returns>
    private async Task<TodoReminderNotice?> AdvanceAsync(TodoItem item, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (item.NextRemindAt is not { } occurrence) return null;

        // 从「本次提醒之后」找下一次：一次性待办找不到候选 → null，表示以后不再响。
        // 用 occurrence + 1 秒而不是 now：追赶时 now 可能已经远离 occurrence，
        // 以 now 为基准会跳过本该提醒的中间那一次（例如睡了三天后只响一次）。
        var next = TodoOccurrenceCalculator.NextOccurrence(
            item.StartDate,
            item.RepeatMode,
            item.Weekdays,
            item.EventTime,
            item.LeadMinutes,
            zone,
            occurrence.ToUniversalTime().AddSeconds(1));

        if (!await repository.TryAdvanceAsync(item.Id, occurrence, next, now, cancellationToken))
            return null; // 已被别处推进：本次不投递，避免重复打扰

        if (item.Muted) return null; // 静音只影响投递，不影响推进

        var notice = new TodoReminderNotice(
            item.Id,
            item.Title,
            item.Notes,
            item.EventTime.ToString("HH:mm"),
            item.EndTime?.ToString("HH:mm"),
            occurrence,
            item.Priority);

        stream.Publish(notice);
        return notice;
    }

    /// <summary>
    /// 下一次需要醒来的时刻（已启用待办里最早的 <c>next_remind_at</c>）；没有待提醒时返回 null。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>下一次提醒时刻；没有则 null。</returns>
    public async Task<DateTimeOffset?> NextWakeAsync(CancellationToken cancellationToken)
    {
        var upcoming = await repository.ListScheduledAsync(1, cancellationToken);
        return upcoming.Count == 0 ? null : upcoming[0].NextRemindAt;
    }

    /// <summary>
    /// 「下一次唤醒」摘要，供桌面壳注册 / 删除 Windows 计划任务。
    ///
    /// <para>
    /// 条数上限与调度器一致（500）：个人待办远达不到，超出部分也不影响
    /// <see cref="TodoNextWakeDto.NextAt"/> 的正确性——壳层只关心最早的那一条。
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>下一次提醒时刻与条数。</returns>
    public async Task<TodoNextWakeDto> NextWakeSummaryAsync(CancellationToken cancellationToken)
    {
        var scheduled = await repository.ListScheduledAsync(CatchUpLimit, cancellationToken);
        return scheduled.Count == 0
            ? new TodoNextWakeDto(null, 0)
            : new TodoNextWakeDto(scheduled[0].NextRemindAt, scheduled.Count);
    }
}
