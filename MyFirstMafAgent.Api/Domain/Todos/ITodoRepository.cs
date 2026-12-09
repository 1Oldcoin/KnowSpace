namespace MyFirstMafAgent.Api.Domain.Todos;

/// <summary>待办查询条件。过滤全部在存储层翻译成 WHERE，不把整表读进内存再筛。</summary>
/// <param name="IncludeDisabled">是否包含已关闭提醒的待办；默认不包含。</param>
/// <param name="IncludeCompleted">是否包含「今天已完成」的循环待办；默认包含（否则一天之后就看不到了）。</param>
public sealed record TodoQuery(bool IncludeDisabled = false, bool IncludeCompleted = true);

/// <summary>
/// 一个批次写入的结果。
///
/// <para>
/// <c>Created</c> 为 false 且 <c>TodoIds</c> 非空，表示这次请求是<b>幂等重放</b>：
/// 同一个 <c>client_batch_id</c> 之前已经成功写过一批，这里返回当初那批的 ID。
/// <c>Created</c> 为 false 且 <c>TodoIds</c> 为空，表示同批次号的另一个请求<b>正在写入</b>，
/// 由应用层翻译成 409 让前端稍后重试。
/// </para>
/// </summary>
/// <param name="Created">本次是否真的新建了行。</param>
/// <param name="TodoIds">这一批对应的待办 ID（按入参顺序）。</param>
public sealed record TodoBatchAddResult(bool Created, IReadOnlyList<Guid> TodoIds);

/// <summary>
/// 待办仓储端口（由基础设施层实现）。
///
/// <para>
/// 刻意<b>不</b>提供「按 <c>next_remind_at</c> 范围查询」以外的能力：调度器只需要「谁到点了」，
/// 界面上只需要「全部」与「启用的」。多出来的查询方法会诱使业务逻辑往下沉。
/// </para>
/// </summary>
public interface ITodoRepository
{
    /// <summary>按条件列出待办，按「下次提醒时刻升序 + 创建时刻降序」排。</summary>
    /// <param name="query">查询条件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<TodoItem>> ListAsync(TodoQuery query, CancellationToken cancellationToken);

    /// <summary>按 ID 读取；不存在返回 null。</summary>
    /// <param name="id">待办 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<TodoItem?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>新增一条待办。</summary>
    /// <param name="item">待办实体。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task AddAsync(TodoItem item, CancellationToken cancellationToken);

    /// <summary>更新一条待办的可编辑字段与调度列。</summary>
    /// <param name="item">待办实体。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task UpdateAsync(TodoItem item, CancellationToken cancellationToken);

    /// <summary>删除；返回是否真的删掉了（并发重复删除返回 false，不是错误）。</summary>
    /// <param name="id">待办 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// 列出「已到点且仍启用」的待办，供补发与调度器装载使用。
    /// </summary>
    /// <param name="nowUtc">当前 UTC 时刻。</param>
    /// <param name="limit">最多返回多少条（按提醒时刻升序）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<TodoItem>> ListDueAsync(DateTimeOffset nowUtc, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// 列出「已排定未来提醒」的待办，按提醒时刻升序，供调度器计算下一次唤醒。
    /// </summary>
    /// <param name="limit">最多返回多少条。调度器只需要堆顶，传 1 即可。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已启用且 <c>next_remind_at</c> 非空的待办。</returns>
    Task<IReadOnlyList<TodoItem>> ListScheduledAsync(int limit, CancellationToken cancellationToken);

    /// <summary>
    /// 原子批量新增，并以 <paramref name="clientBatchId"/> 做幂等去重。
    ///
    /// <para>
    /// 网络重试、用户连点两下「创建」、桌面端与网页端同时提交，都会打到同一个批次号上。
    /// 实现必须先抢占批次号再插行：只有抢到的那次插入，抢不到的直接读回上一次的 ID 列表。
    /// </para>
    /// </summary>
    /// <param name="clientBatchId">客户端生成的批次号。</param>
    /// <param name="items">同一事务内要写入的待办。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>批次写入结果。</returns>
    Task<TodoBatchAddResult> AddBatchAsync(
        Guid clientBatchId,
        IReadOnlyList<TodoItem> items,
        CancellationToken cancellationToken);

    /// <summary>
    /// 原子推进一条待办的提醒时刻（CAS）。
    ///
    /// <para>
    /// 实现必须以「<c>next_remind_at</c> 仍等于 <paramref name="occurrence"/></c>」为条件更新，
    /// 只有一行受影响时才返回 true。这样多个执行者（本机调度器、系统计划任务拉起的新进程、
    /// 用户手工点「立即补发」）同时到点也只有一个能成功，天然不会重复打扰。
    /// </para>
    /// </summary>
    /// <param name="id">待办 ID。</param>
    /// <param name="occurrence">本次响铃对应的提醒时刻，作为 CAS 条件。</param>
    /// <param name="nextRemindAt">推进后的下一次提醒时刻；一次性待办传 null。</param>
    /// <param name="firedAt">本次响铃时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次推进是否归自己所有。</returns>
    Task<bool> TryAdvanceAsync(
        Guid id,
        DateTimeOffset occurrence,
        DateTimeOffset? nextRemindAt,
        DateTimeOffset firedAt,
        CancellationToken cancellationToken);
}
