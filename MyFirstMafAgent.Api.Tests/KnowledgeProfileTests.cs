using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 学习画像（N3）提炼规则的回归测试。
///
/// <para>
/// 画像是「学习计划」的唯一事实来源，所以这里的断言全部盯着"数字有没有被算错"：
/// 占比是否被重复除、主攻方向会不会指给一个已经停掉的专题、总结会不会超出条数上限。
/// 这些错误都不会抛异常，只会产出一份看起来很合理的错画像。
/// </para>
/// </summary>
public sealed class KnowledgeProfileTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 10, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateOnly Today = new(2026, 11, 23);
    private static readonly Guid KnowledgeBaseId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly Guid CSharp = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Rust = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid Idle = Guid.Parse("cccccccc-0000-0000-0000-000000000003");

    [Fact]
    public void An_empty_report_produces_an_empty_profile_with_an_explanation()
    {
        var profile = ProfileBuilder.Build(Report(), Today, Now);

        Assert.True(profile.IsEmpty());
        Assert.Empty(profile.Topics);
        Assert.Contains(profile.Summary, line => line.Contains("没有任何活动"));
        Assert.Equal(Today, profile.ProfileDate);
    }

    [Fact]
    public void Share_comes_straight_from_the_report_and_is_not_divided_again()
    {
        // 回归：早期版本把报告里已经是"占比"的 Score 又除了一次全库总分，
        // 于是 0.5 变成了 0.5/9 这种荒谬的数，画像看上去像"几乎没在这个专题上花时间"。
        var profile = ProfileBuilder.Build(
            Report(
                totals: new ActivityCounts(0, 0, 6),
                topics: [Topic(CSharp, "C#", score: 0.5, counts: new ActivityCounts(0, 0, 3))]),
            Today,
            Now);

        Assert.Equal(0.5, profile.Topics[0].Share, 4);
        Assert.Equal(9, profile.Topics[0].Weight); // 3 次提问 × 3
    }

    [Fact]
    public void The_top_topic_becomes_the_main_direction_when_it_dominates()
    {
        var profile = ProfileBuilder.Build(
            Report(
                totals: new ActivityCounts(0, 0, 4),
                topics:
                [
                    Topic(CSharp, "C#", score: 0.75, counts: new ActivityCounts(0, 0, 3)),
                    Topic(Rust, "Rust", score: 0.25, counts: new ActivityCounts(0, 0, 1)),
                ]),
            Today,
            Now);

        Assert.Equal(ProfileFocus.Main, profile.Topics[0].Focus);
        Assert.Equal(1, profile.Topics[0].Rank);
        Assert.Contains(profile.Summary, line => line.Contains("C#") && line.Contains("75%"));
    }

    [Fact]
    public void A_weak_leader_is_not_dressed_up_as_a_main_direction()
    {
        // 第一名只占 20%：这是"什么都碰一点"，不是主攻方向。
        var profile = ProfileBuilder.Build(
            Report(
                totals: new ActivityCounts(0, 0, 5),
                topics: [Topic(CSharp, "C#", score: 0.2, counts: new ActivityCounts(0, 0, 1))]),
            Today,
            Now);

        Assert.NotEqual(ProfileFocus.Main, profile.Topics[0].Focus);
        Assert.Contains(profile.Summary, line => line.Contains("比较分散"));
    }

    [Fact]
    public void A_topic_that_went_silent_is_dormant_even_if_it_used_to_lead()
    {
        // 这条最关键：如果按"历史总分"排，一个已经停掉的专题会被判成主攻，
        // 学习计划就会继续往一个已经不学的东西上加时间。
        var profile = ProfileBuilder.Build(
            Report(
                totals: new ActivityCounts(0, 0, 4),
                topics:
                [
                    Topic(CSharp, "C#", score: 0.8, counts: ActivityCounts.Empty, previous: new ActivityCounts(0, 0, 8), trend: ActivityTrends.Down),
                    Topic(Rust, "Rust", score: 0.2, counts: new ActivityCounts(0, 0, 1)),
                ]),
            Today,
            Now);

        Assert.Equal(ProfileFocus.Dormant, profile.Topics[0].Focus);
        Assert.Contains(profile.Summary, line => line.Contains("完全没动"));
    }

    [Fact]
    public void Trend_lives_in_its_own_field_and_is_not_overwritten_by_the_role()
    {
        // 一个专题完全可能既是主攻方向又在升温。合并成一个枚举必然丢掉一半信息，
        // 所以 Focus 只讲结构角色，升降交给 Trend。
        var profile = ProfileBuilder.Build(
            Report(
                totals: new ActivityCounts(0, 0, 4),
                topics:
                [
                    Topic(Rust, "Rust", score: 0.5, counts: new ActivityCounts(0, 0, 2), trend: ActivityTrends.Up),
                    Topic(CSharp, "C#", score: 0.5, counts: new ActivityCounts(0, 0, 2), trend: ActivityTrends.Down),
                ]),
            Today,
            Now);

        Assert.Equal(ProfileFocus.Main, profile.Topics[0].Focus);
        Assert.Equal(ActivityTrends.Up, profile.Topics[0].Trend);
        Assert.Equal(ProfileFocus.Steady, profile.Topics[1].Focus);
        Assert.Equal(ActivityTrends.Down, profile.Topics[1].Trend);
    }

    [Fact]
    public void Rising_topics_are_mentioned_even_when_they_are_not_the_leader()
    {
        var profile = ProfileBuilder.Build(
            Report(
                totals: new ActivityCounts(0, 0, 6),
                topics:
                [
                    Topic(CSharp, "C#", score: 0.66, counts: new ActivityCounts(0, 0, 4)),
                    Topic(Rust, "Rust", score: 0.33, counts: new ActivityCounts(0, 0, 2), trend: ActivityTrends.Up),
                ]),
            Today,
            Now);

        Assert.Contains(profile.Summary, line => line.Contains("Rust") && line.Contains("更活跃"));
    }

    [Fact]
    public void Untopiced_activity_is_reported_as_a_share_of_the_whole_library()
    {
        var profile = ProfileBuilder.Build(
            Report(
                totals: new ActivityCounts(0, 0, 4),
                topics: [Topic(CSharp, "C#", score: 0.25, counts: new ActivityCounts(0, 0, 1))],
                untopiced: new ActivityCounts(0, 0, 3)),
            Today,
            Now);

        // 分母包含未归类：3/4，而不是"占已归类活动的一半"。
        Assert.Equal(0.75, profile.UntopicedShare, 4);
        Assert.Contains(profile.Summary, line => line.Contains("还没归入专题"));
    }

    [Fact]
    public void Untopiced_share_is_zero_when_there_is_no_activity_at_all()
    {
        var profile = ProfileBuilder.Build(Report(), Today, Now);
        Assert.Equal(0, profile.UntopicedShare);
    }

    [Fact]
    public void Summary_never_exceeds_the_cap()
    {
        var profile = ProfileBuilder.Build(
            Report(
                totals: new ActivityCounts(0, 0, 20),
                topics:
                [
                    Topic(CSharp, "C#", score: 0.1, counts: new ActivityCounts(0, 0, 1), trend: ActivityTrends.Up),
                    Topic(Rust, "Rust", score: 0.1, counts: ActivityCounts.Empty, previous: new ActivityCounts(0, 0, 3), trend: ActivityTrends.Down),
                ],
                untopiced: new ActivityCounts(0, 0, 18),
                checkinMinutes: 120,
                activeDays: 3),
            Today,
            Now);

        Assert.True(
            profile.Summary.Count <= ProfileBuilder.MaxSummaryLines,
            $"总结 {profile.Summary.Count} 条，超过上限 {ProfileBuilder.MaxSummaryLines}");
        Assert.NotEmpty(profile.Summary);
    }

    [Fact]
    public void Topics_are_capped_so_the_prompt_cannot_grow_without_bound()
    {
        var topics = Enumerable.Range(0, 20)
            .Select(index => Topic(Guid.NewGuid(), $"专题{index}", score: 0.02, counts: new ActivityCounts(0, 0, 1)))
            .ToList();

        var profile = ProfileBuilder.Build(
            Report(totals: new ActivityCounts(0, 0, 20), topics: topics),
            Today,
            Now);

        Assert.True(profile.Topics.Count <= ProfileBuilder.MaxTopics);
        // 名次必须连续，前端直接拿它当序号显示。
        Assert.Equal(Enumerable.Range(1, profile.Topics.Count), profile.Topics.Select(topic => topic.Rank));
    }

    [Fact]
    public void Report_hints_are_carried_over_so_caveats_are_not_lost()
    {
        var profile = ProfileBuilder.Build(
            Report(hints: ["打卡时长是全库口径，无法按专题拆分。"]),
            Today,
            Now);

        Assert.Contains("打卡时长是全库口径，无法按专题拆分。", profile.Hints);
    }

    [Fact]
    public void Checkin_minutes_and_active_days_survive_the_distillation()
    {
        var profile = ProfileBuilder.Build(Report(checkinMinutes: 95, activeDays: 4), Today, Now);

        Assert.Equal(95, profile.CheckinMinutes);
        Assert.Equal(4, profile.ActiveDays);
    }

    [Fact]
    public void Every_documented_focus_label_is_reachable_and_valid()
    {
        Assert.True(ProfileFocus.IsValid(ProfileFocus.Main));
        Assert.True(ProfileFocus.IsValid(ProfileFocus.Steady));
        Assert.True(ProfileFocus.IsValid(ProfileFocus.Dormant));
        Assert.False(ProfileFocus.IsValid("rising"));
        Assert.False(ProfileFocus.IsValid(null));
    }

    // ---------- 构造辅助 ----------

    private static KnowledgeActivityReport Report(
        ActivityCounts? totals = null,
        IReadOnlyList<TopicActivity>? topics = null,
        ActivityCounts? untopiced = null,
        int checkinMinutes = 0,
        int activeDays = 0,
        IReadOnlyList<string>? hints = null) => new(
        KnowledgeBaseId,
        WindowDays: 30,
        GeneratedAt: Now,
        Totals: totals ?? ActivityCounts.Empty,
        PreviousTotals: ActivityCounts.Empty,
        Topics: topics ?? [],
        Untopiced: untopiced ?? ActivityCounts.Empty,
        Series: [],
        CheckinMinutes: checkinMinutes,
        ActiveDays: activeDays,
        Hints: hints ?? []);

    private static TopicActivity Topic(
        Guid id,
        string name,
        double score,
        ActivityCounts counts,
        ActivityCounts? previous = null,
        string trend = ActivityTrends.Flat) => new(
        id,
        name,
        score,
        counts,
        previous ?? ActivityCounts.Empty,
        trend,
        Now.AddHours(-1));
}
