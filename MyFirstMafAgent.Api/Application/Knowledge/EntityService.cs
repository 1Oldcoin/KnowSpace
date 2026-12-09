using MyFirstMafAgent.Api.Application.Jobs;
using MyFirstMafAgent.Api.Domain.Jobs;
using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Application.Knowledge;

/// <summary>抽取任务的入队结果。</summary>
/// <param name="Queued">本次新入队的任务数。</param>
/// <param name="Skipped">因为内容没变而跳过的资料数。</param>
/// <param name="Total">候选资料总数。</param>
public sealed record EntityExtractionQueueResult(int Queued, int Skipped, int Total);

/// <summary>
/// 实体纠错用例：列表、改名、加别名、合并、屏蔽/取消屏蔽，以及"为整个知识库排抽取任务"。
///
/// <para>
/// 编排层只做参数校验与状态翻译；"这个名字归谁"的规则在
/// <see cref="EntityDirectory"/>，存取在 <see cref="IEntityRepository"/>。
/// </para>
/// </summary>
public sealed class EntityService(
    IEntityRepository repository,
    IKnowledgeBaseDirectory knowledgeBases,
    IJobQueue jobs,
    ILogger<EntityService>? logger = null)
{
    /// <summary>单次为多少份资料排抽取任务。再多就会把任务中心刷满。</summary>
    public const int MaxDocumentsPerRequest = 50;

    /// <summary>列出实体。知识库不存在时返回 null（端点映射 404）。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="includeInactive">是否包含已合并与被屏蔽的。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实体列表；知识库不存在时返回 null。</returns>
    public async Task<IReadOnlyList<KnowledgeEntity>?> ListAsync(
        Guid knowledgeBaseId,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        if (!await knowledgeBases.ExistsAsync(knowledgeBaseId, cancellationToken)) return null;
        return await repository.ListAsync(knowledgeBaseId, includeInactive, cancellationToken);
    }

    /// <summary>改名。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="name">新名字。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结果。</returns>
    public Task<EntityMergeResult> RenameAsync(Guid entityId, string? name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Task.FromResult(EntityMergeResult.Failed("名字不能为空。"));

        return repository.RenameAsync(entityId, name.Trim(), cancellationToken);
    }

    /// <summary>加别名。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="aliases">别名列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结果。</returns>
    public Task<EntityMergeResult> AddAliasesAsync(
        Guid entityId,
        IReadOnlyList<string>? aliases,
        CancellationToken cancellationToken)
    {
        var cleaned = (aliases ?? [])
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(alias => alias.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (cleaned.Count == 0) return Task.FromResult(EntityMergeResult.Failed("请提供至少一个别名。"));
        if (cleaned.Count > EntityLimits.MaxAliases)
            return Task.FromResult(EntityMergeResult.Failed($"一次最多加 {EntityLimits.MaxAliases} 个别名。"));

        return repository.AddAliasesAsync(entityId, cleaned, cancellationToken);
    }

    /// <summary>合并。</summary>
    /// <param name="targetId">保留的实体。</param>
    /// <param name="sourceId">被合并掉的实体。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>结果。</returns>
    public Task<EntityMergeResult> MergeAsync(Guid targetId, Guid sourceId, CancellationToken cancellationToken) =>
        repository.MergeAsync(targetId, sourceId, cancellationToken);

    /// <summary>屏蔽或取消屏蔽。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="blocked">true 表示屏蔽。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实体；不存在或不允许时返回 null。</returns>
    public async Task<KnowledgeEntity?> SetBlockedAsync(
        Guid entityId,
        bool blocked,
        CancellationToken cancellationToken)
    {
        var changed = blocked
            ? await repository.BlockAsync(entityId, cancellationToken)
            : await repository.UnblockAsync(entityId, cancellationToken);

        return changed ? await repository.GetAsync(entityId, cancellationToken) : null;
    }

    /// <summary>
    /// 为一个知识库排抽取任务：只排"内容版本变了或从没抽过"的资料。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="force">true 表示无论是否抽过都重排。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>入队结果；知识库不存在时返回 null。</returns>
    public async Task<EntityExtractionQueueResult?> QueueExtractionAsync(
        Guid knowledgeBaseId,
        bool force,
        CancellationToken cancellationToken)
    {
        if (!await knowledgeBases.ExistsAsync(knowledgeBaseId, cancellationToken)) return null;

        var targets = await repository.ListExtractionTargetsAsync(
            knowledgeBaseId,
            MaxDocumentsPerRequest,
            cancellationToken);

        var queued = 0;
        var skipped = 0;
        foreach (var target in targets)
        {
            // 内容版本相同 = 内容没变，抽过就不用再抽（模型调用有成本）。
            if (!force && target.ExtractedVersion == target.ContentVersion)
            {
                skipped++;
                continue;
            }

            await jobs.EnqueueAsync(
                new EnqueueJobCommand(
                    JobTypes.EntityExtract,
                    Payload: $$"""{"documentId":"{{target.DocumentId:D}}"}""",
                    Priority: JobPriorities.Low,
                    KnowledgeBaseId: knowledgeBaseId,
                    SubjectId: target.DocumentId,
                    // 键里带内容版本：同一个版本重复点击不会重复抽取，重新解析后会自动再抽一次。
                    IdempotencyKey: $"entity.extract:{target.DocumentId:D}:{target.ContentVersion}"),
                cancellationToken);

            queued++;
        }

        logger?.LogInformation(
            "Queued {Queued} entity extraction job(s) for knowledge base {KnowledgeBaseId} ({Skipped} unchanged, {Total} candidate(s))",
            queued,
            knowledgeBaseId,
            skipped,
            targets.Count);

        return new EntityExtractionQueueResult(queued, skipped, targets.Count);
    }
}
