namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>活跃度的三类信号。顺序即"可信度"从高到低的反序（见 <see cref="ActivityScoring"/>）。</summary>
public enum ActivityKind
{
    /// <summary>存入一份资料。</summary>
    Document,

    /// <summary>写了一篇笔记。</summary>
    Note,

    /// <summary>提了一个问题。</summary>
    Question
}

/// <summary>
/// 一条原始活动：发生时间 + 归属专题（<c>null</c> 表示没能归入任何专题）。
///
/// <para>
/// 归属由数据层负责（资料的 <c>topic_id</c>、笔记的 <c>topic_id</c>、提问按答案引用反查资料再取专题），
/// 聚合层只做统计，不猜归属。
/// </para>
/// </summary>
/// <param name="At">发生时间（UTC 或带偏移，聚合时按本机时区归日）。</param>
/// <param name="TopicId">归属专题；<c>null</c> 为未归类。</param>
/// <param name="Kind">信号类型。</param>
public readonly record struct ActivityEvent(DateTimeOffset At, Guid? TopicId, ActivityKind Kind);

/// <summary>专题的最小引用（id + 名称），避免聚合层依赖专题聚合根。</summary>
/// <param name="Id">专题 ID。</param>
/// <param name="Name">专题名称。</param>
public readonly record struct TopicRef(Guid Id, string Name);

/// <summary>某个窗口内的三类计数。</summary>
/// <param name="Documents">资料数。</param>
/// <param name="Notes">笔记数。</param>
/// <param name="Questions">提问数。</param>
public readonly record struct ActivityCounts(int Documents, int Notes, int Questions)
{
    /// <summary>全零，用于空报告与默认值。</summary>
    public static ActivityCounts Empty { get; } = new(0, 0, 0);

    /// <summary>
    /// 按可信度加权后的总量（提问 3、笔记 2、资料 1）。
    ///
    /// <para>写成方法而不是属性：属性会被序列化进 API 响应，让每个计数对象多两个无用字段。</para>
    /// </summary>
    /// <returns>加权和。</returns>
    public int Weighted() => ActivityScoring.Weight(this);

    /// <summary>三类信号是否都为 0。</summary>
    /// <returns>都为 0 时返回 true。</returns>
    public bool IsEmpty() => Documents == 0 && Notes == 0 && Questions == 0;

    /// <summary>逐项相加。</summary>
    /// <param name="other">另一组计数。</param>
    /// <returns>相加后的新计数。</returns>
    public ActivityCounts Add(ActivityCounts other) =>
        new(Documents + other.Documents, Notes + other.Notes, Questions + other.Questions);
}

/// <summary>趋势方向常量。用字符串而不是枚举，是为了让前端与后续 MCP 输出保持一致的可读值。</summary>
public static class ActivityTrends
{
    /// <summary>明显上升。</summary>
    public const string Up = "up";

    /// <summary>明显下降。</summary>
    public const string Down = "down";

    /// <summary>持平，或样本太少不足以判断。</summary>
    public const string Flat = "flat";

    /// <summary>上一个窗口完全没有活动（新出现的关注点）。</summary>
    public const string New = "new";

    /// <summary>判断是否为已知取值。</summary>
    /// <param name="value">待校验的值。</param>
    /// <returns>取值合法时返回 true。</returns>
    public static bool IsValid(string? value) =>
        value is Up or Down or Flat or New;
}

/// <summary>单个专题在窗口内的活跃度。</summary>
/// <param name="TopicId">专题 ID；数据层保证非空（未归类不在这里出现）。</param>
/// <param name="Name">专题名称；专题已被删除时显式标注，不静默省略。</param>
/// <param name="Score">在所有窗口内活动中的占比（0~1，含未归类活动作为分母）。</param>
/// <param name="Counts">本窗口计数。</param>
/// <param name="PreviousCounts">等长上一窗口计数，用于趋势判断与前端展示。</param>
/// <param name="Trend">趋势，取值见 <see cref="ActivityTrends"/>。</param>
/// <param name="LastActiveAt">本窗口内最后一次活动时间；理论上不为 null。</param>
public sealed record TopicActivity(
    Guid TopicId,
    string Name,
    double Score,
    ActivityCounts Counts,
    ActivityCounts PreviousCounts,
    string Trend,
    DateTimeOffset LastActiveAt);

/// <summary>按本地日期聚合的一天。</summary>
/// <param name="Date">本地日期。</param>
/// <param name="Counts">当天计数。</param>
public sealed record ActivityDay(DateOnly Date, ActivityCounts Counts);

/// <summary>
/// 知识库活跃度报告：回答"最近在存什么、在问什么"。
///
/// <para>
/// 刻意不使用"兴趣"这个词：这份数据只能说明用户留下了什么痕迹，
/// 而"上传 200 份资料"与"认真学 C#"之间的差距要靠提问和笔记来证伪。
/// </para>
/// </summary>
/// <param name="KnowledgeBaseId">知识库 ID。</param>
/// <param name="WindowDays">统计窗口天数（含今天）。</param>
/// <param name="GeneratedAt">生成时间。</param>
/// <param name="Totals">本窗口总计。</param>
/// <param name="PreviousTotals">等长上一窗口总计。</param>
/// <param name="Topics">按得分降序的主题列表，最多 <see cref="ActivityAggregator.MaxTopics"/> 条。</param>
/// <param name="Untopiced">未归入任何专题的活动计数。</param>
/// <param name="Series">按本地日期的每日计数，长度 ≤ <see cref="ActivityAggregator.MaxSeriesDays"/>。</param>
/// <param name="CheckinMinutes">同一窗口内的打卡分钟数（<b>全库口径</b>，无法按专题拆分）。</param>
/// <param name="ActiveDays">同一窗口内有打卡的天数（全库口径）。</param>
/// <param name="Hints">给用户看的口径说明与数据缺口提示，避免把统计当成结论。</param>
public sealed record KnowledgeActivityReport(
    Guid KnowledgeBaseId,
    int WindowDays,
    DateTimeOffset GeneratedAt,
    ActivityCounts Totals,
    ActivityCounts PreviousTotals,
    IReadOnlyList<TopicActivity> Topics,
    ActivityCounts Untopiced,
    IReadOnlyList<ActivityDay> Series,
    int CheckinMinutes,
    int ActiveDays,
    IReadOnlyList<string> Hints);

/// <summary>
/// 数据层交给聚合层的原始数据。<see cref="Events"/> 覆盖窗口与其等长上一窗口，
/// 由聚合层按 <c>now</c> 切分——切分逻辑做成纯函数才可能被穷举测试。
/// </summary>
/// <param name="Events">原始活动（可能包含窗口之外的项，聚合层会过滤）。</param>
/// <param name="Topics">该知识库现有的专题。</param>
/// <param name="CheckinMinutes">打卡总分钟数（全库）。</param>
/// <param name="ActiveDays">有打卡的天数（全库）。</param>
/// <param name="KnowledgeBaseExists">知识库是否存在；false 时调用方应回 404。</param>
public sealed record ActivityRawData(
    IReadOnlyList<ActivityEvent> Events,
    IReadOnlyList<TopicRef> Topics,
    int CheckinMinutes,
    int ActiveDays,
    bool KnowledgeBaseExists)
{
    /// <summary>知识库不存在时的空数据。</summary>
    public static ActivityRawData Missing { get; } = new([], [], 0, 0, false);
}

/// <summary>
/// 活跃度数据的只读查询端口。
///
/// <para>
/// 之所以独立成端口而不是复用 <c>KnowledgeBaseStore</c>：这个查询要跨
/// <c>kb_documents</c> / <c>kb_notes</c> / <c>knowledge_chat_*</c> / <c>study_checkins</c> 四张表，
/// 而 <c>KnowledgeBaseStore</c> 的职责是资料生命周期与状态机。混在一起会让"谁在写 kb_documents"更难看清。
/// </para>
/// </summary>
public interface IActivityQuery
{
    /// <summary>
    /// 读取覆盖「本窗口 + 等长上一窗口」的原始活动。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="windowDays">窗口天数；数据层按 <c>2 × windowDays</c> 取数。</param>
    /// <param name="now">窗口右端点（通常为当前时间）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>原始活动、专题引用与全库打卡数据。</returns>
    Task<ActivityRawData> LoadAsync(
        Guid knowledgeBaseId,
        int windowDays,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
