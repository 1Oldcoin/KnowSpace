using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Application.Knowledge;

/// <summary>
/// 学习画像用例编排：读活跃度报告 → 提炼画像 → 落快照。
///
/// <para>
/// 对外只有三个动作：读最新（没有就现算一份但不落库）、重建（算完落库）、列历史。
/// 「现算但不落库」是刻意的：单次浏览不该写库，否则用户在总览页刷新几次
/// 就能把当天的快照覆盖成不同时间点，趋势图会变得不可解释。
/// </para>
/// </summary>
public sealed class LearningProfileService(
    KnowledgeActivityService activity,
    ILearningProfileStore store,
    TimeProvider? timeProvider = null,
    TimeZoneInfo? timeZone = null,
    ILogger<LearningProfileService>? logger = null)
{
    /// <summary>画像默认窗口天数。与活跃度报告保持一致，避免两个页面口径不同。</summary>
    public const int DefaultWindowDays = KnowledgeActivityService.DefaultWindowDays;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>本地时区。画像的「哪一天」按本地日期算，与活跃度报告的每日序列一致。</summary>
    private readonly TimeZoneInfo _timeZone = timeZone ?? TimeZoneInfo.Local;

    /// <summary>
    /// 读取最新画像；库里还没有快照时现算一份（不落库）。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="windowDays">窗口天数；null 用默认值。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>画像；知识库不存在时返回 null。</returns>
    public async Task<LearningProfile?> GetAsync(
        Guid knowledgeBaseId,
        int? windowDays,
        CancellationToken cancellationToken)
    {
        var stored = await store.GetLatestAsync(knowledgeBaseId, cancellationToken);
        var days = windowDays ?? stored?.WindowDays ?? DefaultWindowDays;

        // 用户要求了别的窗口，或者还没生成过快照，都走现算。
        if (stored is not null && stored.WindowDays == days) return stored;

        var report = await activity.GetAsync(knowledgeBaseId, days, cancellationToken);
        if (report is null) return null;

        var now = _timeProvider.GetUtcNow();
        return ProfileBuilder.Build(report, LocalDate(now), now);
    }

    /// <summary>列出最近的快照（按日期倒序），用于趋势展示与审计。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="limit">最多返回条数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>快照列表；没有则为空列表。</returns>
    public Task<IReadOnlyList<LearningProfile>> ListSnapshotsAsync(
        Guid knowledgeBaseId,
        int limit,
        CancellationToken cancellationToken) =>
        store.ListRecentAsync(knowledgeBaseId, limit, cancellationToken);

    /// <summary>
    /// 重建并落库。这是夜间任务与手动「重新生成」共用的入口。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="windowDays">窗口天数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>重建后的画像；知识库不存在时返回 null。</returns>
    public async Task<LearningProfile?> RebuildAsync(
        Guid knowledgeBaseId,
        int windowDays,
        CancellationToken cancellationToken)
    {
        var report = await activity.GetAsync(knowledgeBaseId, windowDays, cancellationToken);
        if (report is null)
        {
            logger?.LogDebug("Skipping profile rebuild: knowledge base {KnowledgeBaseId} not found", knowledgeBaseId);
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        var profile = ProfileBuilder.Build(report, LocalDate(now), now);
        await store.SaveAsync(profile, cancellationToken);

        logger?.LogInformation(
            "Learning profile rebuilt for {KnowledgeBaseId}: {TopicCount} topic(s), {WindowDays}-day window",
            knowledgeBaseId,
            profile.Topics.Count,
            profile.WindowDays);

        return profile;
    }

    /// <summary>把时刻换算成本地日期。画像是「按天」的东西，用 UTC 日期会让东八区用户在早上 8 点前算到前一天。</summary>
    /// <param name="now">当前时刻。</param>
    /// <returns>本地日期。</returns>
    private DateOnly LocalDate(DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _timeZone).DateTime);
}
