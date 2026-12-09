using MyFirstMafAgent.Api.Application.Todos;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// AI 建待办的解析回归测试。
///
/// <para>
/// 这些用例来自"模型实际会输出什么"，不是"规范应该是什么"：
/// 全角冒号、<c>8:20-9:20</c> 挤在一个字段里、漏 <c>repeatMode</c>、
/// 把同一节课拆成两行、用 Markdown 围栏包住 JSON、塞 400 条进来。
/// 每一条都要求<b>只坏那一条</b>，不能让整批失败。
/// </para>
///
/// <para>
/// 全部是纯函数测试，不需要数据库与网络。
/// </para>
/// </summary>
public sealed class TodoDraftParserTests
{
    /// <summary>固定"现在"：2026-03-04 是星期三，08:20 的课已过，用 12:00 避免撞上边界。</summary>
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 4, 0, 0, TimeSpan.Zero);

    private static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;

    [Fact]
    public void Full_width_digits_and_colon_are_normalized()
    {
        var text = "０８：２０ 上英语课";

        Assert.Equal("08:20 上英语课", TodoTextNormalizer.Normalize(text));
    }

    [Fact]
    public void Normalize_returns_the_same_instance_when_nothing_to_change()
    {
        const string clean = "08:20 上英语课";

        // 快路径：干净的输入不该被复制一遍——这是每段用户输入都会走到的路径。
        Assert.Same(clean, TodoTextNormalizer.Normalize(clean));
    }

    [Fact]
    public void Full_width_colon_in_time_is_accepted()
    {
        var drafts = Parse("""[{"title":"英语课","eventTime":"08：20","repeatMode":"weekly","weekdays":[1]}]""");

        var draft = Assert.Single(drafts);
        Assert.Equal(TodoDraftStatuses.Ok, draft.Status);
        Assert.Equal("08:20", draft.EventTime);
    }

    [Fact]
    public void Range_in_one_field_is_split_into_start_and_end()
    {
        var drafts = Parse("""[{"title":"英语课","eventTime":"8:20-9:20","repeatMode":"weekly","weekdays":[1]}]""");

        var draft = Assert.Single(drafts);
        Assert.Equal(TodoDraftStatuses.Ok, draft.Status);

        // 输出必须是两位补零：/batch 的契约层用严格 HH:mm 解析，回传 "8:20" 会 400。
        Assert.Equal("08:20", draft.EventTime);
        Assert.Equal("09:20", draft.EndTime);
    }

    [Fact]
    public void Missing_repeat_mode_is_inferred_from_weekdays_and_reported()
    {
        var drafts = Parse("""[{"title":"英语课","eventTime":"08:20","weekdays":[1,3]}]""");

        var draft = Assert.Single(drafts);
        Assert.Equal(TodoRepeatModes.Weekly, draft.RepeatMode);

        // 静默猜测是最难排查的 bug 来源：推断本身必须让用户看到。
        Assert.Contains(draft.Warnings, warning => warning.Contains("自定义周几", StringComparison.Ordinal));
    }

    [Fact]
    public void End_time_not_after_start_time_is_invalid()
    {
        var drafts = Parse("""[{"title":"英语课","eventTime":"09:20","endTime":"08:20","repeatMode":"weekly","weekdays":[1]}]""");

        var draft = Assert.Single(drafts);
        Assert.Equal(TodoDraftStatuses.Invalid, draft.Status);
        Assert.Contains(draft.Errors, error => error.Contains("晚于开始时间", StringComparison.Ordinal));
    }

    [Fact]
    public void One_off_todo_without_date_is_invalid()
    {
        var drafts = Parse("""[{"title":"交周报","eventTime":"15:00","repeatMode":"none"}]""");

        var draft = Assert.Single(drafts);
        Assert.Equal(TodoDraftStatuses.Invalid, draft.Status);
        Assert.Contains(draft.Errors, error => error.Contains("需要指定日期", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_inside_one_batch_is_flagged_but_still_valid()
    {
        var drafts = Parse("""
            [
              {"title":"英语课","eventTime":"08:20","repeatMode":"weekly","weekdays":[1]},
              {"title":"英语课","eventTime":"08:20","repeatMode":"weekly","weekdays":[1]}
            ]
            """);

        Assert.Equal(2, drafts.Count);
        Assert.Equal(TodoDraftStatuses.Ok, drafts[0].Status);
        Assert.Equal(TodoDraftStatuses.Duplicate, drafts[1].Status);

        // duplicate 只表示"默认别勾"，用户仍然可以强行创建，所以它不算 invalid。
        Assert.Empty(drafts[1].Errors);
    }

    [Fact]
    public void Duplicate_against_existing_todo_points_at_its_id()
    {
        var existing = TodoItem.Create(
            "英语课",
            null,
            new TimeOnly(8, 20),
            null,
            10,
            null,
            TodoRepeatModes.Weekly,
            [1],
            false,
            0,
            TodoSources.Manual,
            Zone,
            Now);

        var drafts = TodoDraftParser.Parse(
            """[{"title":"英语课","eventTime":"08:20","repeatMode":"weekly","weekdays":[1]}]""",
            [existing],
            Zone,
            Now);

        var draft = Assert.Single(drafts);
        Assert.Equal(TodoDraftStatuses.Duplicate, draft.Status);
        Assert.Equal(existing.Id, draft.DuplicateOfId);
    }

    [Fact]
    public void Garbage_output_yields_no_drafts()
    {
        Assert.Empty(Parse("抱歉，我无法理解你的请求。"));
        Assert.Empty(Parse(string.Empty));
        Assert.Empty(Parse("""{"title":"英语课","eventTime":"08:20"}"""));
    }

    [Fact]
    public void Object_wrapped_array_is_accepted()
    {
        var drafts = Parse("""{"todos":[{"title":"英语课","eventTime":"08:20","repeatMode":"weekly","weekdays":[1]}]}""");

        Assert.Single(drafts);
    }

    [Fact]
    public void Markdown_fence_is_tolerated()
    {
        var drafts = Parse("""
            好的，结果如下：
            ```json
            [{"title":"英语课","eventTime":"08:20","repeatMode":"weekly","weekdays":[1]}]
            ```
            """);

        Assert.Single(drafts);
    }

    [Fact]
    public void Oversized_batch_is_truncated_with_a_warning()
    {
        var items = string.Join(',', Enumerable.Range(0, TodoDraftParser.MaxDrafts + 5)
            .Select(index => $$"""{"title":"课程{{index}}","eventTime":"08:20","repeatMode":"weekly","weekdays":[1]}"""));

        var drafts = Parse($"[{items}]");

        Assert.Equal(TodoDraftParser.MaxDrafts, drafts.Count);
        Assert.Contains(
            drafts[^1].Warnings,
            warning => warning.Contains("一次最多解析", StringComparison.Ordinal));
    }

    [Fact]
    public void Weekly_without_weekdays_is_invalid()
    {
        var drafts = Parse("""[{"title":"英语课","eventTime":"08:20","repeatMode":"weekly"}]""");

        var draft = Assert.Single(drafts);
        Assert.Equal(TodoDraftStatuses.Invalid, draft.Status);
        Assert.Contains(draft.Errors, error => error.Contains("至少要指定一天", StringComparison.Ordinal));
    }

    /// <summary>用固定时区与时钟解析，避免用例依赖运行机器的时间。</summary>
    /// <param name="modelText">模型输出文本。</param>
    /// <returns>草稿列表。</returns>
    private static IReadOnlyList<TodoDraft> Parse(string modelText) =>
        TodoDraftParser.Parse(modelText, Array.Empty<TodoItem>(), Zone, Now);
}
