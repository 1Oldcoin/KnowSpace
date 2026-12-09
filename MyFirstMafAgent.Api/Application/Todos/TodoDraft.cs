namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 草稿状态取值。
///
/// <para>
/// 三态而不是「成功 / 失败」两态：<c>duplicate</c> 的草稿在业务上是**合法的**，
/// 只是默认不该再建一遍。界面上它要能一键勾上，所以不能和 <c>invalid</c> 混在一起。
/// </para>
/// </summary>
public static class TodoDraftStatuses
{
    /// <summary>可以直接创建。</summary>
    public const string Ok = "ok";

    /// <summary>与已有待办（或本批更早的一条）重复；默认不勾选，但允许用户强行创建。</summary>
    public const string Duplicate = "duplicate";

    /// <summary>不满足领域约束，不能创建；界面需高亮原因。</summary>
    public const string Invalid = "invalid";
}

/// <summary>
/// 一条待办草稿：AI 解析的产物，<b>尚未写库</b>。
///
/// <para>
/// 时刻与日期一律用字符串（<c>HH:mm</c> / <c>yyyy-MM-dd</c>）往返：
/// 与请求契约、存储层、界面三处格式一致，也避免 <see cref="TimeOnly"/> 序列化出
/// <c>"08:20:00"</c> 的尾随零让前端再裁一次。
/// </para>
///
/// <para>
/// 每条草稿自带 <see cref="Status"/> / <see cref="Warnings"/> / <see cref="Errors"/>：
/// 单条不合法不影响整批，界面可以逐条高亮并允许用户修完再提交。
/// </para>
/// </summary>
/// <param name="Index">在原始输入中的序号（从 0 开始），用于界面对应回原文。</param>
/// <param name="Title">标题。</param>
/// <param name="Notes">备注，可空。</param>
/// <param name="EventTime">事项墙钟时刻，<c>HH:mm</c>。</param>
/// <param name="EndTime">结束时刻，<c>HH:mm</c>；可空。</param>
/// <param name="LeadMinutes">提前量（分钟）。</param>
/// <param name="StartDate">一次性待办的日期，<c>yyyy-MM-dd</c>；循环待办为 null。</param>
/// <param name="RepeatMode">重复模式。</param>
/// <param name="Weekdays">ISO 星期集合。</param>
/// <param name="Muted">是否静音。</param>
/// <param name="Priority">优先级。</param>
/// <param name="Status">状态，取值见 <see cref="TodoDraftStatuses"/>。</param>
/// <param name="Warnings">不阻断创建、但用户应当知道的提示。</param>
/// <param name="Errors">不满足约束的原因；非空时状态必为 <c>invalid</c>。</param>
/// <param name="DuplicateOfId">重复时指向已有待办的 ID；本批内部重复时为 null。</param>
public sealed record TodoDraft(
    int Index,
    string Title,
    string? Notes,
    string EventTime,
    string? EndTime,
    int LeadMinutes,
    string? StartDate,
    string RepeatMode,
    IReadOnlyList<int> Weekdays,
    bool Muted,
    int Priority,
    string Status,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors,
    Guid? DuplicateOfId);

/// <summary>
/// 解析结果。<see cref="Available"/> 为 false 表示没有可创建的草稿（全部非法或输入为空）。
/// </summary>
/// <param name="Drafts">全部草稿，含非法项。</param>
/// <param name="Notice">给用户看的一句话结论（如「识别出 6 条，其中 1 条重复」）。</param>
public sealed record TodoParseResult(IReadOnlyList<TodoDraft> Drafts, string Notice)
{
    /// <summary>可以直接创建（<c>ok</c> 或用户可强行创建的 <c>duplicate</c>）的条数。</summary>
    public int CreatableCount => Drafts.Count(draft => draft.Status != TodoDraftStatuses.Invalid);
}

/// <summary>一批里被跳过的一条。</summary>
/// <param name="Index">在请求中的序号（从 0 开始）。</param>
/// <param name="Title">原样回显标题，便于界面指出是哪一条。</param>
/// <param name="Reason">跳过的原因。</param>
public sealed record TodoBatchSkip(int Index, string Title, string Reason);

/// <summary>
/// 批量落库的结果。
///
/// <para>
/// 一条失败不能拖垮整批：用户确认了 8 条，第 3 条时间写错时，剩下 7 条应当照常创建，
/// 界面再单独提示第 3 条为什么没成。<see cref="Skipped"/> 就是这份对账清单。
/// </para>
/// </summary>
/// <param name="Created">本次调用是否真的创建了（false 表示命中了幂等键，返回的是上一次的结果）。</param>
/// <param name="Todos">落库后的待办，按请求顺序、跳过非法项后的实际数量。</param>
/// <param name="Skipped">被跳过的条目及原因。</param>
public sealed record TodoBatchResult(
    bool Created,
    IReadOnlyList<TodoDto> Todos,
    IReadOnlyList<TodoBatchSkip> Skipped);
