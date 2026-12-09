using MyFirstMafAgent.Api.Application;

namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 待办提醒的常驻调度器：睡到「下一次提醒时刻」，到点后推进并广播。
///
/// <para>
/// <b>不是轮询</b>：每轮只在<b>下一次真实提醒时刻</b>醒来（由 <c>next_remind_at</c> 计算），
/// 没有待办时睡满一个自校验周期；用户增删改待办时通过 <see cref="TodoReminderSignal"/> 立刻叫醒重算。
/// </para>
///
/// <para>
/// 三个刻意的取舍：
/// </para>
/// <list type="bullet">
/// <item>
/// 单次等待压到 ≤24 小时：Windows 定时器队列约 49.7 天回绕，长睡眠会静默失准，24 小时是已接受的每日自校验。
/// </item>
/// <item>
/// 醒来后先「连续追赶」而不是「只处理一条」：笔记本合盖两天再打开时，
/// 堆里积压的到点事件必须一次清空，否则要等下一轮。
/// </item>
/// <item>
/// 先推进数据库、再投递通知：崩溃窗口内宁可丢一条，也不重复打扰同一个人。
/// </item>
/// </list>
/// </summary>
/// <param name="processor">到点推进器。</param>
/// <param name="signal">数据变更信号。</param>
/// <param name="connectionReleaser">长寿命上下文里必须每轮归还数据库连接。</param>
/// <param name="logger">日志。</param>
public sealed class TodoReminderScheduler(
    TodoReminderProcessor processor,
    TodoReminderSignal signal,
    IConnectionReleaser connectionReleaser,
    ILogger<TodoReminderScheduler> logger) : BackgroundService
{
    /// <summary>单次最长睡眠：见类注释的 24 小时自校验说明。</summary>
    private static readonly TimeSpan MaxSleep = TimeSpan.FromHours(24);

    /// <summary>最短睡眠：避免时钟跳变导致紧密循环。</summary>
    private static readonly TimeSpan MinSleep = TimeSpan.FromSeconds(5);

    /// <summary>兜底重试间隔：数据库故障时不要把日志刷满。</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>在独立 ExecutionContext 中启动，避免与其它 Worker 共用 SqlSugar 连接。</summary>
    /// <param name="stoppingToken">宿主停止令牌。</param>
    /// <returns>循环任务。</returns>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        BackgroundLoop.RunIsolatedAsync(RunAsync, stoppingToken);

    /// <summary>主循环：追赶 → 计算下次唤醒 → 睡到那一刻或被信号叫醒。</summary>
    /// <param name="stoppingToken">宿主停止令牌。</param>
    /// <returns>循环任务。</returns>
    private async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;

            try
            {
                var caughtUp = 0;
                while (!stoppingToken.IsCancellationRequested)
                {
                    var batch = await processor.CatchUpAsync(stoppingToken);
                    if (batch.Count == 0) break;
                    caughtUp += batch.Count;
                }

                if (caughtUp > 0)
                    logger.LogInformation("Todo reminders delivered: {Count}", caughtUp);

                var next = await processor.NextWakeAsync(stoppingToken);
                wait = next is null
                    ? MaxSleep
                    : Clamp(next.Value - processor.Now);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Todo reminder scheduler iteration failed; retrying.");
                wait = RetryDelay;
            }

            // 长寿命上下文：每轮结束必须归还连接，否则会在连接池里永久占一条（见 IConnectionReleaser）。
            connectionReleaser.Release();

            try
            {
                await signal.WaitAsync(wait, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>把「距离下次提醒的时长」夹到 [最短, 24 小时]，防止过近空转与过远失准。</summary>
    /// <param name="untilNext">距离下次提醒的时长。</param>
    /// <returns>实际睡眠时长。</returns>
    private static TimeSpan Clamp(TimeSpan untilNext) =>
        untilNext < MinSleep ? MinSleep
        : untilNext > MaxSleep ? MaxSleep
        : untilNext;
}
