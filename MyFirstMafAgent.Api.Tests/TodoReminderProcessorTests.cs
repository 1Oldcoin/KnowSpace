using MyFirstMafAgent.Api.Application.Todos;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 提醒推进器（<see cref="TodoReminderProcessor"/>）的确定性回归测试。
///
/// <para>
/// 这里钉的是<b>四条不能回退的语义</b>，每一条都在真实环境里出过或差点出过问题：
/// </para>
/// <list type="number">
///   <item><b>CAS 失败不投递</b>：多个执行者同时到点，只有一个能响，其余必须静默。</item>
///   <item><b>静音只影响投递</b>：静音的待办照样推进 <c>next_remind_at</c>，
///   否则用户取消静音后会被堆积的历史提醒一次炸出来。</item>
///   <item><b>一次性待办穷尽后没有下一次</b>（<c>next = null</c>），不能算成"明天再说"。</item>
///   <item><b>循环待办推进到下一次</b>，且以 <c>occurrence + 1s</c> 而不是 <c>now</c> 为基准：
///   睡三天后追赶时，<c>now</c> 已经在很后面，用它做基准会跳过本该响的中间那几次。</item>
/// </list>
///
/// <para>
/// 全部用假仓储 + 手写时区/时钟，不碰数据库，也不需要 <c>Microsoft.Extensions.TimeProvider.Testing</c>。
/// </para>
/// </summary>
public sealed class TodoReminderProcessorTests
{
    /// <summary>固定 UTC+8、无夏令时，避免用例随运行环境漂移。</summary>
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("todo-test", TimeSpan.FromHours(8), "todo-test", "todo-test");

    /// <summary>「现在」= 2026-11-22 09:05（UTC+8），即 01:05Z。</summary>
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 1, 5, 0, TimeSpan.Zero);

    [Fact]
    public async Task CatchUp_publishes_a_notice_and_delivers_it_to_subscribers()
    {
        var item = OneOff(eventTime: new TimeOnly(9, 0), occurrence: Now.AddMinutes(-5));
        var repository = new FakeRepository(item);
        var stream = new TodoReminderStream();
        await using var subscription = stream.Subscribe();
        var processor = new TodoReminderProcessor(repository, stream, Zone, new FakeTime(Now));

        var notices = await processor.CatchUpAsync(CancellationToken.None);

        var notice = Assert.Single(notices);
        Assert.Equal(item.Id, notice.Id);
        Assert.Equal("09:00", notice.EventTime);

        // 投递链路必须真的收到：只返回数组而不 Publish，会让桌面壳收不到任何东西。
        Assert.True(subscription.Reader.TryRead(out var delivered));
        Assert.Equal(item.Id, delivered!.Id);
    }

    [Fact]
    public async Task CatchUp_is_silent_when_the_cas_is_lost()
    {
        var item = OneOff(eventTime: new TimeOnly(9, 0), occurrence: Now.AddMinutes(-5));
        var repository = new FakeRepository(item) { AdvanceWins = false };
        var stream = new TodoReminderStream();
        await using var subscription = stream.Subscribe();
        var processor = new TodoReminderProcessor(repository, stream, Zone, new FakeTime(Now));

        var notices = await processor.CatchUpAsync(CancellationToken.None);

        Assert.Empty(notices);
        Assert.False(subscription.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_muted_todo_is_advanced_but_never_delivered()
    {
        var item = OneOff(eventTime: new TimeOnly(9, 0), occurrence: Now.AddMinutes(-5), muted: true);
        var repository = new FakeRepository(item);
        var processor = new TodoReminderProcessor(repository, new TodoReminderStream(), Zone, new FakeTime(Now));

        var notices = await processor.CatchUpAsync(CancellationToken.None);

        Assert.Empty(notices);

        // 推进必须发生：静音只影响"弹不弹"，不影响"有没有过去"。
        Assert.Equal(1, repository.AdvanceCalls);
        Assert.NotNull(repository.LastFiredAt);
    }

    [Fact]
    public async Task A_daily_todo_advances_exactly_one_occurrence_not_straight_to_now()
    {
        // 睡了两天才起来：上一次提醒点是两天前的 08:50（UTC+8），即 00:50Z。
        var occurrence = new DateTimeOffset(2026, 11, 20, 0, 50, 0, TimeSpan.Zero);
        var item = Daily(eventTime: new TimeOnly(9, 0), occurrence: occurrence);
        var repository = new FakeRepository(item);
        var processor = new TodoReminderProcessor(repository, new TodoReminderStream(), Zone, new FakeTime(Now));

        await processor.CatchUpAsync(CancellationToken.None);

        var next = Assert.IsType<DateTimeOffset>(repository.LastNextRemindAt);

        // 一次只推一格：下一次正好是「再下一天的同一时刻」。
        Assert.Equal(occurrence.AddDays(1), next);

        // 而且它仍然在过去——这不是 bug，是**设计**：错过的每一次都由外层
        // 「连续追赶直到没有到期待办」的循环逐条补发（§4.4）。
        // 若这里直接跳到 now，睡三天后只会响一次，中间两天的提醒就永久消失了。
        Assert.True(next < Now, $"下一次提醒 {next:O} 应当仍早于现在 {Now:O}，等待下一轮追赶");
    }

    [Fact]
    public async Task A_one_off_todo_has_no_next_occurrence()
    {
        var item = OneOff(eventTime: new TimeOnly(9, 0), occurrence: Now.AddMinutes(-5));
        var repository = new FakeRepository(item);
        var processor = new TodoReminderProcessor(repository, new TodoReminderStream(), Zone, new FakeTime(Now));

        await processor.CatchUpAsync(CancellationToken.None);

        // null 表示"以后不再响"，调度器据此不再为它设置唤醒。
        Assert.Null(repository.LastNextRemindAt);
        Assert.Equal(1, repository.AdvanceCalls);
    }

    [Fact]
    public async Task Nothing_due_means_no_repository_writes()
    {
        var repository = new FakeRepository();
        var processor = new TodoReminderProcessor(repository, new TodoReminderStream(), Zone, new FakeTime(Now));

        var notices = await processor.CatchUpAsync(CancellationToken.None);

        Assert.Empty(notices);
        Assert.Equal(0, repository.AdvanceCalls);
    }

    [Fact]
    public async Task NextWake_reports_the_earliest_scheduled_moment()
    {
        var later = OneOff(eventTime: new TimeOnly(18, 0), occurrence: Now.AddHours(9));
        var earlier = OneOff(eventTime: new TimeOnly(10, 0), occurrence: Now.AddHours(1));
        var repository = new FakeRepository(later, earlier);
        var processor = new TodoReminderProcessor(repository, new TodoReminderStream(), Zone, new FakeTime(Now));

        var summary = await processor.NextWakeSummaryAsync(CancellationToken.None);

        Assert.Equal(2, summary.Count);
        Assert.Equal(Now.AddHours(1), summary.NextAt);
    }

    [Fact]
    public async Task NextWake_reports_empty_when_nothing_is_scheduled()
    {
        var processor = new TodoReminderProcessor(
            new FakeRepository(),
            new TodoReminderStream(),
            Zone,
            new FakeTime(Now));

        var summary = await processor.NextWakeSummaryAsync(CancellationToken.None);

        Assert.Equal(0, summary.Count);
        Assert.Null(summary.NextAt);
    }

    /// <summary>构造一条已到点的一次性待办。</summary>
    /// <param name="eventTime">事项时刻。</param>
    /// <param name="occurrence">本次提醒的瞬时（同时作为 CAS 条件）。</param>
    /// <param name="muted">是否静音。</param>
    /// <returns>待办聚合。</returns>
    private static TodoItem OneOff(TimeOnly eventTime, DateTimeOffset occurrence, bool muted = false) =>
        TodoItem.Restore(
            Guid.NewGuid(),
            "交周报",
            null,
            eventTime,
            null,
            10,
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(occurrence, Zone).DateTime),
            TodoRepeatModes.None,
            [],
            occurrence,
            null,
            null,
            enabled: true,
            muted,
            priority: 0,
            TodoSources.Manual,
            Now.AddDays(-1),
            Now.AddDays(-1));

    /// <summary>构造一条已到点的每日待办。</summary>
    /// <param name="eventTime">事项时刻。</param>
    /// <param name="occurrence">本次提醒的瞬时。</param>
    /// <returns>待办聚合。</returns>
    private static TodoItem Daily(TimeOnly eventTime, DateTimeOffset occurrence) =>
        TodoItem.Restore(
            Guid.NewGuid(),
            "晨读",
            null,
            eventTime,
            null,
            10,
            null,
            TodoRepeatModes.Daily,
            [],
            occurrence,
            null,
            null,
            enabled: true,
            muted: false,
            priority: 0,
            TodoSources.Manual,
            Now.AddDays(-30),
            Now.AddDays(-30));

    /// <summary>
    /// 假仓储：只实现推进器真正会调用的成员，其余抛异常——
    /// 万一将来处理器开始调用它们，测试会立刻炸掉而不是静默通过。
    /// </summary>
    /// <param name="items">初始待办。</param>
    private sealed class FakeRepository(params TodoItem[] items) : ITodoRepository
    {
        private readonly List<TodoItem> items = [.. items];

        /// <summary>本次 TryAdvance 是否"抢到"（模拟并发下的 CAS 结果）。</summary>
        public bool AdvanceWins { get; init; } = true;

        /// <summary>TryAdvance 被调用的次数。</summary>
        public int AdvanceCalls { get; private set; }

        /// <summary>最后一次推进给出的"下一次提醒时刻"。</summary>
        public DateTimeOffset? LastNextRemindAt { get; private set; }

        /// <summary>最后一次推进写入的响铃时刻。</summary>
        public DateTimeOffset? LastFiredAt { get; private set; }

        public Task<IReadOnlyList<TodoItem>> ListAsync(TodoQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TodoItem>>(items);

        public Task<TodoItem?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(items.FirstOrDefault(item => item.Id == id));

        public Task AddAsync(TodoItem item, CancellationToken cancellationToken) =>
            throw new NotSupportedException("提醒推进器不应写入新待办。");

        public Task UpdateAsync(TodoItem item, CancellationToken cancellationToken) =>
            throw new NotSupportedException("提醒推进器只通过 CAS 推进，不应整体覆盖待办。");

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken) =>
            throw new NotSupportedException("提醒推进器不应删除待办。");

        public Task<IReadOnlyList<TodoItem>> ListDueAsync(
            DateTimeOffset nowUtc,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TodoItem>>(
                items.Where(item => item.Enabled && item.NextRemindAt is { } at && at <= nowUtc)
                    .OrderBy(item => item.NextRemindAt)
                    .Take(limit)
                    .ToList());

        public Task<IReadOnlyList<TodoItem>> ListScheduledAsync(int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TodoItem>>(
                items.Where(item => item.Enabled && item.NextRemindAt is not null)
                    .OrderBy(item => item.NextRemindAt)
                    .Take(limit)
                    .ToList());

        public Task<TodoBatchAddResult> AddBatchAsync(
            Guid clientBatchId,
            IReadOnlyList<TodoItem> batch,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("提醒推进器不应批量写入。");

        public Task<bool> TryAdvanceAsync(
            Guid id,
            DateTimeOffset occurrence,
            DateTimeOffset? nextRemindAt,
            DateTimeOffset firedAt,
            CancellationToken cancellationToken)
        {
            AdvanceCalls++;
            if (!AdvanceWins) return Task.FromResult(false);

            LastNextRemindAt = nextRemindAt;
            LastFiredAt = firedAt;
            return Task.FromResult(true);
        }
    }

    /// <summary>手写时钟：只覆写当前时刻，避免为几个用例引入新依赖。</summary>
    /// <param name="now">固定的"现在"。</param>
    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
