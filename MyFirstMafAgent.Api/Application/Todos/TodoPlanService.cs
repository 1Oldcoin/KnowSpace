using System.Globalization;
using System.Text;
using MyFirstMafAgent.Api.Application.Common;
using MyFirstMafAgent.Api.Application.Knowledge;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Domain.Todos;
using MyFirstMafAgent.Api.Models;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 学习计划待办：把「学习画像」当成事实、把模型当成排期器，产出<b>草稿</b>。
///
/// <para>
/// 三条边界，缺一条这个功能就会变成"看起来很聪明但没用的东西"：
/// </para>
/// <list type="number">
///   <item><description>
///     <b>事实只来自画像</b>：提示词里出现的每个专题名、占比都来自 N3 的计数，
///     模型只被允许在给定的专题里排时间。模型自己"想到"的学习方向一概不接受。
///   </description></item>
///   <item><description>
///     <b>永不写库</b>：和自然语言建待办一样走 parse → 用户确认 → <c>/batch</c>。
///     排期错了用户改两条就行，直接落库就只能一条条删。
///   </description></item>
///   <item><description>
///     <b>画像为空就明说</b>：没有足够记录时抛 <see cref="InvalidOperationException"/>（映射 409），
///     而不是让模型凭空编一份"每天学 2 小时 Python"的计划。
///   </description></item>
/// </list>
/// </summary>
/// <param name="modelClient">聊天模型客户端。</param>
/// <param name="profiles">学习画像服务（只读）。</param>
/// <param name="repository">待办仓储（只读，用于重复检测）。</param>
/// <param name="timeZone">时区；默认本机。</param>
/// <param name="timeProvider">时钟；默认系统时钟。</param>
/// <param name="logger">日志。</param>
public sealed class TodoPlanService(
    OpenAiCompatibleModelClient modelClient,
    LearningProfileService profiles,
    ITodoRepository repository,
    TimeZoneInfo? timeZone = null,
    TimeProvider? timeProvider = null,
    ILogger<TodoPlanService>? logger = null)
{
    /// <summary>用户附加要求的长度上限。计划靠画像，不靠长篇描述。</summary>
    private const int MaxHintChars = 500;

    /// <summary>窗口天数上限，与活跃度报告保持一致。</summary>
    public const int MaxWindowDays = KnowledgeActivityService.MaxWindowDays;

    /// <summary>
    /// 系统提示词。要点：只输出 JSON、只能排给定的专题、按占比分配次数、别编造。
    /// </summary>
    private const string SystemPrompt = """
        你是学习计划排期器。用户会给你一份「学习画像」（结构化的历史统计事实）和一句时间安排要求，
        你要把画像里提到的专题排成一份可以执行的周计划。

        规则：
        1. 只输出一个 JSON 数组，不要输出解释文字，不要输出 Markdown 代码围栏。
        2. 只能排画像里出现过的专题。绝对不要新增画像里没有的主题（哪怕你觉得它更有用）。
        3. 按占比分配次数：`focus` 为 main 的专题排得最多；`focus` 为 dormant 的专题最多排 1 次，
           且只用于"捡回来"，不要给它安排全面推进。
        4. `trend` 为 up 的专题可以比占比略多一点，`trend` 为 down 的略少一点。
        5. 每次学习的长度 25~90 分钟，用 eventTime 和 endTime 表示；同一时段不要重叠。
        6. 循环学习用 repeatMode="weekly" 并给出 weekdays（周一=1……周日=7）；
           一次性的用 repeatMode="none" 并给出 startDate（yyyy-MM-dd）。
        7. 时间一律 24 小时制 HH:mm；日期一律 yyyy-MM-dd。leadMinutes 默认 10。
        8. 总条数控制在 3~10 条。宁可少排几条可执行的，也不要排一张排不完的表。
        9. 用户的"每天最多 2 小时""只在周末"这类限制必须遵守；没提到的就按每次 45 分钟排。
        10. 如果画像显示活动都还没归入专题，就用画像里的总结文字作为计划标题的素材，
            但不要虚构具体的课程名或教材名。

        JSON 数组元素结构：
        {
          "title": "C# 基础 · 集合与泛型",
          "notes": "来自「C# 进阶」专题，占全部活动的 45%",
          "eventTime": "20:00",
          "endTime": "20:45",
          "repeatMode": "weekly",
          "weekdays": [1,3,5],
          "leadMinutes": 10,
          "startDate": null,
          "priority": 0
        }
        """;

    /// <summary>
    /// 生成学习计划草稿。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID（画像按库统计）。</param>
    /// <param name="windowDays">画像窗口天数；null 用默认值。</param>
    /// <param name="hint">用户附加的时间要求，可为空。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>草稿列表与一句结论。</returns>
    /// <exception cref="TodoValidationException">附加要求过长时抛出。</exception>
    /// <exception cref="NotFoundException">知识库不存在时抛出。</exception>
    /// <exception cref="InvalidOperationException">画像为空或模型输出不可解析时抛出（映射 409）。</exception>
    public async Task<TodoParseResult> CreatePlanAsync(
        Guid knowledgeBaseId,
        int? windowDays,
        string? hint,
        CancellationToken cancellationToken)
    {
        var extra = (hint ?? string.Empty).Trim();
        if (extra.Length > MaxHintChars)
            throw new TodoValidationException($"附加要求过长（{extra.Length} 字），最多 {MaxHintChars} 字。");

        var days = windowDays is >= 1 and <= MaxWindowDays ? windowDays : null;
        var profile = await profiles.GetAsync(knowledgeBaseId, days, cancellationToken)
            ?? throw new NotFoundException("知识库不存在。");

        if (profile.IsEmpty())
        {
            throw new InvalidOperationException(
                "这个知识库最近没有活动记录，无法按你的情况排计划。先传几份资料、提几个问题，再来生成。");
        }

        var zone = timeZone ?? TimeZoneInfo.Local;
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var localNow = TimeZoneInfo.ConvertTime(now, zone);

        var prompt = BuildPrompt(profile, extra, localNow);
        var raw = await modelClient.CompleteChatAsync(SystemPrompt, prompt, cancellationToken);
        var existing = await repository.ListAsync(new TodoQuery(IncludeDisabled: false), cancellationToken);
        var drafts = TodoDraftParser.Parse(raw, existing, zone, now);

        if (drafts.Count == 0)
        {
            logger?.LogWarning(
                "Study plan produced no drafts for {KnowledgeBaseId}; model output was {Length} chars",
                knowledgeBaseId,
                raw?.Length ?? 0);
            throw new InvalidOperationException("没能从画像生成可执行的计划。把时间要求写具体一点再试。");
        }

        return new TodoParseResult(drafts, Describe(drafts));
    }

    /// <summary>
    /// 把画像渲染成提示词里的"事实块"。
    ///
    /// <para>
    /// 用紧凑的键值行而不是直接塞 JSON：模型对长 JSON 的字段名经常抄错，
    /// 而这段文字同时也要能被用户看懂（排查"AI 为什么这么排"时就靠它）。
    /// </para>
    /// </summary>
    /// <param name="profile">画像。</param>
    /// <param name="extra">用户附加要求。</param>
    /// <param name="localNow">本地当前时间。</param>
    /// <returns>用户提示词。</returns>
    private static string BuildPrompt(LearningProfile profile, string extra, DateTimeOffset localNow)
    {
        var builder = new StringBuilder(1024);
        builder.AppendLine($"今天是 {localNow:yyyy-MM-dd}（{WeekdayName(localNow.DayOfWeek)}），现在是 {localNow:HH:mm}。");
        builder.AppendLine($"下面是最近 {profile.WindowDays} 天的学习画像（统计事实，不是评价）：");
        builder.AppendLine();
        builder.AppendLine(
            $"总体：资料 {profile.Totals.Documents} 份，笔记 {profile.Totals.Notes} 篇，提问 {profile.Totals.Questions} 次；" +
            $"打卡 {profile.CheckinMinutes} 分钟，覆盖 {profile.ActiveDays} 个活跃日。");

        if (profile.Topics.Count == 0)
        {
            builder.AppendLine("专题分布：这段时间的活动都还没有归入专题。");
        }
        else
        {
            builder.AppendLine("专题分布（按占比从高到低）：");
            foreach (var topic in profile.Topics)
            {
                builder.AppendLine(
                    $"- 「{topic.Name}」：占 {Percent(topic.Share)}，" +
                    $"资料 {topic.Counts.Documents} / 笔记 {topic.Counts.Notes} / 提问 {topic.Counts.Questions}；" +
                    $"focus={topic.Focus}，trend={topic.Trend}");
            }
        }

        if (!profile.Untopiced.IsEmpty())
        {
            builder.AppendLine(
                $"未归类：资料 {profile.Untopiced.Documents} 份，笔记 {profile.Untopiced.Notes} 篇，" +
                $"提问 {profile.Untopiced.Questions} 次（占 {Percent(profile.UntopicedShare)}）。");
        }

        if (profile.Summary.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("画像总结：");
            foreach (var line in profile.Summary) builder.AppendLine($"- {line}");
        }

        builder.AppendLine();
        builder.AppendLine(extra.Length == 0
            ? "时间安排要求：用户没有额外说明，按每次 45 分钟、每周 3~10 次排。"
            : $"时间安排要求：{extra}");

        return builder.ToString().TrimEnd();
    }

    /// <summary>把解析结果总结成一句话，与自然语言建待办保持同一套措辞。</summary>
    /// <param name="drafts">草稿列表。</param>
    /// <returns>面向用户的结论。</returns>
    private static string Describe(IReadOnlyList<TodoDraft> drafts)
    {
        var invalid = drafts.Count(draft => draft.Status == TodoDraftStatuses.Invalid);
        var duplicate = drafts.Count(draft => draft.Status == TodoDraftStatuses.Duplicate);
        var creatable = drafts.Count - invalid;

        if (creatable == 0) return $"排出了 {drafts.Count} 条，但时间或标题不完整，请修改后再试。";
        if (invalid == 0 && duplicate == 0) return $"按你的学习画像排了 {creatable} 条，请确认后创建。";
        if (duplicate == 0) return $"排了 {creatable} 条，其中 {invalid} 条需要修改。";
        if (invalid == 0) return $"排了 {creatable} 条，其中 {duplicate} 条与已有待办重复（默认不勾选）。";
        return $"排了 {creatable} 条，其中 {duplicate} 条重复、{invalid} 条需要修改。";
    }

    /// <summary>把比例格式化成整数百分比，与画像总结的写法一致。</summary>
    /// <param name="value">0~1 的比例。</param>
    /// <returns>形如 <c>45%</c>。</returns>
    private static string Percent(double value) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Round(value * 100):0}%");

    /// <summary>ISO 星期转中文。</summary>
    /// <param name="day">星期。</param>
    /// <returns>中文星期名。</returns>
    private static string WeekdayName(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日"
    };
}
