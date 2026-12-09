using MyFirstMafAgent.Api.Application.Todos;
using MyFirstMafAgent.Api.Domain.Todos;

namespace MyFirstMafAgent.Api.Contracts;

/// <summary>
/// 「用一句话创建待办」的解析请求。
/// </summary>
/// <param name="Text">用户原话，可以是一句话，也可以是一整张课程表。</param>
public sealed record ParseTodosRequest(string? Text);

/// <summary>
/// 「按学习画像生成学习计划」的请求。
/// </summary>
/// <param name="KnowledgeBaseId">用哪个知识库的画像排计划（画像按库统计，必填）。</param>
/// <param name="WindowDays">画像窗口天数；不传用默认 30 天。</param>
/// <param name="Hint">用户的时间安排要求（如「每天最多两小时、只在晚上」）；可空。</param>
public sealed record PlanTodosRequest(Guid? KnowledgeBaseId, int? WindowDays, string? Hint);

/// <summary>
/// 一条待办草稿的传输形状。
///
/// <para>
/// 刻意用 <see cref="string"/> 承载时刻与日期、用可空包装承载可选字段：
/// 用户会在界面上直接把草稿改一遍再提交，所以这份契约同时是「AI 输出」与「用户编辑后」的载体，
/// 不能假定值一定合法——非法时应当得到逐条错误而不是整批 400。
/// </para>
/// </summary>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注，可空。</param>
/// <param name="EventTime">事项墙钟时刻，<c>HH:mm</c>。</param>
/// <param name="EndTime">结束时刻，<c>HH:mm</c>；可空。</param>
/// <param name="LeadMinutes">提前量（分钟）；不传按 10。</param>
/// <param name="StartDate">一次性待办日期，<c>yyyy-MM-dd</c>；循环待办留空。</param>
/// <param name="RepeatMode">重复模式：<c>none</c> / <c>daily</c> / <c>weekly</c>。</param>
/// <param name="Weekdays">自定义周几的 ISO 星期集合（周一=1）。</param>
/// <param name="Muted">是否静音。</param>
/// <param name="Priority">优先级。</param>
public sealed record TodoDraftPayload(
    string? Title,
    string? Notes,
    string? EventTime,
    string? EndTime,
    int? LeadMinutes,
    string? StartDate,
    string? RepeatMode,
    List<int>? Weekdays,
    bool? Muted,
    int? Priority)
{
    /// <summary>
    /// 转换成应用层条目。
    ///
    /// <para>
    /// 时刻/日期解析失败时不抛异常，而是把原因塞进 <see cref="TodoBatchEntry.Error"/>：
    /// 这一条会在批量创建时被跳过并单独报给用户，同批其它条照常创建。
    /// </para>
    /// </summary>
    /// <returns>批量条目；<c>Item</c> 为 null 时 <c>Error</c> 必非空。</returns>
    public TodoBatchEntry ToEntry()
    {
        var title = (Title ?? string.Empty).Trim();

        try
        {
            return new TodoBatchEntry(
                new TodoBatchItem(
                    title,
                    Notes,
                    TodoTimeText.ParseTime(EventTime, "开始时间"),
                    string.IsNullOrWhiteSpace(EndTime) ? null : TodoTimeText.ParseTime(EndTime, "结束时间"),
                    LeadMinutes ?? 10,
                    string.IsNullOrWhiteSpace(StartDate) ? null : TodoTimeText.ParseDate(StartDate, "日期"),
                    string.IsNullOrWhiteSpace(RepeatMode) ? TodoRepeatModes.None : RepeatMode,
                    Weekdays,
                    Muted ?? false,
                    Priority ?? 0),
                null,
                title);
        }
        catch (TodoValidationException ex)
        {
            return new TodoBatchEntry(null, ex.Message, title);
        }
    }
}

/// <summary>
/// 批量创建请求（AI 草稿经用户确认后的落库步骤）。
/// </summary>
/// <param name="ClientBatchId">
/// 客户端生成的批次号。同一个号重复提交只会创建一批——网络重试、连点两下、
/// 桌面端与网页端同时提交都靠它去重。不传则本次不做幂等保护。
/// </param>
/// <param name="Items">要创建的条目。</param>
public sealed record CreateTodosBatchRequest(Guid? ClientBatchId, List<TodoDraftPayload>? Items)
{
    /// <summary>把请求里的条目逐条转成应用层条目（非法项带错误信息，不抛异常）。</summary>
    /// <returns>与请求同序的条目列表。</returns>
    public IReadOnlyList<TodoBatchEntry> ToEntries() =>
        Items is null || Items.Count == 0
            ? Array.Empty<TodoBatchEntry>()
            : Items.Select(item => item.ToEntry()).ToList();
}
