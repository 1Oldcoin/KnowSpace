namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>知识图谱的节点类型常量。用字符串而不是枚举，直接作为前端的样式选择键。</summary>
public static class GraphNodeKinds
{
    /// <summary>资料。</summary>
    public const string Document = "document";

    /// <summary>笔记。</summary>
    public const string Note = "note";

    /// <summary>专题。</summary>
    public const string Topic = "topic";

    /// <summary>概念实体（N5：从切片里抽出来的名词）。</summary>
    public const string Entity = "entity";

    /// <summary>判断是否为已知节点类型。</summary>
    /// <param name="value">待校验的值。</param>
    /// <returns>取值合法时返回 true。</returns>
    public static bool IsValid(string? value) => value is Document or Note or Topic or Entity;
}

/// <summary>
/// 知识图谱的边类型常量。
///
/// <para>三种边的"可信度"完全不同，前端必须能分开画：<see cref="Topic"/> 与 <see cref="Citation"/> 是用户明确表达的，
/// <see cref="Similar"/> 是算出来的。"算出来的关系"不该和"人说的关系"长得一样。</para>
/// </summary>
public static class GraphEdgeKinds
{
    /// <summary>归属：节点属于某个专题。结构性边，不算语义。</summary>
    public const string Topic = "topic";

    /// <summary>引用：笔记引用了某份资料。人工连线，图谱里质量最高的边。</summary>
    public const string Citation = "citation";

    /// <summary>相似：两份资料的内容向量接近。**由余弦相似度计算得到**，不是用户声明的。</summary>
    public const string Similar = "similar";

    /// <summary>提及：资料里出现了这个实体。**由模型抽取得到**，可错，用户可以屏蔽/合并。</summary>
    public const string Mention = "mention";

    /// <summary>
    /// 共现：两个实体在多份资料里一起出现。**纯统计数据**，不是因果关系——
    /// "总是一起出现"离"有关系"还很远，界面上必须说清楚。
    /// </summary>
    public const string Cooccurrence = "cooccur";
}

/// <summary>
/// 图谱节点。
/// </summary>
/// <param name="Id">节点 ID（资料 / 笔记 / 专题各自的 guid）。</param>
/// <param name="Kind">类型，见 <see cref="GraphNodeKinds"/>。</param>
/// <param name="Label">显示名：资料用文件名，笔记用标题，专题用名称。</param>
/// <param name="Subtitle">副标题：资料用摘要首句，笔记用分类，专题用资料计数。可为空。</param>
/// <param name="TopicId">所属专题；<c>null</c> 表示未归类。专题节点自身为 <c>null</c>。</param>
/// <param name="Weight">节点权重（0~1）：资料按切片数、笔记按引用数归一，用于前端调整节点大小。</param>
/// <param name="UpdatedAt">最后更新时间；用于把"最近在用的"排在前面。</param>
public sealed record KnowledgeGraphNode(
    Guid Id,
    string Kind,
    string Label,
    string? Subtitle,
    Guid? TopicId,
    double Weight,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 图谱边。无向语义（前端按 <c>Source</c>→<c>Target</c> 画，但 <see cref="GraphEdgeKinds.Similar"/> 本身对称）。
/// </summary>
/// <param name="Source">起点节点 ID。</param>
/// <param name="Target">终点节点 ID。</param>
/// <param name="Kind">边类型，见 <see cref="GraphEdgeKinds"/>。</param>
/// <param name="Weight">权重（0~1）：相似边是余弦值，其它固定为 1。</param>
public sealed record KnowledgeGraphEdge(Guid Source, Guid Target, string Kind, double Weight);

/// <summary>
/// 图谱的截断说明：图上看到的不是全库，必须告诉用户"少画了什么"。
/// </summary>
/// <param name="MaxNodes">节点上限。</param>
/// <param name="TotalDocuments">本库 Ready 资料总数。</param>
/// <param name="IncludedDocuments">实际画出来的资料数。</param>
/// <param name="TotalNotes">本库笔记总数。</param>
/// <param name="IncludedNotes">实际画出来的笔记数。</param>
/// <param name="SimilarityThreshold">相似边阈值。</param>
/// <param name="UsedIndexId">相似边来自哪个索引；<c>null</c> 表示没有可用索引（此时没有相似边）。</param>
/// <param name="SimilarityEdgeCount">相似边条数，方便前端提示"相似边来自计算"。</param>
/// <param name="TotalEntities">本库可显示实体总数。</param>
/// <param name="IncludedEntities">实际画出来的实体数。</param>
/// <param name="CooccurrenceEdgeCount">共现边条数。</param>
public sealed record KnowledgeGraphLimits(
    int MaxNodes,
    int TotalDocuments,
    int IncludedDocuments,
    int TotalNotes,
    int IncludedNotes,
    double SimilarityThreshold,
    Guid? UsedIndexId,
    int SimilarityEdgeCount,
    int TotalEntities = 0,
    int IncludedEntities = 0,
    int CooccurrenceEdgeCount = 0);

/// <summary>
/// 知识图谱（L1：资料 / 笔记 / 专题）。
///
/// <para>
/// <b>这不是 GraphRAG</b>：图只用于"看见结构"，不参与检索召回。图谱不会提升问答准确率，
/// 它的价值是让人发现重复资料、孤岛笔记与只有壳的专题。任何"用图提升召回"的改动都属于另一个决策。
/// </para>
/// </summary>
/// <param name="KnowledgeBaseId">知识库 ID。</param>
/// <param name="GeneratedAt">生成时间。</param>
/// <param name="Nodes">节点。</param>
/// <param name="Edges">边。</param>
/// <param name="Limits">截断与阈值说明。</param>
/// <param name="Hints">给用户看的口径提示（被截断、没有索引、孤岛节点等）。</param>
public sealed record KnowledgeGraph(
    Guid KnowledgeBaseId,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<KnowledgeGraphNode> Nodes,
    IReadOnlyList<KnowledgeGraphEdge> Edges,
    KnowledgeGraphLimits Limits,
    IReadOnlyList<string> Hints);

/// <summary>图谱用到的资料行。</summary>
/// <param name="Id">资料 ID。</param>
/// <param name="FileName">文件名。</param>
/// <param name="TopicId">所属专题。</param>
/// <param name="Summary">摘要（可能为空）。</param>
/// <param name="ChunkCount">切片数；用于估算节点大小。</param>
/// <param name="UpdatedAt">最后更新时间。</param>
/// <param name="Centroid">该资料全部切片向量的重心（已归一化）；<c>null</c> 表示没有向量。</param>
public sealed record GraphDocument(
    Guid Id,
    string FileName,
    Guid? TopicId,
    string? Summary,
    int ChunkCount,
    DateTimeOffset UpdatedAt,
    float[]? Centroid);

/// <summary>图谱用到的笔记行。</summary>
/// <param name="Id">笔记 ID。</param>
/// <param name="Title">标题。</param>
/// <param name="Category">分类。</param>
/// <param name="TopicId">所属专题。</param>
/// <param name="SourceDocumentIds">引用的资料 ID（已解析）。</param>
/// <param name="UpdatedAt">最后更新时间。</param>
public sealed record GraphNote(
    Guid Id,
    string Title,
    string Category,
    Guid? TopicId,
    IReadOnlyList<Guid> SourceDocumentIds,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 图谱的原始数据（数据层交给领域层，领域层负责裁剪、算边、给提示）。
/// </summary>
/// <param name="KnowledgeBaseExists">知识库是否存在；false 时调用方回 404。</param>
/// <param name="Documents">本库 Ready 资料（可能多于画得下的数量）。</param>
/// <param name="Notes">本库笔记。</param>
/// <param name="Topics">本库专题。</param>
/// <param name="TotalDocuments">Ready 资料总数（用于截断提示）。</param>
/// <param name="TotalNotes">笔记总数（用于截断提示）。</param>
/// <param name="ActiveIndexId">当前活动索引；<c>null</c> 表示没有，相似边将为空。</param>
/// <param name="Entities">已抽取的实体（只含可显示的）；为空表示还没抽取或没有模型。</param>
/// <param name="TotalEntities">本库可显示实体总数（用于截断提示）。</param>
/// <param name="Cooccurrences">实体共现对（在 SQL 里聚合，避免把全部提及行拉进内存）。</param>
public sealed record KnowledgeGraphRawData(
    bool KnowledgeBaseExists,
    IReadOnlyList<GraphDocument> Documents,
    IReadOnlyList<GraphNote> Notes,
    IReadOnlyList<TopicRef> Topics,
    int TotalDocuments,
    int TotalNotes,
    Guid? ActiveIndexId,
    IReadOnlyList<GraphEntity>? Entities = null,
    int TotalEntities = 0,
    IReadOnlyList<EntityCooccurrence>? Cooccurrences = null)
{
    /// <summary>知识库不存在时的空数据（端点据此回 404）。</summary>
    public static KnowledgeGraphRawData Missing { get; } = new(false, [], [], [], 0, 0, null);
}

/// <summary>
/// 图谱的只读查询端口。
///
/// <para>
/// 与活跃度一样独立于 <c>KnowledgeBaseStore</c>：这里要跨资料、笔记、专题、索引向量四张表读，
/// 而 <c>KnowledgeBaseStore</c> 的职责是资料生命周期与状态机。
/// </para>
/// </summary>
public interface IKnowledgeGraphQuery
{
    /// <summary>
    /// 读取构图所需的原始数据。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="maxDocuments">最多读取多少份资料（按更新时间倒序）。</param>
    /// <param name="maxNotes">最多读取多少篇笔记（按更新时间倒序）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>原始数据；知识库不存在时返回 <see cref="KnowledgeGraphRawData.Missing"/>。</returns>
    Task<KnowledgeGraphRawData> LoadAsync(
        Guid knowledgeBaseId,
        int maxDocuments,
        int maxNotes,
        CancellationToken cancellationToken);
}
