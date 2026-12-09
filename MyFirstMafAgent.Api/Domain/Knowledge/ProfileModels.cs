namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>
/// 学习画像里「这个专题现在是什么角色」的分类。
///
/// <para>
/// 只分三种结构角色，<b>不</b>包含升降——趋势已经有独立的 <see cref="TopicProfile.Trend"/> 字段。
/// 两件事合并成一个枚举会互相遮蔽：一个专题完全可能既是主攻方向又在升温，
/// 而只能存一个值时就必然会丢掉一半信息。
/// </para>
/// </summary>
public static class ProfileFocus
{
    /// <summary>主攻方向：本窗口占比最高且占得够多。</summary>
    public const string Main = "main";

    /// <summary>其余有活动的专题：没有明显角色。</summary>
    public const string Steady = "steady";

    /// <summary>此前有活动、这个窗口完全没有动过。</summary>
    public const string Dormant = "dormant";

    /// <summary>判断是否为已定义的标签。</summary>
    /// <param name="value">标签值。</param>
    /// <returns>true 表示合法。</returns>
    public static bool IsValid(string? value) => value is Main or Steady or Dormant;
}

/// <summary>
/// 画像中的一个专题条目。
/// </summary>
/// <param name="TopicId">专题 ID。</param>
/// <param name="Name">专题名称（可能来自已删除的专题，此时为空串）。</param>
/// <param name="Rank">按占比排名的名次，从 1 开始。</param>
/// <param name="Weight">窗口内加权分值（提问×3 + 笔记×2 + 资料×1），用于判断量级。</param>
/// <param name="Share">该专题分值占全库分值的比例（0~1，分母含未归类）。</param>
/// <param name="Counts">本窗口内的三类计数。</param>
/// <param name="PreviousCounts">上一个等长窗口的三类计数。</param>
/// <param name="Trend">趋势标签，取值见 <see cref="ActivityTrends"/>。与 <paramref name="Focus"/> 正交。</param>
/// <param name="Focus">结构角色，取值见 <see cref="ProfileFocus"/>。</param>
/// <param name="LastActiveAt">最近一次活动时间。</param>
public sealed record TopicProfile(
    Guid TopicId,
    string Name,
    int Rank,
    int Weight,
    double Share,
    ActivityCounts Counts,
    ActivityCounts PreviousCounts,
    string Trend,
    string Focus,
    DateTimeOffset LastActiveAt);

/// <summary>
/// 学习画像：从活跃度报告提炼出来的、可以直接交给学习计划使用的那一层。
///
/// <para>
/// 它<b>不</b>包含任何模型输出。LLM 只负责在 N4 里把这份结构化事实写成日程，
/// 事实本身一律来自计数——这样"AI 说我在学 C#"永远可以回溯到具体几条记录。
/// </para>
/// </summary>
/// <param name="KnowledgeBaseId">知识库 ID。</param>
/// <param name="WindowDays">统计窗口天数。</param>
/// <param name="ProfileDate">画像所属的本地日期（同一天重复生成会覆盖）。</param>
/// <param name="GeneratedAt">生成时刻。</param>
/// <param name="Totals">本窗口全库计数。</param>
/// <param name="PreviousTotals">上一个等长窗口的全库计数。</param>
/// <param name="Topics">按占比排序的专题条目（最多 8 个）。</param>
/// <param name="Untopiced">未归入任何专题的活动。</param>
/// <param name="CheckinMinutes">窗口内打卡总分钟数（全库口径，无法按专题拆分）。</param>
/// <param name="ActiveDays">窗口内有打卡的天数（全库口径）。</param>
/// <param name="UntopicedShare">未归类活动占全库得分的比例（0~1）。</param>
/// <param name="Summary">人话总结，直接展示给用户，也可作为计划提示词的一部分。</param>
/// <param name="Hints">口径提示（继承自活跃度报告，说明哪些结论不可信）。</param>
public sealed record LearningProfile(
    Guid KnowledgeBaseId,
    int WindowDays,
    DateOnly ProfileDate,
    DateTimeOffset GeneratedAt,
    ActivityCounts Totals,
    ActivityCounts PreviousTotals,
    IReadOnlyList<TopicProfile> Topics,
    ActivityCounts Untopiced,
    int CheckinMinutes,
    int ActiveDays,
    double UntopicedShare,
    IReadOnlyList<string> Summary,
    IReadOnlyList<string> Hints)
{
    /// <summary>是否没有任何可用信号（此时不应生成学习计划）。</summary>
    /// <returns>true 表示全窗口零活动。</returns>
    public bool IsEmpty() => Totals.IsEmpty();
}

/// <summary>
/// 画像快照的容量与保留口径。放在领域层，是因为应用层（夜间任务）与基础设施层（存储）
/// 都需要它——写在存储实现里会让应用层反向依赖 Infrastructure。
/// </summary>
public static class LearningProfileLimits
{
    /// <summary>历史快照保留天数。再久的每日快照对趋势没有帮助，只会把表涨成没人敢删的垃圾。</summary>
    public const int RetentionDays = 400;

    /// <summary>单次最多返回多少份快照。</summary>
    public const int MaxSnapshots = 400;
}

/// <summary>
/// 学习画像的存储端口（写快照 + 读最新）。
///
/// <para>
/// 画像按「知识库 + 本地日期」唯一：同一天重复重建只覆盖，不追加。
/// 这样夜间任务重跑不会把历史撑成一天多行，也需要额外的去重逻辑。
/// </para>
/// </summary>
public interface ILearningProfileStore
{
    /// <summary>建表。结构检查由 <c>SchemaStamp</c> 决定是否跳过。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="ensureSchema">是否执行 DDL。</param>
    Task InitializeAsync(CancellationToken cancellationToken, bool ensureSchema = true);

    /// <summary>写入（或覆盖同日）快照。</summary>
    /// <param name="profile">画像。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SaveAsync(LearningProfile profile, CancellationToken cancellationToken);

    /// <summary>读取最新的快照；没有则返回 null。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<LearningProfile?> GetLatestAsync(Guid knowledgeBaseId, CancellationToken cancellationToken);

    /// <summary>读取最近的若干快照（按日期倒序），用于趋势展示与审计。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="limit">最多返回条数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<LearningProfile>> ListRecentAsync(
        Guid knowledgeBaseId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>清理早于指定日期的快照；返回删除条数。</summary>
    /// <param name="before">保留该日期及之后的快照。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<int> DeleteBeforeAsync(DateOnly before, CancellationToken cancellationToken);
}
