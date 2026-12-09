using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Application.Knowledge;

/// <summary>
/// 知识图谱（L1）用例编排：读原始数据 → 交给领域层裁剪与连边 → 返回。
///
/// <para>
/// <b>这个服务不调模型</b>，也<b>不参与检索</b>。图谱只是让人看见自己的知识结构：
/// 哪几份资料在讲同一件事、哪些笔记是孤岛、哪个专题只有标题没有内容。
/// 想让图提升问答准确率是另一件事（GraphRAG），不在这个接口的承诺范围内。
/// </para>
/// </summary>
/// <param name="query">原始数据查询端口。</param>
/// <param name="entities">实体查询端口；图谱里多一层"概念"（N5）。</param>
/// <param name="timeProvider">时钟；默认系统时钟。</param>
/// <param name="logger">日志。</param>
public sealed class KnowledgeGraphService(
    IKnowledgeGraphQuery query,
    IEntityRepository entities,
    TimeProvider? timeProvider = null,
    ILogger<KnowledgeGraphService>? logger = null)
{
    /// <summary>
    /// 读取图谱。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="options">可调参数；为 null 用默认值（节点 250 / 阈值 0.72 / 每点 3 条相似边）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>图谱；知识库不存在时返回 <c>null</c>（端点映射为 404）。</returns>
    public async Task<KnowledgeGraph?> GetAsync(
        Guid knowledgeBaseId,
        GraphBuilder.GraphOptions? options,
        CancellationToken cancellationToken)
    {
        var settings = (options ?? new GraphBuilder.GraphOptions()).Normalized();

        // 读的比画的多：先多取一些，让领域层按"被引用优先 + 最近更新"来裁剪，
        // 而不是在这里盲目 LIMIT（那会把刚建了引用的老资料挤掉）。
        var raw = await query
            .LoadAsync(knowledgeBaseId, settings.MaxNodes, settings.MaxNodes, cancellationToken)
            .ConfigureAwait(false);

        if (!raw.KnowledgeBaseExists)
        {
            logger?.LogDebug("Knowledge graph skipped: knowledge base {KnowledgeBaseId} not found", knowledgeBaseId);
            return null;
        }

        // 实体单独查：它是另一套表（实体 / 提及），且"没有实体"是常态（没配模型、没抽过、
        // 都被屏蔽了），不该因为它把整个图谱拖慢或拖挂。
        var entityData = await entities
            .LoadForGraphAsync(
                knowledgeBaseId,
                Math.Max(1, settings.MaxNodes / 6),
                settings.MaxNodes,
                cancellationToken)
            .ConfigureAwait(false);

        raw = raw with
        {
            Entities = entityData.Entities,
            TotalEntities = entityData.Entities.Count,
            Cooccurrences = entityData.Cooccurrences,
        };

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var graph = GraphBuilder.Build(knowledgeBaseId, raw, settings, now);

        logger?.LogDebug(
            "Knowledge graph for {KnowledgeBaseId}: {Nodes} node(s), {Edges} edge(s), {Similar} similar, {Entities} entity",
            knowledgeBaseId,
            graph.Nodes.Count,
            graph.Edges.Count,
            graph.Limits.SimilarityEdgeCount,
            graph.Limits.IncludedEntities);

        return graph;
    }
}
