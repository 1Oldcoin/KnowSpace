using System.Globalization;
using MyFirstMafAgent.Api.Domain.Todos;
using MyFirstMafAgent.Api.Models;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 自然语言建待办：把一段话（一句话或整张课程表）交给聊天模型，产出<b>草稿</b>。
///
/// <para>
/// 这个服务<b>永不写库</b>。写成两步（parse → 用户确认 → batch）的理由：
/// 模型会漏行、会把时间算错、会把一门课拆成两行；直接落库之后用户只能一条条删。
/// 先把草稿给用户看，改完再写，是唯一能容忍模型出错的形状。
/// </para>
///
/// <para>
/// 模型不可用（离线 / 未配 Key）时抛 <see cref="InvalidOperationException"/>，
/// 端点映射为 409。手动建待办完全不经过这里，所以 AI 挂掉不会影响基本功能。
/// </para>
/// </summary>
/// <param name="modelClient">聊天模型客户端。</param>
/// <param name="repository">待办仓储（只读，用于重复检测）。</param>
/// <param name="timeZone">用于把墙钟换算成瞬时的时区；默认本机。</param>
/// <param name="timeProvider">时钟；默认系统时钟。</param>
/// <param name="logger">日志。</param>
public sealed class TodoParseService(
    OpenAiCompatibleModelClient modelClient,
    ITodoRepository repository,
    TimeZoneInfo? timeZone = null,
    TimeProvider? timeProvider = null,
    ILogger<TodoParseService>? logger = null)
{
    /// <summary>输入长度上限：一整张课表也就几千字，再长多半是贴错了东西。</summary>
    private const int MaxInputChars = 8_000;

    /// <summary>系统提示词。要点：只输出 JSON、课程表走 weekly、日期用绝对日期。</summary>
    private const string SystemPrompt = """
        你是待办事项抽取器。用户会给你一段中文（一句话，或一整张课程表），你要把它转成结构化的待办列表。

        规则：
        1. 只输出一个 JSON 数组，不要输出解释文字，不要输出 Markdown 代码围栏。
        2. 时间段（如 8:20-9:20 上英语课）产出**一条**待办：eventTime=开始，endTime=结束，title 用课程名。
        3. 课程表条目一律用 repeatMode="weekly" 并给出 weekdays（ISO 星期，周一=1……周日=7）。
        4. 一次性的事情（"明天下午三点交周报"）用 repeatMode="none" 并给出 startDate（yyyy-MM-dd）。
        5. 每天都做的事（"每天八点晨读"）用 repeatMode="daily"，不要给 weekdays，也不要给 startDate。
        6. 时间一律 24 小时制 HH:mm（例如下午三点 = 15:00）。日期一律 yyyy-MM-dd。
        7. leadMinutes 默认 10；用户说了提前量就按用户说的填。
        8. 不要编造用户没提到的待办；不确定的字段可以省略，但 title 和 eventTime 必须有。
        9. 用户提到"周末"就展开成 [6,7]；"工作日"展开成 [1,2,3,4,5]。

        JSON 数组元素结构：
        {
          "title": "英语课",
          "notes": null,
          "eventTime": "08:20",
          "endTime": "09:20",
          "repeatMode": "weekly",
          "weekdays": [1],
          "leadMinutes": 10,
          "startDate": null,
          "priority": 0
        }
        """;

    /// <summary>
    /// 解析一段自然语言。
    /// </summary>
    /// <param name="text">用户输入。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>草稿列表与一句结论。</returns>
    /// <exception cref="TodoValidationException">输入为空或过长时抛出。</exception>
    /// <exception cref="InvalidOperationException">模型未配置或返回不可解析内容时抛出（映射为 409）。</exception>
    public async Task<TodoParseResult> ParseAsync(string? text, CancellationToken cancellationToken)
    {
        var input = (text ?? string.Empty).Trim();
        if (input.Length == 0)
            throw new TodoValidationException("请先输入要创建的待办内容。");
        if (input.Length > MaxInputChars)
            throw new TodoValidationException($"输入过长（{input.Length} 字），一次最多 {MaxInputChars} 字。");

        var zone = timeZone ?? TimeZoneInfo.Local;
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var localNow = TimeZoneInfo.ConvertTime(now, zone);

        // 把"今天"告诉模型：它自己算不出当前日期，"明天""下周三"全靠这一句。
        var prompt = $"""
            今天的日期是 {localNow:yyyy-MM-dd}（{WeekdayName(localNow.DayOfWeek)}）。
            当前时间是 {localNow:HH:mm}。

            需要转换的内容：
            {TodoTextNormalizer.Normalize(input)}
            """;

        var raw = await modelClient.CompleteChatAsync(SystemPrompt, prompt, cancellationToken);
        var existing = await repository.ListAsync(new TodoQuery(IncludeDisabled: false), cancellationToken);
        var drafts = TodoDraftParser.Parse(raw, existing, zone, now);

        if (drafts.Count == 0)
        {
            logger?.LogWarning("Todo parse produced no drafts; model output was {Length} chars", raw?.Length ?? 0);
            throw new InvalidOperationException("没能从这段内容里识别出待办。换个说法，或手动创建。");
        }

        return new TodoParseResult(drafts, Describe(drafts));
    }

    /// <summary>把解析结果总结成一句话，避免界面自己拼。</summary>
    /// <param name="drafts">草稿列表。</param>
    /// <returns>面向用户的结论。</returns>
    private static string Describe(IReadOnlyList<TodoDraft> drafts)
    {
        var invalid = drafts.Count(draft => draft.Status == TodoDraftStatuses.Invalid);
        var duplicate = drafts.Count(draft => draft.Status == TodoDraftStatuses.Duplicate);
        var creatable = drafts.Count - invalid;

        if (creatable == 0) return $"识别出 {drafts.Count} 条，但都不完整，请修改后再试。";
        if (invalid == 0 && duplicate == 0) return $"识别出 {creatable} 条待办，请确认后创建。";
        if (duplicate == 0) return $"识别出 {creatable} 条，其中 {invalid} 条需要修改。";
        if (invalid == 0) return $"识别出 {creatable} 条，其中 {duplicate} 条与已有待办重复（默认不勾选）。";
        return $"识别出 {creatable} 条，其中 {duplicate} 条重复、{invalid} 条需要修改。";
    }

    /// <summary>ISO 星期转中文，用于提示词里描述"今天是星期几"。</summary>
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
