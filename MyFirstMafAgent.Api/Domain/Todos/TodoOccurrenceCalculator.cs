namespace MyFirstMafAgent.Api.Domain.Todos;

/// <summary>
/// 计算「下一次该在什么时候提醒」的纯函数。
///
/// <para>
/// 之所以单独抽出来而不是散在服务里：调度器排序、修改后重算、循环推进三处都要用同一套日期逻辑。
/// 三处各写一遍必然漂移——例如一处把周日当成 0、另一处当成 7，就会在周日静默丢一次提醒。
/// </para>
///
/// <para>
/// 输入输出都是「提醒时刻」（已经减掉提前量），调用方不需要再自己减。
/// </para>
/// </summary>
public static class TodoOccurrenceCalculator
{
    /// <summary>
    /// 向后搜索的天数上限。<c>weekly</c> 至少每周命中一次，8 天足够；
    /// 超过这个数量说明 <c>weekdays</c> 数据非法（校验阶段已拦截），返回 null 而不是死循环。
    /// </summary>
    private const int MaxSearchDays = 8;

    /// <summary>
    /// 计算严格晚于 <paramref name="afterUtc"/> 的第一个提醒时刻；没有则为 null。
    /// </summary>
    /// <param name="startDate">一次性待办的日期；循环待办忽略。</param>
    /// <param name="repeatMode">重复模式，取值见 <see cref="TodoRepeatModes"/>。</param>
    /// <param name="weekdays"><c>weekly</c> 生效的 ISO 星期集合（周一=1，周日=7）。</param>
    /// <param name="eventTime">事项本身的墙钟时刻。</param>
    /// <param name="leadMinutes">提前量（分钟）；提醒时刻 = 事项时刻 - 提前量。</param>
    /// <param name="zone">把墙钟换成瞬时的时区。</param>
    /// <param name="afterUtc">只接受严格晚于这一刻的结果。</param>
    /// <returns>下一次提醒的 UTC 瞬时；无则为 null。</returns>
    public static DateTimeOffset? NextOccurrence(
        DateOnly? startDate,
        string repeatMode,
        IReadOnlyList<int> weekdays,
        TimeOnly eventTime,
        int leadMinutes,
        TimeZoneInfo zone,
        DateTimeOffset afterUtc)
    {
        var lead = TimeSpan.FromMinutes(Math.Clamp(leadMinutes, 0, TodoItem.MaxLeadMinutes));

        if (!TodoRepeatModes.IsRepeating(repeatMode))
        {
            if (startDate is not { } oneOff) return null;
            var single = RemindAt(oneOff, eventTime, lead, zone);
            return single > afterUtc ? single : null;
        }

        // 循环：从"现在"的当地日期起逐日向后找第一个命中且未过期的候选。
        var localNow = TimeZoneInfo.ConvertTime(afterUtc, zone);
        var cursor = DateOnly.FromDateTime(localNow.DateTime);
        for (var offset = 0; offset < MaxSearchDays; offset++, cursor = cursor.AddDays(1))
        {
            if (string.Equals(repeatMode, TodoRepeatModes.Weekly, StringComparison.Ordinal)
                && !weekdays.Contains(IsoWeekday(cursor)))
            {
                continue;
            }

            var candidate = RemindAt(cursor, eventTime, lead, zone);
            if (candidate > afterUtc) return candidate;
        }

        return null;
    }

    /// <summary>ISO 星期：周一=1 … 周日=7（.NET 的 <see cref="DayOfWeek"/> 里周日是 0）。</summary>
    /// <param name="date">日期。</param>
    /// <returns>1..7。</returns>
    public static int IsoWeekday(DateOnly date) =>
        date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;

    /// <summary>某天的提醒瞬时：当地日期 + 事项时刻 - 提前量，再换算成 UTC 瞬时。</summary>
    /// <param name="date">当地日期。</param>
    /// <param name="eventTime">事项墙钟时刻。</param>
    /// <param name="lead">提前量。</param>
    /// <param name="zone">时区。</param>
    /// <returns>UTC 瞬时。</returns>
    private static DateTimeOffset RemindAt(DateOnly date, TimeOnly eventTime, TimeSpan lead, TimeZoneInfo zone) =>
        ToOffset(date.ToDateTime(eventTime) - lead, zone);

    /// <summary>
    /// 把「墙钟」解析成瞬时的同时<b>归一到 UTC</b>，并消化夏令时边界。
    ///
    /// <para>
    /// 必须归一：<c>timestamptz</c> 列经过 Npgsql 9 写入时只接受偏移 0，
    /// 带 <c>+08:00</c> 的 <see cref="DateTimeOffset"/> 会直接报
    /// 「only offset 0 (UTC) is supported」。两个瞬时相等与否不受影响，
    /// 因为归一在同一时刻上做平移。
    /// </para>
    ///
    /// <para>
    /// 春季跳变时该墙钟<b>不存在</b>（例如 02:30 被跳过），<see cref="TimeZoneInfo.IsInvalidTime"/>
    /// 为 true，此时顺延一小时——这是最接近用户意图的近似，且不会抛异常。
    /// 秋季回拨时同一墙钟出现两次，取偏移较大的那次（即较晚发生的那次），保证提醒不会比用户预期更早。
    /// </para>
    /// </summary>
    /// <param name="local">Kind=Unspecified 的墙钟时间。</param>
    /// <param name="zone">时区。</param>
    /// <returns>UTC 瞬时（偏移恒为 0）。</returns>
    private static DateTimeOffset ToOffset(DateTime local, TimeZoneInfo zone)
    {
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);

        var offset = zone.IsAmbiguousTime(local)
            ? MaxOffset(zone.GetAmbiguousTimeOffsets(local))
            : zone.GetUtcOffset(local);

        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>取偏移最大的一项（两者相等时结果相同）。</summary>
    /// <param name="offsets">夏令时回拨当天的两个候选偏移。</param>
    /// <returns>较大的偏移。</returns>
    private static TimeSpan MaxOffset(TimeSpan[] offsets)
    {
        var max = offsets[0];
        foreach (var candidate in offsets)
        {
            if (candidate > max) max = candidate;
        }

        return max;
    }
}
