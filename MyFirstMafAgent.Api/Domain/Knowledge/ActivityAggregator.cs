namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>
/// 活跃度打分与趋势判断的纯函数集合。
///
/// <para>
/// <b>为什么权重是 3 / 2 / 1 而不是相等</b>：三类信号证明的"意愿"强度完全不同。
/// 提问需要人真的去想一个问题；笔记需要人主动提炼；上传只需要把文件拖进来——
/// 从某个仓库一次搬 200 份资料会被等权公式读成"狂热喜欢这个主题"，
/// 但用户可能根本没看过。所以这里刻意让上传的权重最低，
/// 并在报告里把公式原样告诉用户，方便他判断结果可不可信。
/// </para>
/// </summary>
public static class ActivityScoring
{
    /// <summary>一次提问的权重。</summary>
    public const int QuestionWeight = 3;

    /// <summary>一篇笔记的权重。</summary>
    public const int NoteWeight = 2;

    /// <summary>一份资料的权重。</summary>
    public const int DocumentWeight = 1;

    /// <summary>变化幅度达到该比例才判定为上升/下降。</summary>
    public const double TrendThreshold = 0.2;

    /// <summary>两个窗口的加权量都低于该值时不下趋势结论，避免"1 次变 2 次"被读成翻倍。</summary>
    public const int MinTrendEvidence = 3;

    /// <summary>计算加权总量。</summary>
    /// <param name="counts">三类计数。</param>
    /// <returns>加权和。</returns>
    public static int Weight(ActivityCounts counts) =>
        (counts.Documents * DocumentWeight) + (counts.Notes * NoteWeight) + (counts.Questions * QuestionWeight);

    /// <summary>按加权量计算部分占整体的比例。</summary>
    /// <param name="part">部分加权量。</param>
    /// <param name="total">整体加权量；为 0 时返回 0。</param>
    /// <returns>0~1 的比例，保留 4 位小数。</returns>
    public static double Share(int part, int total) =>
        total <= 0 ? 0 : Math.Round((double)part / total, 4, MidpointRounding.AwayFromZero);

    /// <summary>对比两个窗口的加权量，给出趋势。</summary>
    /// <param name="current">本窗口计数。</param>
    /// <param name="previous">上一窗口计数。</param>
    /// <returns><see cref="ActivityTrends"/> 中的取值。</returns>
    public static string Trend(ActivityCounts current, ActivityCounts previous)
    {
        var now = Weight(current);
        var before = Weight(previous);

        if (before == 0) return now == 0 ? ActivityTrends.Flat : ActivityTrends.New;
        if (now == 0) return ActivityTrends.Down;
        // 样本太小不下结论：两份资料变三份资料不是"上升 50%"。
        if (now < MinTrendEvidence && before < MinTrendEvidence) return ActivityTrends.Flat;

        var delta = (double)(now - before) / before;
        if (delta >= TrendThreshold) return ActivityTrends.Up;
        if (delta <= -TrendThreshold) return ActivityTrends.Down;
        return ActivityTrends.Flat;
    }
}

/// <summary>
/// 把原始活动聚合成 <see cref="KnowledgeActivityReport"/>。
///
/// <para>
/// 全流程是纯计算：不读数据库、不取当前时间、不依赖本机时区（时区可注入）。
/// 这是本项目"领域层可脱库穷举测试"的既有做法，也让"窗口切分写错"
/// 这类最容易出错又最难在生产上察觉的 bug 有地方钉住。
/// </para>
/// </summary>
public static class ActivityAggregator
{
    /// <summary>报告里最多列出多少个专题；长尾留在 <c>untopiced</c> 之外但不上榜。</summary>
    public const int MaxTopics = 8;

    /// <summary>每日序列最多多少天，避免 <c>days=365</c> 时把图表撑爆。</summary>
    public const int MaxSeriesDays = 120;

    /// <summary>给用户看的口径提示最多几条，多了就没人读。</summary>
    private const int MaxHints = 4;

    /// <summary>聚合。</summary>
    /// <param name="knowledgeBaseId">报告归属的知识库。</param>
    /// <param name="raw">数据层读到的原始数据。</param>
    /// <param name="windowDays">窗口天数（含今天）；会被夹到 1~365。</param>
    /// <param name="now">窗口右端点。</param>
    /// <param name="timeZone">按哪个时区归日；默认本机。</param>
    /// <returns>活跃度报告。</returns>
    public static KnowledgeActivityReport Aggregate(
        Guid knowledgeBaseId,
        ActivityRawData raw,
        int windowDays,
        DateTimeOffset now,
        TimeZoneInfo? timeZone = null)
    {
        var zone = timeZone ?? TimeZoneInfo.Local;
        var days = Math.Clamp(windowDays, 1, 365);
        var windowStart = now.AddDays(-days);
        var previousStart = now.AddDays(-(2 * days));

        var topicNames = new Dictionary<Guid, string>();
        foreach (var topic in raw.Topics) topicNames[topic.Id] = topic.Name;

        var current = new Dictionary<Guid, Bucket>();
        var previous = new Dictionary<Guid, Bucket>();
        var currentUntopiced = new Bucket();
        var previousUntopiced = new Bucket();
        var totals = new Bucket();
        var previousTotals = new Bucket();
        var perDay = new Dictionary<DateOnly, Bucket>();

        foreach (var item in raw.Events)
        {
            if (item.At > now || item.At <= previousStart) continue;

            var isCurrent = item.At > windowStart;
            var buckets = isCurrent ? current : previous;
            var (totalBucket, untopicedBucket) = isCurrent
                ? (totals, currentUntopiced)
                : (previousTotals, previousUntopiced);

            totalBucket.Add(item.Kind, item.At);
            if (item.TopicId is { } topicId)
            {
                if (!buckets.TryGetValue(topicId, out var bucket))
                {
                    bucket = new Bucket();
                    buckets[topicId] = bucket;
                }

                bucket.Add(item.Kind, item.At);
            }
            else
            {
                untopicedBucket.Add(item.Kind, item.At);
            }

            if (!isCurrent) continue;
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(item.At, zone).DateTime);
            if (!perDay.TryGetValue(localDate, out var dayBucket))
            {
                dayBucket = new Bucket();
                perDay[localDate] = dayBucket;
            }

            dayBucket.Add(item.Kind, item.At);
        }

        var totalWeighted = totals.Counts.Weighted();
        var topics = new List<TopicActivity>(current.Count);
        foreach (var (topicId, bucket) in current)
        {
            var counts = bucket.Counts;
            var previousCounts = previous.TryGetValue(topicId, out var before) ? before.Counts : ActivityCounts.Empty;
            topics.Add(new TopicActivity(
                topicId,
                topicNames.TryGetValue(topicId, out var name) ? name : "已删除的专题",
                ActivityScoring.Share(counts.Weighted(), totalWeighted),
                counts,
                previousCounts,
                ActivityScoring.Trend(counts, previousCounts),
                bucket.Last ?? now));
        }

        topics.Sort(static (left, right) =>
        {
            var byScore = right.Score.CompareTo(left.Score);
            return byScore != 0 ? byScore : right.LastActiveAt.CompareTo(left.LastActiveAt);
        });

        if (topics.Count > MaxTopics) topics.RemoveRange(MaxTopics, topics.Count - MaxTopics);

        return new KnowledgeActivityReport(
            knowledgeBaseId,
            days,
            now,
            totals.Counts,
            previousTotals.Counts,
            topics,
            currentUntopiced.Counts,
            BuildSeries(perDay, now, days, zone),
            Math.Max(0, raw.CheckinMinutes),
            Math.Max(0, raw.ActiveDays),
            BuildHints(totals.Counts, currentUntopiced.Counts, topics, raw.CheckinMinutes, days));
    }

    /// <summary>按本地日期补齐序列（没有活动的日子补 0，否则前端柱状图会错位）。</summary>
    /// <param name="perDay">已归日的计数。</param>
    /// <param name="now">窗口右端点。</param>
    /// <param name="days">窗口天数。</param>
    /// <param name="zone">用于确定"今天"的时区。</param>
    /// <returns>从旧到新的每日计数。</returns>
    private static IReadOnlyList<ActivityDay> BuildSeries(
        Dictionary<DateOnly, Bucket> perDay,
        DateTimeOffset now,
        int days,
        TimeZoneInfo zone)
    {
        var length = Math.Min(days, MaxSeriesDays);
        var endDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var series = new List<ActivityDay>(length);

        for (var offset = length - 1; offset >= 0; offset--)
        {
            var date = endDate.AddDays(-offset);
            series.Add(new ActivityDay(
                date,
                perDay.TryGetValue(date, out var bucket) ? bucket.Counts : ActivityCounts.Empty));
        }

        return series;
    }

    /// <summary>
    /// 生成口径说明。
    ///
    /// <para>
    /// 这些提示不是装饰：任何一个统计页最容易被误读成"结论"，
    /// 把"打卡是全库口径"「这些资料还没写过笔记」直接写出来，比事后解释便宜。
    /// </para>
    /// </summary>
    /// <param name="totals">本窗口总计。</param>
    /// <param name="untopiced">未归类计数。</param>
    /// <param name="topics">榜单（已排序、已截断）。</param>
    /// <param name="checkinMinutes">打卡分钟数（全库）。</param>
    /// <param name="days">窗口天数。</param>
    /// <returns>至多 <see cref="MaxHints"/> 条提示。</returns>
    private static IReadOnlyList<string> BuildHints(
        ActivityCounts totals,
        ActivityCounts untopiced,
        List<TopicActivity> topics,
        int checkinMinutes,
        int days)
    {
        var hints = new List<string>(MaxHints);

        if (totals.IsEmpty())
        {
            hints.Add($"近 {days} 天既没有新资料、也没有笔记和提问，这份报告只能说明「没有活动」。");
            return hints;
        }

        if (checkinMinutes <= 0)
            hints.Add($"近 {days} 天没有打卡记录，热度只按资料、笔记与提问统计。");
        else
            hints.Add("打卡时长是全库口径，无法按专题拆分，因此不参与专题得分。");

        var unordered = untopiced.Documents + untopiced.Notes + untopiced.Questions;
        if (unordered > 0)
        {
            // 具体数字由 report.Untopiced 单独展示，这里只给"该怎么办"，避免同一句话出现两遍。
            hints.Add("未归类的活动不会出现在上面的榜单里，给它们建个专题就能上榜。");
        }

        var idle = topics.FirstOrDefault(
            topic => topic.Counts.Documents > 0 && topic.Counts.Notes == 0 && topic.Counts.Questions == 0);
        if (idle is not null)
            hints.Add($"「{idle.Name}」只存了 {idle.Counts.Documents} 份资料，还没有笔记或提问。");

        return hints;
    }

    /// <summary>
    /// 窗口内的累计值。
    ///
    /// <para>刻意用可变类而不是 record：聚合过程会反复累加，每次 new 一个记录纯属浪费。</para>
    /// </summary>
    private sealed class Bucket
    {
        /// <summary>本窗口最后一次活动时间。</summary>
        public DateTimeOffset? Last { get; private set; }

        /// <summary>累加一条活动。</summary>
        /// <param name="kind">信号类型。</param>
        /// <param name="at">发生时间。</param>
        public void Add(ActivityKind kind, DateTimeOffset at)
        {
            switch (kind)
            {
                case ActivityKind.Document:
                    Documents++;
                    break;
                case ActivityKind.Note:
                    Notes++;
                    break;
                case ActivityKind.Question:
                    Questions++;
                    break;
                default:
                    // 未知类型不计入：宁可少算，也不要把未来的新信号混进当前口径。
                    return;
            }

            if (Last is null || at > Last) Last = at;
        }

        /// <summary>资料数。</summary>
        public int Documents { get; private set; }

        /// <summary>笔记数。</summary>
        public int Notes { get; private set; }

        /// <summary>提问数。</summary>
        public int Questions { get; private set; }

        /// <summary>转成不可变计数。</summary>
        public ActivityCounts Counts => new(Documents, Notes, Questions);
    }
}
