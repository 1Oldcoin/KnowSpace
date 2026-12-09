using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Application;
using MyFirstMafAgent.Api.Application.Knowledge;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Documents;

/// <summary>
/// 索引生命周期后台任务：推进阴影索引构建、追赶活动索引、按回滚窗口清理旧索引。
/// 所有状态都在数据库中，API 重启后可以继续执行。
/// </summary>
public sealed class IndexLifecycleWorker(
    IndexLifecycleManager lifecycle,
    IOptions<IndexingOptions> options,
    IConnectionReleaser connectionReleaser,
    ILogger<IndexLifecycleWorker> logger) : BackgroundService
{
    // 必须在独立 ExecutionContext 中运行，否则会与其它 Worker 共用同一条数据库连接。
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        BackgroundLoop.RunIsolatedAsync(RunAsync, stoppingToken);

    /// <summary>失败后的最长退避：持续失败时不要每 2 秒就把整篇资料重新向量化一遍。</summary>
    private static readonly TimeSpan MaxFailureBackoff = TimeSpan.FromMinutes(5);

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        var pollInterval = TimeSpan.FromSeconds(Math.Clamp(options.Value.PollIntervalSeconds, 1, 60));
        var cleanupEvery = TimeSpan.FromMinutes(10);
        var lastCleanup = DateTimeOffset.MinValue;
        var consecutiveFailures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = pollInterval;

            try
            {
                await lifecycle.ProcessOnceAsync(stoppingToken);

                if (DateTimeOffset.UtcNow - lastCleanup >= cleanupEvery)
                {
                    await lifecycle.CleanupAsync(stoppingToken);
                    lastCleanup = DateTimeOffset.UtcNow;
                }

                consecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // 一轮失败通常是某条 Outbox 事件反复失败（例如脏切片）。成功即清零，失败则按指数退避，
                // 避免「失败 → 立刻重算整库向量 → 再失败」把 CPU 长期打满。
                consecutiveFailures++;
                delay = FailureBackoff(consecutiveFailures, pollInterval);
                logger.LogError(
                    exception,
                    "Index lifecycle worker failed (attempt {Attempt}); retrying in {Delay}s",
                    consecutiveFailures,
                    (int)delay.TotalSeconds);
            }

            // 长寿命上下文：每轮结束必须归还连接，否则会在连接池里永久占一条（见 IConnectionReleaser）。
            connectionReleaser.Release();

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>按连续失败次数做指数退避，从轮询间隔翻倍到 <see cref="MaxFailureBackoff"/> 封顶。</summary>
    /// <param name="failures">连续失败次数（从 1 开始）。</param>
    /// <param name="pollInterval">正常轮询间隔。</param>
    /// <returns>本轮应等待的时长。</returns>
    private static TimeSpan FailureBackoff(int failures, TimeSpan pollInterval)
    {
        var exponent = Math.Min(failures, 10);
        var seconds = pollInterval.TotalSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxFailureBackoff.TotalSeconds));
    }
}
