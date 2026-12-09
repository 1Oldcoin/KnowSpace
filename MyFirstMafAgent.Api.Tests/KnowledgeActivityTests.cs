using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 知识库活跃度（数据聚合 + 打分 + 趋势 + 归属）的回归测试。
///
/// <para>
/// 这一层全部是纯计算，所以测试不碰数据库、不依赖本机时区、不看当前时间——
/// 这三样恰好是"算错了也不会报错、只会悄悄给出错的数字"的来源。
/// </para>
/// </summary>
public sealed class KnowledgeActivityTests
{
    /// <summary>固定 +08:00，避免测试结果随运行机器时区漂移。</summary>
    private static readonly TimeZoneInfo Utc8 = TimeZoneInfo.CreateCustomTimeZone(
        "test-utc8", TimeSpan.FromHours(8), "test-utc8", "test-utc8");

    /// <summary>固定"现在"：2026-11-22 20:00 (UTC+8)。</summary>
    private static readonly DateTimeOffset Now =
        new(2026, 11, 22, 20, 0, 0, TimeSpan.FromHours(8));

    private static readonly Guid TopicA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid TopicB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    [Fact]
    public void Weighting_follows_the_documented_3_2_1_rule()
    {
        Assert.Equal(1, ActivityScoring.Weight(new ActivityCounts(1, 0, 0)));
        Assert.Equal(2, ActivityScoring.Weight(new ActivityCounts(0, 1, 0)));
        Assert.Equal(3, ActivityScoring.Weight(new ActivityCounts(0, 0, 1)));
        // 一次提问 = 一篇笔记 + 一份资料，这是"上传最不可信"的量化表达。
        Assert.Equal(3, ActivityScoring.Weight(new ActivityCounts(1, 1, 0)));
        Assert.Equal(6, ActivityScoring.Weight(new ActivityCounts(0, 0, 2)));
    }

    [Fact]
    public void Share_is_zero_when_there_is_nothing_to_divide()
    {
        Assert.Equal(0, ActivityScoring.Share(0, 0));
        Assert.Equal(0.5, ActivityScoring.Share(3, 6));
    }

    [Fact]
    public void A_topic_score_uses_untopiced_activity_as_part_of_the_denominator()
    {
        var events = new List<ActivityEvent>
        {
            new(Now.AddHours(-1), TopicA, ActivityKind.Question),  // 3
            new(Now.AddHours(-2), null, ActivityKind.Document)     // 1，未归类
        };

        var report = Aggregate(events, days: 7, topics: [new(TopicA, "C#")]);

        var topic = Assert.Single(report.Topics);
        // 3 / (3 + 1) = 0.75：未归类不该被悄悄去掉，否则占比之和会超过 100%。
        Assert.Equal(0.75, topic.Score);
        Assert.Equal(new ActivityCounts(0, 0, 1), topic.Counts);
        Assert.Equal(new ActivityCounts(1, 0, 0), report.Untopiced);
    }

    [Fact]
    public void Trend_is_new_when_the_previous_window_had_no_activity()
    {
        var events = new List<ActivityEvent> { new(Now.AddHours(-1), TopicA, ActivityKind.Note) };

        var report = Aggregate(events, days: 7, topics: [new(TopicA, "C#")]);

        Assert.Equal(ActivityTrends.New, report.Topics[0].Trend);
        Assert.True(report.PreviousTotals.IsEmpty());
    }

    [Fact]
    public void Trend_stays_flat_when_both_windows_are_tiny_samples()
    {
        // 上一窗口 1 份资料(1)、本窗口 2 份资料(2)：差 100%，但样本量根本不足以谈"升温"。
        var events = new List<ActivityEvent>
        {
            new(Now.AddDays(-1), TopicA, ActivityKind.Document),
            new(Now.AddDays(-2), TopicA, ActivityKind.Document),
            new(Now.AddDays(-9), TopicA, ActivityKind.Document)
        };

        var report = Aggregate(events, days: 7, topics: [new(TopicA, "C#")]);

        Assert.Equal(ActivityTrends.Flat, report.Topics[0].Trend);
    }

    [Fact]
    public void Trend_reports_up_when_the_growth_exceeds_the_threshold_on_real_volume()
    {
        var events = new List<ActivityEvent>();
        for (var index = 0; index < 8; index++) events.Add(new(Now.AddDays(-1), TopicA, ActivityKind.Question));
        for (var index = 0; index < 2; index++) events.Add(new(Now.AddDays(-9), TopicA, ActivityKind.Question));

        var report = Aggregate(events, days: 7, topics: [new(TopicA, "C#")]);

        Assert.Equal(ActivityTrends.Up, report.Topics[0].Trend);
        Assert.Equal(2, report.Topics[0].PreviousCounts.Questions);
    }

    [Fact]
    public void Events_older_than_twice_the_window_are_ignored_entirely()
    {
        var events = new List<ActivityEvent>
        {
            new(Now.AddDays(-1), TopicA, ActivityKind.Document),
            // 15 天前：既不在 7 天窗口内，也不在等长的上一窗口内。
            new(Now.AddDays(-15), TopicA, ActivityKind.Question)
        };

        var report = Aggregate(events, days: 7, topics: [new(TopicA, "C#")]);

        Assert.Equal(new ActivityCounts(1, 0, 0), report.Totals);
        Assert.Equal(ActivityCounts.Empty, report.PreviousTotals);
    }

    [Fact]
    public void Topics_are_ordered_by_score_then_by_recency_and_truncated()
    {
        var topics = new List<TopicRef>();
        var events = new List<ActivityEvent>();

        for (var index = 0; index < 12; index++)
        {
            var id = Guid.Parse($"cccccccc-0000-0000-0000-{index:D12}");
            topics.Add(new TopicRef(id, $"专题{index}"));
            // 越靠后的专题活动越少：得分应当依次递减。
            for (var count = 0; count <= 12 - index; count++)
            {
                events.Add(new(Now.AddHours(-(index + 1)), id, ActivityKind.Question));
            }
        }

        var report = Aggregate(events, days: 7, topics: topics);

        Assert.Equal(ActivityAggregator.MaxTopics, report.Topics.Count);
        Assert.Equal("专题0", report.Topics[0].Name);
        Assert.True(report.Topics[0].Score > report.Topics[^1].Score);
    }

    [Fact]
    public void Series_covers_every_day_up_to_today_in_the_given_zone()
    {
        var events = new List<ActivityEvent>
        {
            new(Now.AddHours(-1), TopicA, ActivityKind.Document)
        };

        var report = Aggregate(events, days: 5, topics: [new(TopicA, "C#")]);

        Assert.Equal(5, report.Series.Count);
        Assert.Equal(new DateOnly(2026, 11, 18), report.Series[0].Date);
        Assert.Equal(new DateOnly(2026, 11, 22), report.Series[^1].Date);
        Assert.Equal(new ActivityCounts(1, 0, 0), report.Series[^1].Counts);
    }

    [Fact]
    public void Series_is_capped_so_a_huge_window_cannot_blow_up_the_chart()
    {
        var report = Aggregate([], days: 365, topics: []);

        Assert.Equal(ActivityAggregator.MaxSeriesDays, report.Series.Count);
    }

    [Fact]
    public void Hints_explain_missing_checkins_and_untopiced_activity()
    {
        var events = new List<ActivityEvent> { new(Now.AddHours(-1), null, ActivityKind.Document) };

        var report = Aggregate(events, days: 7, topics: [], checkinMinutes: 0);

        Assert.Contains(report.Hints, hint => hint.Contains("打卡", StringComparison.Ordinal));
        Assert.Contains(report.Hints, hint => hint.Contains("未归类", StringComparison.Ordinal));
    }

    [Fact]
    public void An_empty_window_says_so_instead_of_listing_zeroes()
    {
        var report = Aggregate([], days: 30, topics: []);

        Assert.True(report.Totals.IsEmpty());
        Assert.Empty(report.Topics);
        Assert.Single(report.Hints);
        Assert.Contains("没有活动", report.Hints[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_deleted_topic_is_named_explicitly_instead_of_being_dropped()
    {
        var events = new List<ActivityEvent> { new(Now.AddHours(-1), TopicB, ActivityKind.Question) };

        // 只登记 TopicA，模拟 TopicB 已被删除但活动记录还在。
        var report = Aggregate(events, days: 7, topics: [new(TopicA, "C#")]);

        Assert.Equal("已删除的专题", Assert.Single(report.Topics).Name);
    }

    [Fact]
    public void Question_topic_comes_from_the_majority_vote_of_its_citations()
    {
        var docA1 = Guid.NewGuid();
        var docA2 = Guid.NewGuid();
        var docB = Guid.NewGuid();
        var map = new Dictionary<Guid, Guid?>
        {
            [docA1] = TopicA,
            [docA2] = TopicA,
            [docB] = TopicB
        };

        var citations = $$"""
            [{"documentId":"{{docA1}}"},{"documentId":"{{docB}}"},{"documentId":"{{docA2}}"}]
            """;

        Assert.Equal(TopicA, ActivityAttribution.ResolveCitationTopic(citations, map));
    }

    [Fact]
    public void Malformed_or_empty_citations_fall_back_to_untopiced()
    {
        var map = new Dictionary<Guid, Guid?> { [Guid.NewGuid()] = TopicA };

        Assert.Null(ActivityAttribution.ResolveCitationTopic(null, map));
        Assert.Null(ActivityAttribution.ResolveCitationTopic("   ", map));
        Assert.Null(ActivityAttribution.ResolveCitationTopic("not json", map));
        Assert.Null(ActivityAttribution.ResolveCitationTopic("{\"documentId\":\"x\"}", map));
        Assert.Null(ActivityAttribution.ResolveCitationTopic("[{\"documentId\":123}]", map));
    }

    [Fact]
    public void Citations_pointing_at_deleted_documents_are_ignored()
    {
        var deleted = Guid.NewGuid();
        var map = new Dictionary<Guid, Guid?> { [Guid.NewGuid()] = TopicB };

        var citations = $$"""[{"documentId":"{{deleted}}"}]""";

        Assert.Null(ActivityAttribution.ResolveCitationTopic(citations, map));
    }

    [Fact]
    public void A_note_without_its_own_topic_falls_back_to_its_first_resolved_source()
    {
        var unresolved = Guid.NewGuid();
        var withTopic = Guid.NewGuid();
        var map = new Dictionary<Guid, Guid?>
        {
            [unresolved] = null,
            [withTopic] = TopicB
        };

        var sources = $"{unresolved}:3 {withTopic}:7";

        Assert.Equal(TopicB, ActivityAttribution.ResolveSourceTopic(sources, map));
        Assert.Null(ActivityAttribution.ResolveSourceTopic(null, map));
        Assert.Null(ActivityAttribution.ResolveSourceTopic("not-a-guid:1", map));
    }

    [Fact]
    public void A_missing_knowledge_base_is_reported_rather_than_aggregated()
    {
        // ActivityRawData.Missing 是端点映射 404 的依据；这里钉住它确实带着 false 标记。
        Assert.False(ActivityRawData.Missing.KnowledgeBaseExists);
        Assert.Empty(ActivityRawData.Missing.Events);
    }

    /// <summary>用固定时区与固定"现在"聚合，避免测试随机器漂移。</summary>
    /// <param name="events">原始活动。</param>
    /// <param name="days">窗口天数。</param>
    /// <param name="topics">专题清单。</param>
    /// <param name="checkinMinutes">打卡分钟数。</param>
    /// <returns>活跃度报告。</returns>
    private static KnowledgeActivityReport Aggregate(
        IEnumerable<ActivityEvent> events,
        int days,
        IReadOnlyList<TopicRef> topics,
        int checkinMinutes = 0) =>
        ActivityAggregator.Aggregate(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            new ActivityRawData(events.ToList(), topics, checkinMinutes, ActiveDays: 0, KnowledgeBaseExists: true),
            days,
            Now,
            Utc8);
}
