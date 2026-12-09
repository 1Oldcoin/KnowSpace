using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Application.Knowledge;

/// <summary>
/// 知识库活跃度：把「最近在存什么、在问什么」聚合成一份可解释的报告。
///
/// <para>
/// 这个服务<b>不做任何推断</b>：它只统计用户已经留下的痕迹（资料、笔记、提问、打卡），
/// 打分与趋势交给领域层的纯函数（<see cref="ActivityAggregator"/>）。
/// 真正的"画像"和"学习计划"要在这份统计之上另做，且必须能把结论追溯回这里的原始计数——
/// 否则模型给出的建议无从验证，用户第一次发现它猜错就会永久关掉这个功能。
/// </para>
/// <para>
/// 当前它<b>不依赖模型</b>：没有配置 LLM 也能用，是后续 N3/N4 的数据地基。
/// </para>
/// </summary>
/// <param name="query">原始数据查询端口。</param>
/// <param name="timeProvider">时钟；默认系统时钟。</param>
/// <param name="timeZone">归日与趋势窗口用的时区；默认本机。</param>
/// <param name="logger">日志。</param>
public sealed class KnowledgeActivityService(
    IActivityQuery query,
    TimeProvider? timeProvider = null,
    TimeZoneInfo? timeZone = null,
    ILogger<KnowledgeActivityService>? logger = null)
{
    /// <summary>不传 <c>days</c> 时的默认窗口。</summary>
    public const int DefaultWindowDays = 30;

    /// <summary>窗口上限；再长就没人看，而且会拖慢查询。</summary>
    public const int MaxWindowDays = 365;

    /// <summary>
    /// 读取活跃度报告。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="windowDays">窗口天数（含今天）；超出范围会被夹到 1~<see cref="MaxWindowDays"/>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>报告；知识库不存在时返回 <c>null</c>（端点映射为 404）。</returns>
    public async Task<KnowledgeActivityReport?> GetAsync(
        Guid knowledgeBaseId,
        int windowDays,
        CancellationToken cancellationToken)
    {
        var days = Math.Clamp(windowDays, 1, MaxWindowDays);
        var zone = timeZone ?? TimeZoneInfo.Local;
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();

        var raw = await query.LoadAsync(knowledgeBaseId, days, now, cancellationToken).ConfigureAwait(false);
        if (!raw.KnowledgeBaseExists)
        {
            logger?.LogDebug("Activity report skipped: knowledge base {KnowledgeBaseId} not found", knowledgeBaseId);
            return null;
        }

        var report = ActivityAggregator.Aggregate(knowledgeBaseId, raw, days, now, zone);
        logger?.LogDebug(
            "Activity report for {KnowledgeBaseId}: {Days}d, {Topics} topic(s), events={Events}",
            knowledgeBaseId,
            days,
            report.Topics.Count,
            raw.Events.Count);
        return report;
    }
}
