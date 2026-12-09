using MyFirstMafAgent.Api.Domain.Todos;
using MyFirstMafAgent.Api.Infrastructure.Persistence;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 待办领域规则与「下一次提醒」计算的回归测试。
///
/// <para>
/// 全部用固定的 UTC+8 自定义时区（无夏令时），不依赖真实时钟：
/// 否则这些用例会在夏令时切换季随机失败，而失败原因与业务无关。
/// </para>
/// </summary>
public sealed class TodoDomainTests
{
    /// <summary>固定 UTC+8、无夏令时的测试时区，避免用例随运行环境漂移。</summary>
    private static readonly TimeZoneInfo TestZone =
        TimeZoneInfo.CreateCustomTimeZone("todo-test", TimeSpan.FromHours(8), "todo-test", "todo-test");

    private static TodoItem Create(
        TimeOnly eventTime,
        int leadMinutes = 0,
        DateOnly? startDate = null,
        string? repeatMode = TodoRepeatModes.None,
        IReadOnlyList<int>? weekdays = null,
        DateTimeOffset? now = null) =>
        TodoItem.Create(
            "测试待办",
            null,
            eventTime,
            null,
            leadMinutes,
            startDate,
            repeatMode,
            weekdays,
            muted: false,
            priority: 0,
            source: TodoSources.Manual,
            zone: TestZone,
            now: now ?? new DateTimeOffset(2026, 11, 22, 00, 00, 0, TimeSpan.FromHours(8)));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_rejects_blank_title(string title)
    {
        var exception = Assert.Throws<TodoValidationException>(() =>
            TodoItem.Create(title, null, new TimeOnly(8, 0), null, 10, new DateOnly(2026, 11, 25),
                TodoRepeatModes.None, null, false, 0, null, TestZone, DateTimeOffset.UtcNow));

        Assert.Contains("标题", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_requires_a_date_when_not_repeating()
    {
        var exception = Assert.Throws<TodoValidationException>(() => Create(new TimeOnly(8, 0)));

        Assert.Contains("必须指定日期", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_requires_weekdays_when_repeating_weekly()
    {
        var exception = Assert.Throws<TodoValidationException>(() =>
            Create(new TimeOnly(8, 0), repeatMode: TodoRepeatModes.Weekly, weekdays: []));

        Assert.Contains("至少选择一天", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_rejects_out_of_range_weekdays()
    {
        var exception = Assert.Throws<TodoValidationException>(() =>
            Create(new TimeOnly(8, 0), repeatMode: TodoRepeatModes.Weekly, weekdays: [0, 3]));

        Assert.Contains("星期取值", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_rejects_end_time_not_after_start()
    {
        var exception = Assert.Throws<TodoValidationException>(() =>
            TodoItem.Create("课", null, new TimeOnly(9, 20), new TimeOnly(8, 20), 10,
                new DateOnly(2026, 11, 25), TodoRepeatModes.None, null, false, 0, null,
                TestZone, DateTimeOffset.UtcNow));

        Assert.Contains("结束时间", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_rejects_lead_minutes_out_of_range()
    {
        Assert.Throws<TodoValidationException>(() =>
            Create(new TimeOnly(8, 0), leadMinutes: -1, startDate: new DateOnly(2026, 11, 25)));
        Assert.Throws<TodoValidationException>(() =>
            Create(new TimeOnly(8, 0), leadMinutes: TodoItem.MaxLeadMinutes + 1, startDate: new DateOnly(2026, 11, 25)));
    }

    [Fact]
    public void One_off_todo_in_the_past_has_no_next_reminder()
    {
        var now = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.FromHours(8));

        var todo = Create(new TimeOnly(8, 0), startDate: new DateOnly(2026, 11, 22), now: now);

        Assert.Null(todo.NextRemindAt);
    }

    [Fact]
    public void One_off_todo_applies_lead_minutes_before_the_event()
    {
        var now = new DateTimeOffset(2026, 11, 22, 7, 0, 0, TimeSpan.FromHours(8));

        var todo = Create(new TimeOnly(8, 20), leadMinutes: 10, startDate: new DateOnly(2026, 11, 22), now: now);

        Assert.NotNull(todo.NextRemindAt);
        var local = TimeZoneInfo.ConvertTime(todo.NextRemindAt!.Value, TestZone);
        Assert.Equal(new TimeOnly(8, 10), TimeOnly.FromDateTime(local.DateTime));
        Assert.Equal(new DateOnly(2026, 11, 22), DateOnly.FromDateTime(local.DateTime));
    }

    [Fact]
    public void Daily_todo_lands_on_the_same_wall_clock_time_and_stays_in_the_future()
    {
        var now = new DateTimeOffset(2026, 11, 22, 9, 30, 0, TimeSpan.FromHours(8));

        var todo = Create(new TimeOnly(8, 0), repeatMode: TodoRepeatModes.Daily, now: now);

        Assert.NotNull(todo.NextRemindAt);
        Assert.True(todo.NextRemindAt > now);

        var local = TimeZoneInfo.ConvertTime(todo.NextRemindAt!.Value, TestZone);
        Assert.Equal(new TimeOnly(8, 0), TimeOnly.FromDateTime(local.DateTime));
        // 今天 08:00 已过，所以必须落到明天。
        Assert.Equal(new DateOnly(2026, 11, 23), DateOnly.FromDateTime(local.DateTime));
    }

    [Fact]
    public void Weekly_todo_only_lands_on_the_selected_weekdays()
    {
        // 任意起点都成立：只要选了周一，结果必须是周一，且一定在未来。
        var now = new DateTimeOffset(2026, 11, 22, 9, 30, 0, TimeSpan.FromHours(8));

        var todo = Create(new TimeOnly(8, 20), repeatMode: TodoRepeatModes.Weekly, weekdays: [1], now: now);

        Assert.NotNull(todo.NextRemindAt);
        Assert.True(todo.NextRemindAt > now);
        var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(todo.NextRemindAt!.Value, TestZone).DateTime);
        Assert.Equal(1, TodoOccurrenceCalculator.IsoWeekday(local));
    }

    [Fact]
    public void Iso_weekday_maps_sunday_to_seven()
    {
        // 2026-11-22 是周日（真实日历值，用 DateTime 反算，避免手写死日期出错）。
        var date = DateOnly.FromDateTime(new DateTime(2026, 11, 22));
        Assert.Equal(DayOfWeek.Sunday, date.DayOfWeek);

        Assert.Equal(7, TodoOccurrenceCalculator.IsoWeekday(date));
    }

    [Fact]
    public void Complete_only_records_today_and_keeps_the_next_reminder()
    {
        var now = new DateTimeOffset(2026, 11, 22, 7, 0, 0, TimeSpan.FromHours(8));
        var todo = Create(new TimeOnly(8, 0), repeatMode: TodoRepeatModes.Daily, now: now);
        var scheduled = todo.NextRemindAt;

        todo.Complete(now);

        Assert.Equal(now, todo.LastCompletedAt);
        Assert.Equal(scheduled, todo.NextRemindAt);
        Assert.True(todo.Enabled);
        Assert.True(todo.IsCompletedToday(TestZone, now));
        // 明天就不算「今日已完成」了。
        Assert.False(todo.IsCompletedToday(TestZone, now.AddDays(1)));
    }

    [Fact]
    public void Disabling_clears_the_reminder_and_enabling_recomputes_from_now()
    {
        var now = new DateTimeOffset(2026, 11, 22, 7, 0, 0, TimeSpan.FromHours(8));
        var todo = Create(new TimeOnly(8, 0), repeatMode: TodoRepeatModes.Daily, now: now);

        todo.SetEnabled(false, TestZone, now);
        Assert.False(todo.Enabled);
        Assert.Null(todo.NextRemindAt);

        // 「停用三个月后重新启用」不能补发历史：新时刻必须晚于启用这一刻。
        var later = now.AddDays(90);
        todo.SetEnabled(true, TestZone, later);
        Assert.True(todo.Enabled);
        Assert.NotNull(todo.NextRemindAt);
        Assert.True(todo.NextRemindAt > later);
    }

    [Fact]
    public void Snooze_pushes_the_reminder_forward_and_validates_the_range()
    {
        var now = new DateTimeOffset(2026, 11, 22, 7, 0, 0, TimeSpan.FromHours(8));
        var todo = Create(new TimeOnly(8, 0), repeatMode: TodoRepeatModes.Daily, now: now);

        todo.Snooze(15, now);
        Assert.Equal(now.AddMinutes(15), todo.NextRemindAt);

        Assert.Throws<TodoValidationException>(() => todo.Snooze(0, now));
        Assert.Throws<TodoValidationException>(() => todo.Snooze(TodoItem.MaxLeadMinutes + 1, now));
    }

    [Fact]
    public void Switching_from_one_off_to_daily_drops_the_start_date()
    {
        var now = new DateTimeOffset(2026, 11, 22, 7, 0, 0, TimeSpan.FromHours(8));
        var todo = Create(new TimeOnly(8, 0), startDate: new DateOnly(2026, 11, 25), now: now);
        Assert.Equal(new DateOnly(2026, 11, 25), todo.StartDate);

        todo.Update("测试待办", null, new TimeOnly(8, 0), null, 0, new DateOnly(2026, 11, 25),
            TodoRepeatModes.Daily, null, false, 0, TestZone, now);

        // 循环待办不再带一个无意义的日期。
        Assert.Null(todo.StartDate);
        Assert.NotNull(todo.NextRemindAt);
    }

    [Fact]
    public void Editing_keeps_the_ai_source()
    {
        var now = new DateTimeOffset(2026, 11, 22, 7, 0, 0, TimeSpan.FromHours(8));
        var todo = TodoItem.Create("英语课", null, new TimeOnly(8, 20), new TimeOnly(9, 20), 10, null,
            TodoRepeatModes.Weekly, [1], false, 0, TodoSources.Ai, TestZone, now);
        Assert.Equal(TodoSources.Ai, todo.Source);

        todo.Update("英语课（改动）", null, new TimeOnly(8, 30), null, 10, null,
            TodoRepeatModes.Weekly, [1], false, 0, TestZone, now);

        Assert.Equal(TodoSources.Ai, todo.Source);
    }

    [Fact]
    public void Day_of_week_and_date_text_round_trip_through_the_repository_helpers()
    {
        Assert.Equal(new TimeOnly(8, 20), SqlSugarTodoRepository.ParseTime("08:20", TimeOnly.MinValue));
        Assert.Equal("08:20", SqlSugarTodoRepository.FormatTime(new TimeOnly(8, 20)));

        // 脏数据不能让整表读不出来：解析失败退回兜底值。
        Assert.Equal(TimeOnly.MinValue, SqlSugarTodoRepository.ParseTime("8:20", TimeOnly.MinValue));

        Assert.Equal(new DateOnly(2026, 11, 25), SqlSugarTodoRepository.ParseDate("2026-11-25"));
        Assert.Null(SqlSugarTodoRepository.ParseDate("2026-11-25T00:00:00"));
        Assert.Equal("2026-11-25", SqlSugarTodoRepository.FormatDate(new DateOnly(2026, 11, 25)));

        Assert.Equal("1,2,3,4,5", SqlSugarTodoRepository.FormatWeekdays([1, 2, 3, 4, 5]));
        Assert.Null(SqlSugarTodoRepository.FormatWeekdays([]));
        Assert.Equal([1, 3], SqlSugarTodoRepository.ParseWeekdays("3,1,3"));
        Assert.Empty(SqlSugarTodoRepository.ParseWeekdays("0,8,abc"));
        Assert.Empty(SqlSugarTodoRepository.ParseWeekdays(null));
    }
}
