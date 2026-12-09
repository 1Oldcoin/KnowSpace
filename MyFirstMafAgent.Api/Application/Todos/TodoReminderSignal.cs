namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 待办数据变更的「立即重算」信号。
///
/// <para>
/// 调度器在等待下一次到点时是<b>睡在信号量上</b>的（最长 24 小时），
/// 用户此刻新建一条「1 分钟后提醒」的待办，必须能把它立刻叫醒重新装填，
/// 否则就要等满一个等待周期——这正是要避免的轮询。
/// </para>
///
/// <para>
/// 用 <see cref="SemaphoreSlim"/> 的「最大计数 1」实现合并语义：连续多次变更只留一个待处理信号，
/// 调度器醒来重算一次即可，不会因为你连点五次而重算五次。
/// </para>
/// </summary>
public sealed class TodoReminderSignal : IDisposable
{
    /// <summary>合并后的变更信号；计数 0 表示当前没有未处理的重算请求。</summary>
    private readonly SemaphoreSlim pending = new(0, 1);

    /// <summary>标记「数据变了，需要重新装填」。可从任意线程调用，重复调用无副作用。</summary>
    public void Pulse()
    {
        try
        {
            if (pending.CurrentCount == 0) pending.Release();
        }
        catch (SemaphoreFullException)
        {
            // 已经有一个未处理的信号了：合并即可，不是错误。
        }
        catch (ObjectDisposedException)
        {
            // 宿主正在关闭：忽略，调用方不需要为此写 try/catch。
        }
    }

    /// <summary>
    /// 等待「数据变更」信号，最多等 <paramref name="timeout"/>。
    /// </summary>
    /// <param name="timeout">最长等待时间。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>true 表示被信号唤醒（应重新装填）；false 表示等到超时（应自行核对是否到点）。</returns>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        pending.WaitAsync(timeout, cancellationToken);

    /// <summary>释放内部信号量。</summary>
    public void Dispose() => pending.Dispose();
}
