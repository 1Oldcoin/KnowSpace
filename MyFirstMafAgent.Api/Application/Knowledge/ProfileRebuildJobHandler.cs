using System.Globalization;
using System.Text.Json;
using MyFirstMafAgent.Api.Application.Jobs;
using MyFirstMafAgent.Api.Domain.Jobs;
using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Application.Knowledge;

/// <summary>
/// 学习画像重建任务（<c>profile.rebuild</c>）。
///
/// <para>
/// 一个任务负责"所有知识库今天的画像"：知识库数量是个位数，
/// 每个库一个任务只会把任务中心刷满同类任务，却没有任何额外价值。
/// 幂等键做成 <c>profile.rebuild:{本地日期}</c>，同一天重复入队不会跑第二遍。
/// </para>
/// </summary>
public sealed class ProfileRebuildJobHandler(
    LearningProfileService profiles,
    ILearningProfileStore store,
    IKnowledgeBaseDirectory knowledgeBases,
    TimeProvider? timeProvider = null,
    TimeZoneInfo? timeZone = null,
    ILogger<ProfileRebuildJobHandler>? logger = null) : IJobHandler
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private readonly TimeZoneInfo _timeZone = timeZone ?? TimeZoneInfo.Local;

    public string Type => JobTypes.ProfileRebuild;

    public async Task<string?> ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        var request = ReadRequest(context.Job.Payload);
        await context.ReportProgressAsync(2, "读取知识库列表", cancellationToken);

        IReadOnlyList<Guid> ids;
        if (request.KnowledgeBaseId is { } single)
        {
            ids = [single];
        }
        else
        {
            var summary = await knowledgeBases.ListAsync(cancellationToken);
            ids = summary.Select(item => item.Id).ToList();
        }

        if (ids.Count == 0) return "没有知识库，无需生成画像。";

        var rebuilt = 0;
        var skipped = 0;
        var progress = 5;
        for (var index = 0; index < ids.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var profile = await profiles.RebuildAsync(ids[index], request.WindowDays, cancellationToken);
            if (profile is null)
            {
                skipped++;
            }
            else
            {
                rebuilt++;
            }

            progress = 5 + (int)Math.Round(90.0 * (index + 1) / ids.Count);
            await context.ReportProgressAsync(progress, $"已生成 {index + 1}/{ids.Count}", cancellationToken);
        }

        // 顺手清理过期快照：历史快照是给趋势用的，一年多的每天一份没有意义，
        // 而且这张表只增不减的话迟早会变成"没人敢删的垃圾"。
        var pruned = await store.DeleteBeforeAsync(
            LocalDate().AddDays(-LearningProfileLimits.RetentionDays),
            cancellationToken);

        await context.ReportProgressAsync(100, "完成", cancellationToken);

        logger?.LogInformation(
            "Profile rebuild finished: {Rebuilt} rebuilt, {Skipped} skipped, {Pruned} old snapshot(s) pruned",
            rebuilt,
            skipped,
            pruned);

        return JsonSerializer.Serialize(new
        {
            rebuilt,
            skipped,
            prunedSnapshots = pruned,
            windowDays = request.WindowDays,
        });
    }

    /// <summary>本地日期。画像与快照保留都按本地日算，与画像本身的口径一致。</summary>
    /// <returns>本地日期。</returns>
    private DateOnly LocalDate() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), _timeZone).DateTime);

    /// <summary>
    /// 解析任务参数。参数缺省或损坏时全部走默认值——
    /// "重建所有知识库的默认窗口画像"本身就是一个安全默认，不该因此让任务失败。
    /// </summary>
    /// <param name="payload">任务参数 JSON。</param>
    /// <returns>解析后的请求。</returns>
    private static ProfileRebuildRequest ReadRequest(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return new ProfileRebuildRequest(null, LearningProfileService.DefaultWindowDays);

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;

            Guid? knowledgeBaseId = null;
            if (root.TryGetProperty("knowledgeBaseId", out var idElement)
                && idElement.ValueKind == JsonValueKind.String
                && Guid.TryParse(idElement.GetString(), out var parsed))
            {
                knowledgeBaseId = parsed;
            }

            var windowDays = LearningProfileService.DefaultWindowDays;
            if (root.TryGetProperty("windowDays", out var daysElement)
                && daysElement.ValueKind == JsonValueKind.Number
                && daysElement.TryGetInt32(out var parsedDays))
            {
                windowDays = Math.Clamp(parsedDays, 1, KnowledgeActivityService.MaxWindowDays);
            }

            return new ProfileRebuildRequest(knowledgeBaseId, windowDays);
        }
        catch (JsonException)
        {
            return new ProfileRebuildRequest(null, LearningProfileService.DefaultWindowDays);
        }
    }

    /// <summary>任务参数。</summary>
    /// <param name="KnowledgeBaseId">只重建这一个知识库；null 表示全部。</param>
    /// <param name="WindowDays">窗口天数。</param>
    private sealed record ProfileRebuildRequest(Guid? KnowledgeBaseId, int WindowDays);
}

/// <summary>
/// 画像重建的补投器：每天本地的「夜间时段」之后，确保当天那份任务存在。
///
/// <para>
/// 用补投器而不是 Cron 表达式：项目里没有引入 Cron 库，而调度循环本来就是每秒一轮，
/// 在这里判断"今天过了 03:00 且今天的任务还没投"只有几行，且失败后下一轮自动重试。
/// </para>
/// </summary>
public sealed class ProfileRebuildJobFeeder(
    IJobQueue queue,
    TimeProvider? timeProvider = null,
    TimeZoneInfo? timeZone = null,
    ILogger<ProfileRebuildJobFeeder>? logger = null) : IJobFeeder
{
    /// <summary>本地时区里几点之后算"夜间已过"，可以生成当天画像。默认 03:00。</summary>
    public const int RebuildHour = 3;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private readonly TimeZoneInfo _timeZone = timeZone ?? TimeZoneInfo.Local;

    /// <summary>最近一次已确认入队的日期，避免每秒都去查一次队列（纯内存优化，丢了也只是多查一次）。</summary>
    private DateOnly? _lastQueuedDate;

    public async Task<int> FeedAsync(CancellationToken cancellationToken)
    {
        var localNow = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), _timeZone);
        if (localNow.Hour < RebuildHour) return 0;

        var today = DateOnly.FromDateTime(localNow.DateTime);
        if (_lastQueuedDate == today) return 0;

        // 幂等键带上日期：队列会挡掉重复入队，因此这里即使并发也不会生成两条任务。
        var key = $"profile.rebuild:{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        var job = await queue.EnqueueAsync(
            new EnqueueJobCommand(
                JobTypes.ProfileRebuild,
                Payload: null,
                Priority: JobPriorities.Low,
                IdempotencyKey: key),
            cancellationToken);

        _lastQueuedDate = today;
        logger?.LogInformation("Queued daily profile rebuild job {JobId} for {Date}", job.Id, today);
        return 1;
    }
}
