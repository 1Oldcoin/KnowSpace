namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>
/// 把活跃度报告提炼成学习画像。
///
/// <para>
/// 纯函数：不读库、不取时间、不看时区（本地日期由调用方算好传进来）。
/// 这一点是刻意的——画像是后面「学习计划」的事实来源，
/// "画像里说我主攻什么"算错了不会有任何报错，只会得到一份看起来很合理的错计划。
/// 所以它必须能被穷举测试钉住。
/// </para>
/// </summary>
public static class ProfileBuilder
{
    /// <summary>画像里最多保留几个专题。再多对"分配时间"没有帮助，只会让提示词变长。</summary>
    public const int MaxTopics = 8;

    /// <summary>人话总结最多几条。</summary>
    public const int MaxSummaryLines = 4;

    /// <summary>算作「主攻」的最低占比。低于它的第一名只是"矮子里拔将军"，不该被当成方向。</summary>
    public const double MainShareThreshold = 0.25;

    /// <summary>
    /// 构建画像。
    /// </summary>
    /// <param name="report">活跃度报告（同一窗口）。</param>
    /// <param name="profileDate">画像所属的本地日期。</param>
    /// <param name="now">生成时刻。</param>
    /// <returns>画像。</returns>
    public static LearningProfile Build(KnowledgeActivityReport report, DateOnly profileDate, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(report);

        var topics = new List<TopicProfile>(Math.Min(report.Topics.Count, MaxTopics));
        var rank = 0;
        foreach (var topic in report.Topics)
        {
            if (topics.Count >= MaxTopics) break;
            rank++;

            topics.Add(new TopicProfile(
                topic.TopicId,
                topic.Name,
                rank,
                ActivityScoring.Weight(topic.Counts),
                // 报告里的 Score 已经是「占全库分值的比例」（分母含未归类），直接沿用，
                // 不要再除一次总分——那会把 0.45 算成 0.45/12 这样荒谬的数。
                topic.Score,
                topic.Counts,
                topic.PreviousCounts,
                topic.Trend,
                ClassifyFocus(topic, rank),
                topic.LastActiveAt));
        }

        var totalWeight = TotalWeight(report);
        var untopicedShare = totalWeight <= 0
            ? 0
            : Math.Round(ActivityScoring.Weight(report.Untopiced) / totalWeight, 4);

        return new LearningProfile(
            report.KnowledgeBaseId,
            report.WindowDays,
            profileDate,
            now,
            report.Totals,
            report.PreviousTotals,
            topics,
            report.Untopiced,
            report.CheckinMinutes,
            report.ActiveDays,
            untopicedShare,
            BuildSummary(report, topics, untopicedShare),
            report.Hints);
    }

    /// <summary>
    /// 判定专题的结构角色。
    ///
    /// <para>
    /// 顺序有讲究：先看"有没有完全停掉"，再看"是不是主攻"。
    /// 如果把主攻放前面，一个曾是主攻、这个窗口完全没动的专题会被标成「主攻」，
    /// 学习计划就会继续往一个已经不学的东西上加时间。
    /// </para>
    ///
    /// <para>
    /// 升降<b>不在</b>这里判定：那由独立的 <c>Trend</c> 字段表达，两者正交。
    /// </para>
    /// </summary>
    /// <param name="topic">专题活跃度。</param>
    /// <param name="rank">排名。</param>
    /// <returns>结构角色标签。</returns>
    private static string ClassifyFocus(TopicActivity topic, int rank)
    {
        if (topic.Counts.IsEmpty() && !topic.PreviousCounts.IsEmpty()) return ProfileFocus.Dormant;
        if (rank == 1 && topic.Score >= MainShareThreshold) return ProfileFocus.Main;
        return ProfileFocus.Steady;
    }

    /// <summary>全库加权得分，作为占比的分母（含未归类）。</summary>
    /// <param name="report">活跃度报告。</param>
    /// <returns>分母；零活动时返回 0，调用方须自行避免除零。</returns>
    private static double TotalWeight(KnowledgeActivityReport report) =>
        ActivityScoring.Weight(report.Totals);

    /// <summary>
    /// 生成人话总结。只陈述能被计数支撑的事实，不做评价、不给建议——
    /// 建议属于学习计划（N4），混在画像里会让用户分不清哪句是统计、哪句是模型说的。
    /// </summary>
    /// <param name="report">活跃度报告。</param>
    /// <param name="topics">已提炼的专题条目。</param>
    /// <param name="untopicedShare">未归类占比。</param>
    /// <returns>至多 <see cref="MaxSummaryLines"/> 条。</returns>
    private static IReadOnlyList<string> BuildSummary(
        KnowledgeActivityReport report,
        IReadOnlyList<TopicProfile> topics,
        double untopicedShare)
    {
        var lines = new List<string>(MaxSummaryLines);

        if (report.Totals.IsEmpty())
        {
            lines.Add($"最近 {report.WindowDays} 天没有任何活动，暂时无法形成画像。");
            return lines;
        }

        var main = topics.FirstOrDefault(topic => topic.Focus == ProfileFocus.Main);
        if (main is not null)
        {
            lines.Add($"最近 {report.WindowDays} 天最投入的是「{main.Name}」，占全部活动的 {Percent(main.Share)}。");
        }
        else if (topics.Count > 0)
        {
            lines.Add(
                $"最近 {report.WindowDays} 天的活动比较分散，排名第一的「{topics[0].Name}」也只占 {Percent(topics[0].Share)}。");
        }
        else
        {
            lines.Add($"最近 {report.WindowDays} 天有活动，但都还没归入专题。");
        }

        if (lines.Count < MaxSummaryLines)
        {
            var rising = topics.FirstOrDefault(topic => topic.Trend == ActivityTrends.Up && topic.Focus != ProfileFocus.Main);
            if (rising is not null) lines.Add($"「{rising.Name}」比上一个窗口更活跃。");
        }

        if (lines.Count < MaxSummaryLines)
        {
            var dormant = topics.FirstOrDefault(topic => topic.Focus == ProfileFocus.Dormant);
            if (dormant is not null) lines.Add($"「{dormant.Name}」上一个窗口还有记录，这个窗口完全没动。");
        }

        if (lines.Count < MaxSummaryLines && untopicedShare >= 0.5)
        {
            lines.Add($"{Percent(untopicedShare)} 的活动还没归入专题，建议先建专题；否则上面的分布只代表一半。");
        }

        if (lines.Count < MaxSummaryLines && report.CheckinMinutes > 0)
        {
            lines.Add($"窗口内打卡 {report.CheckinMinutes} 分钟，覆盖 {report.ActiveDays} 个活跃日（全库口径）。");
        }

        return lines;
    }

    /// <summary>把比例格式化成百分比。用整数百分比：画像是给人看的，不需要小数精度。</summary>
    /// <param name="value">0~1 的比例。</param>
    /// <returns>形如 <c>45%</c>。</returns>
    private static string Percent(double value) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Math.Round(value * 100):0}%");
}
