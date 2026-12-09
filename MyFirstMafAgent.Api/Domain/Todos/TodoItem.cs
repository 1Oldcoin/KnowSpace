namespace MyFirstMafAgent.Api.Domain.Todos;

/// <summary>
/// 待办聚合根。负责维护自身不变量，持久化细节由仓储实现。
///
/// <para>
/// 与 <c>Domain/Notes/Note.cs</c> 同构：私有构造 + <see cref="Create"/> 造新实例 +
/// <see cref="Restore"/> 从库里还原，所有修改都走领域方法，不暴露公共 setter。
/// </para>
///
/// <para>
/// <b>时间语义</b>：<see cref="EventTime"/> 是「事项本身的墙钟时刻」（8:20 上课），
/// <see cref="LeadMinutes"/> 是提前量，两者的差才是提醒时刻。落库时提醒时刻物化成
/// <see cref="NextRemindAt"/>，调度器只认这一列——现算会让三处日期逻辑各写一遍。
/// </para>
/// </summary>
public sealed class TodoItem
{
    /// <summary>标题最大长度。</summary>
    public const int MaxTitleLength = 200;

    /// <summary>备注最大长度。</summary>
    public const int MaxNotesLength = 8_000;

    /// <summary>提前量上限（分钟）＝24 小时。</summary>
    public const int MaxLeadMinutes = 1_440;

    /// <summary>ISO 星期取值范围内的最小值（周一）。</summary>
    public const int MinIsoWeekday = 1;

    /// <summary>ISO 星期取值范围内的最大值（周日）。</summary>
    public const int MaxIsoWeekday = 7;

    private TodoItem()
    {
    }

    /// <summary>主键。</summary>
    public Guid Id { get; private set; }

    /// <summary>标题。</summary>
    public string Title { get; private set; } = string.Empty;

    /// <summary>备注，可空。</summary>
    public string? Notes { get; private set; }

    /// <summary>事项本身的墙钟时刻。</summary>
    public TimeOnly EventTime { get; private set; }

    /// <summary>可选结束时刻，仅用于展示（如课程 9:20 下课），不参与任何调度计算。</summary>
    public TimeOnly? EndTime { get; private set; }

    /// <summary>提前量（分钟）；提醒时刻 = <see cref="EventTime"/> - 本值。</summary>
    public int LeadMinutes { get; private set; }

    /// <summary>一次性待办的日期；循环待办为 null。</summary>
    public DateOnly? StartDate { get; private set; }

    /// <summary>重复模式，取值见 <see cref="TodoRepeatModes"/>。</summary>
    public string RepeatMode { get; private set; } = TodoRepeatModes.None;

    /// <summary><see cref="TodoRepeatModes.Weekly"/> 生效的 ISO 星期集合；其余模式为空。</summary>
    public IReadOnlyList<int> Weekdays { get; private set; } = Array.Empty<int>();

    /// <summary>物化的下一次提醒时刻（UTC 瞬时）；null 表示不会再提醒。</summary>
    public DateTimeOffset? NextRemindAt { get; private set; }

    /// <summary>上次真正响铃的时刻，仅用于展示。</summary>
    public DateTimeOffset? LastFiredAt { get; private set; }

    /// <summary>最近一次被标记完成的时刻；循环待办据此判断「今天是否已完成」。</summary>
    public DateTimeOffset? LastCompletedAt { get; private set; }

    /// <summary>提醒开关。关闭时不参与调度。</summary>
    public bool Enabled { get; private set; }

    /// <summary>单条静音。仍会推进调度，只是不投递通知。</summary>
    public bool Muted { get; private set; }

    /// <summary>优先级，数字越小越靠前（与任务中心一致的约定）。</summary>
    public int Priority { get; private set; }

    /// <summary>来源，取值见 <see cref="TodoSources"/>。</summary>
    public string Source { get; private set; } = TodoSources.Manual;

    /// <summary>创建时刻。</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>最后修改时刻。</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>判断循环待办是否「今天已完成」（按 <paramref name="zone"/> 的当地日期比较）。</summary>
    /// <param name="zone">用于确定「今天」的时区。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>今天已完成时为 true。</returns>
    public bool IsCompletedToday(TimeZoneInfo zone, DateTimeOffset now)
    {
        if (LastCompletedAt is not { } completed) return false;

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var completedDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(completed, zone).DateTime);
        return completedDay == today;
    }

    /// <summary>
    /// 新建待办：校验全部不变量并算出第一次提醒时刻。新待办默认启用。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <param name="notes">备注，可空。</param>
    /// <param name="eventTime">事项墙钟时刻。</param>
    /// <param name="endTime">可选结束时刻，仅展示。</param>
    /// <param name="leadMinutes">提前量（分钟）。</param>
    /// <param name="startDate">一次性待办的日期；循环待办传 null。</param>
    /// <param name="repeatMode">重复模式；传 null 视为不重复。</param>
    /// <param name="weekdays">自定义周几的 ISO 星期集合。</param>
    /// <param name="muted">是否静音。</param>
    /// <param name="priority">优先级。</param>
    /// <param name="source">来源；传 null 视为手工。</param>
    /// <param name="zone">用于把墙钟换成瞬时的时区。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>已算好首次提醒时刻的新实例。</returns>
    /// <exception cref="TodoValidationException">任一不变量不满足时抛出。</exception>
    public static TodoItem Create(
        string title,
        string? notes,
        TimeOnly eventTime,
        TimeOnly? endTime,
        int leadMinutes,
        DateOnly? startDate,
        string? repeatMode,
        IReadOnlyList<int>? weekdays,
        bool muted,
        int priority,
        string? source,
        TimeZoneInfo zone,
        DateTimeOffset now)
    {
        var item = new TodoItem
        {
            Id = Guid.NewGuid(),
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now
        };

        item.Apply(title, notes, eventTime, endTime, leadMinutes, startDate, repeatMode, weekdays, muted, priority, source);
        item.RecomputeSchedule(zone, now);
        return item;
    }

    /// <summary>
    /// 从持久化状态还原。不做校验也不重算——库里的值就是要信任的现状，
    /// 在这里重算会在「停用三个月后重新打开应用」时把提醒时间推到未来，掩盖真实数据。
    /// </summary>
    /// <param name="id">主键。</param>
    /// <param name="title">标题。</param>
    /// <param name="notes">备注。</param>
    /// <param name="eventTime">事项墙钟时刻。</param>
    /// <param name="endTime">可选结束时刻。</param>
    /// <param name="leadMinutes">提前量。</param>
    /// <param name="startDate">一次性待办日期。</param>
    /// <param name="repeatMode">重复模式。</param>
    /// <param name="weekdays">ISO 星期集合。</param>
    /// <param name="nextRemindAt">物化的下次提醒时刻。</param>
    /// <param name="lastFiredAt">上次响铃时刻。</param>
    /// <param name="lastCompletedAt">上次完成时刻。</param>
    /// <param name="enabled">提醒开关。</param>
    /// <param name="muted">是否静音。</param>
    /// <param name="priority">优先级。</param>
    /// <param name="source">来源。</param>
    /// <param name="createdAt">创建时刻。</param>
    /// <param name="updatedAt">最后修改时刻。</param>
    /// <returns>还原出的实例。</returns>
    public static TodoItem Restore(
        Guid id,
        string title,
        string? notes,
        TimeOnly eventTime,
        TimeOnly? endTime,
        int leadMinutes,
        DateOnly? startDate,
        string repeatMode,
        IReadOnlyList<int> weekdays,
        DateTimeOffset? nextRemindAt,
        DateTimeOffset? lastFiredAt,
        DateTimeOffset? lastCompletedAt,
        bool enabled,
        bool muted,
        int priority,
        string source,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt) =>
        new()
        {
            Id = id,
            Title = title,
            Notes = notes,
            EventTime = eventTime,
            EndTime = endTime,
            LeadMinutes = leadMinutes,
            StartDate = startDate,
            RepeatMode = repeatMode,
            Weekdays = weekdays,
            NextRemindAt = nextRemindAt,
            LastFiredAt = lastFiredAt,
            LastCompletedAt = lastCompletedAt,
            Enabled = enabled,
            Muted = muted,
            Priority = priority,
            Source = source,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt
        };

    /// <summary>
    /// 修改可编辑字段并重算下次提醒时刻。
    /// </summary>
    /// <param name="title">标题。</param>
    /// <param name="notes">备注，可空。</param>
    /// <param name="eventTime">事项墙钟时刻。</param>
    /// <param name="endTime">可选结束时刻。</param>
    /// <param name="leadMinutes">提前量（分钟）。</param>
    /// <param name="startDate">一次性待办日期；循环待办传 null。</param>
    /// <param name="repeatMode">重复模式；传 null 视为不重复。</param>
    /// <param name="weekdays">ISO 星期集合。</param>
    /// <param name="muted">是否静音。</param>
    /// <param name="priority">优先级。</param>
    /// <param name="zone">用于把墙钟换成瞬时的时区。</param>
    /// <param name="now">当前时刻。</param>
    /// <exception cref="TodoValidationException">任一不变量不满足时抛出。</exception>
    public void Update(
        string title,
        string? notes,
        TimeOnly eventTime,
        TimeOnly? endTime,
        int leadMinutes,
        DateOnly? startDate,
        string? repeatMode,
        IReadOnlyList<int>? weekdays,
        bool muted,
        int priority,
        TimeZoneInfo zone,
        DateTimeOffset now)
    {
        // 来源不随编辑变化：AI 建的待办改过之后仍然是 AI 建的，便于回溯生成质量。
        Apply(title, notes, eventTime, endTime, leadMinutes, startDate, repeatMode, weekdays, muted, priority, Source);
        UpdatedAt = now;
        RecomputeSchedule(zone, now);
    }

    /// <summary>
    /// 打开或关闭提醒。
    ///
    /// <para>
    /// 关闭时把 <see cref="NextRemindAt"/> 清空而不是留着：保留旧值只会让「停用三个月后重新启用」
    /// 立刻补发一堆历史提醒。重新启用一律从当前时刻重新算，因此清空不会丢任何信息。
    /// </para>
    /// </summary>
    /// <param name="enabled">目标开关状态。</param>
    /// <param name="zone">用于把墙钟换成瞬时的时区。</param>
    /// <param name="now">当前时刻。</param>
    public void SetEnabled(bool enabled, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (Enabled == enabled) return;

        Enabled = enabled;
        UpdatedAt = now;
        RecomputeSchedule(zone, now);
    }

    /// <summary>
    /// 标记完成。
    ///
    /// <para>
    /// 只记录「这一次做完了」，<b>不</b>停用待办：循环待办明天照常提醒（方案 A）。
    /// 想彻底停掉请走 <see cref="SetEnabled"/> 或删除。
    /// </para>
    /// </summary>
    /// <param name="now">完成时刻。</param>
    public void Complete(DateTimeOffset now)
    {
        LastCompletedAt = now;
        UpdatedAt = now;
    }

    /// <summary>
    /// 延后提醒：把下次提醒推到 <paramref name="minutes"/> 分钟之后，不动原始时间规则。
    /// </summary>
    /// <param name="minutes">延后分钟数（1..1440）。</param>
    /// <param name="now">当前时刻。</param>
    /// <exception cref="TodoValidationException">分钟数越界时抛出。</exception>
    public void Snooze(int minutes, DateTimeOffset now)
    {
        if (minutes is < 1 or > MaxLeadMinutes)
            throw new TodoValidationException($"延后时长必须在 1 到 {MaxLeadMinutes} 分钟之间。");

        NextRemindAt = now.AddMinutes(minutes).ToUniversalTime();
        UpdatedAt = now;
    }

    /// <summary>按当前规则重算 <see cref="NextRemindAt"/>；停用时置空。</summary>
    /// <param name="zone">用于把墙钟换成瞬时的时区。</param>
    /// <param name="now">当前时刻。</param>
    private void RecomputeSchedule(TimeZoneInfo zone, DateTimeOffset now)
    {
        NextRemindAt = Enabled
            ? TodoOccurrenceCalculator.NextOccurrence(
                StartDate, RepeatMode, Weekdays, EventTime, LeadMinutes, zone, now)
            : null;
    }

    /// <summary>校验并写入所有可编辑字段（不碰 <see cref="Id"/>、时间戳与来源）。</summary>
    /// <param name="title">标题。</param>
    /// <param name="notes">备注。</param>
    /// <param name="eventTime">事项墙钟时刻。</param>
    /// <param name="endTime">可选结束时刻。</param>
    /// <param name="leadMinutes">提前量。</param>
    /// <param name="startDate">一次性待办日期。</param>
    /// <param name="repeatMode">重复模式。</param>
    /// <param name="weekdays">ISO 星期集合。</param>
    /// <param name="muted">是否静音。</param>
    /// <param name="priority">优先级。</param>
    /// <param name="source">来源。</param>
    /// <exception cref="TodoValidationException">输入非法时抛出。</exception>
    private void Apply(
        string title,
        string? notes,
        TimeOnly eventTime,
        TimeOnly? endTime,
        int leadMinutes,
        DateOnly? startDate,
        string? repeatMode,
        IReadOnlyList<int>? weekdays,
        bool muted,
        int priority,
        string? source)
    {
        var normalizedTitle = (title ?? string.Empty).Trim();
        if (normalizedTitle.Length == 0)
            throw new TodoValidationException("待办标题不能为空。");
        if (normalizedTitle.Length > MaxTitleLength)
            throw new TodoValidationException($"待办标题不能超过 {MaxTitleLength} 个字符。");

        var normalizedNotes = string.IsNullOrWhiteSpace(notes) ? null : notes!.Trim();
        if (normalizedNotes is { Length: > MaxNotesLength })
            throw new TodoValidationException($"待办备注不能超过 {MaxNotesLength} 个字符。");

        if (leadMinutes is < 0 or > MaxLeadMinutes)
            throw new TodoValidationException($"提前量必须在 0 到 {MaxLeadMinutes} 分钟之间。");

        if (endTime is { } end && end <= eventTime)
            throw new TodoValidationException("结束时间必须晚于开始时间。");

        var normalizedMode = string.IsNullOrWhiteSpace(repeatMode) ? TodoRepeatModes.None : repeatMode!.Trim();
        if (!TodoRepeatModes.IsValid(normalizedMode))
            throw new TodoValidationException($"重复模式 '{normalizedMode}' 不被支持。");

        IReadOnlyList<int> normalizedWeekdays = Array.Empty<int>();
        if (string.Equals(normalizedMode, TodoRepeatModes.Weekly, StringComparison.Ordinal))
        {
            var supplied = weekdays ?? Array.Empty<int>();
            if (supplied.Count == 0)
                throw new TodoValidationException("选择「自定义周几」时必须至少选择一天。");

            if (supplied.Any(day => day is < MinIsoWeekday or > MaxIsoWeekday))
                throw new TodoValidationException("星期取值必须在 1（周一）到 7（周日）之间。");

            normalizedWeekdays = supplied.Distinct().Order().ToArray();
        }

        if (string.Equals(normalizedMode, TodoRepeatModes.None, StringComparison.Ordinal) && startDate is null)
            throw new TodoValidationException("不重复的待办必须指定日期。");

        var normalizedSource = string.IsNullOrWhiteSpace(source) ? TodoSources.Manual : source!.Trim();
        if (!TodoSources.IsValid(normalizedSource))
            throw new TodoValidationException($"待办来源 '{normalizedSource}' 不被支持。");

        Title = normalizedTitle;
        Notes = normalizedNotes;
        EventTime = eventTime;
        EndTime = endTime;
        LeadMinutes = leadMinutes;
        RepeatMode = normalizedMode;
        // 循环待办不用 start_date：留着旧值会让「先建一次性、再改成每天」的任务带着一个无意义的日期。
        StartDate = string.Equals(normalizedMode, TodoRepeatModes.None, StringComparison.Ordinal) ? startDate : null;
        Weekdays = normalizedWeekdays;
        Muted = muted;
        Priority = priority;
        Source = normalizedSource;
    }
}
