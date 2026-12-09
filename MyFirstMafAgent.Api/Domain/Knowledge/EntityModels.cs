namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>
/// 实体状态。
///
/// <para>
/// <b>不用硬删除</b>：用户删掉一个实体，往往是因为它是个错词（"的"、"我们"）。
/// 如果硬删，下一次抽取会把它重新抽出来——用户会觉得"删了又回来了"。
/// 所以删除 = <see cref="Blocked"/>，行还在、名字还占着唯一键，抽取时被跳过。
/// </para>
/// </summary>
public static class EntityStatuses
{
    /// <summary>正常可用。</summary>
    public const string Active = "active";

    /// <summary>已被合并到另一个实体；本行只作为"这个名字属于谁"的路标保留。</summary>
    public const string Merged = "merged";

    /// <summary>被用户屏蔽；抽取时跳过，界面上默认不显示。</summary>
    public const string Blocked = "blocked";

    /// <summary>判断是否为已知状态。</summary>
    /// <param name="value">待校验的值。</param>
    /// <returns>取值合法时返回 true。</returns>
    public static bool IsValid(string? value) => value is Active or Merged or Blocked;
}

/// <summary>
/// 实体抽取的规模与长度口径。全部集中在这里，测试与文档都引用同一份数字。
/// </summary>
public static class EntityLimits
{
    /// <summary>单个知识库最多保留多少个实体。再多对"看清结构"没有帮助，只会让图变成一锅粥。</summary>
    public const int MaxEntitiesPerKnowledgeBase = 400;

    /// <summary>实体名最短长度。单字（"的""了""书"）几乎都是切词噪音。</summary>
    public const int MinNameLength = 2;

    /// <summary>实体名最长长度。超过它多半是模型抄了一整句。</summary>
    public const int MaxNameLength = 40;

    /// <summary>单个实体最多几个别名。</summary>
    public const int MaxAliases = 8;

    /// <summary>证据片段的最大长度。</summary>
    public const int MaxSnippetLength = 160;

    /// <summary>单次请求最多喂给模型多少个切片。切片太多会把上下文挤满、答案反而更差。</summary>
    public const int MaxChunksPerCall = 6;

    /// <summary>单个实体在图里最多连几条共现边。</summary>
    public const int MaxCooccurrenceNeighbors = 3;

    /// <summary>单份资料一次最多产出多少个实体（防止模型吐出一整篇关键词表）。</summary>
    public const int MaxEntitiesPerDocument = 40;
}

/// <summary>实体类型常量。只做粗分类，用于图例与提示词，不参与任何匹配。</summary>
public static class EntityKinds
{
    /// <summary>概念 / 术语。</summary>
    public const string Concept = "concept";

    /// <summary>技术 / 工具 / 产品。</summary>
    public const string Technology = "technology";

    /// <summary>人物。</summary>
    public const string Person = "person";

    /// <summary>组织 / 机构。</summary>
    public const string Organization = "organization";

    /// <summary>其它或未分类。</summary>
    public const string Other = "other";

    /// <summary>把模型的自由文本归一到已知取值。</summary>
    /// <param name="value">模型给出的类型。</param>
    /// <returns>已知取值之一；无法识别时返回 <see cref="Other"/>。</returns>
    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Concept => Concept,
        Technology => Technology,
        "tool" or "product" or "framework" => Technology,
        Person => Person,
        "people" => Person,
        Organization => Organization,
        "org" or "company" => Organization,
        _ => Other
    };
}

/// <summary>
/// 一个实体。
/// </summary>
/// <param name="Id">实体 ID。</param>
/// <param name="KnowledgeBaseId">所属知识库。</param>
/// <param name="Name">显示名（保留用户/模型给的原始大小写与写法）。</param>
/// <param name="NormalizedName">归一化后的名字，用于匹配；同一知识库内唯一。</param>
/// <param name="Kind">类型，见 <see cref="EntityKinds"/>。</param>
/// <param name="Status">状态，见 <see cref="EntityStatuses"/>。</param>
/// <param name="MergedIntoId">被合并到哪个实体；仅 <see cref="EntityStatuses.Merged"/> 时有值。</param>
/// <param name="MentionCount">出现次数（所有资料的切片命中数之和）。</param>
/// <param name="DocumentCount">出现在多少份资料里。</param>
/// <param name="Aliases">别名（显示形式，与 <see cref="Name"/> 不同才算别名）。</param>
/// <param name="CreatedAt">创建时间。</param>
/// <param name="UpdatedAt">最后更新时间。</param>
public sealed record KnowledgeEntity(
    Guid Id,
    Guid KnowledgeBaseId,
    string Name,
    string NormalizedName,
    string Kind,
    string Status,
    Guid? MergedIntoId,
    int MentionCount,
    int DocumentCount,
    IReadOnlyList<string> Aliases,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>是否可以在图上显示（正常且确实被提到过）。</summary>
    /// <returns>true 表示可用。</returns>
    public bool IsVisible() => Status == EntityStatuses.Active && DocumentCount > 0;
}

/// <summary>
/// 模型抽出来的一个候选实体。
/// </summary>
/// <param name="Name">模型给的原始名字。</param>
/// <param name="Kind">类型（自由文本，写入前会被归一）。</param>
/// <param name="Aliases">模型认为的同义写法。</param>
/// <param name="Snippet">原文证据片段（可用于核对，也可能为空）。</param>
public sealed record EntityCandidate(
    string Name,
    string? Kind,
    IReadOnlyList<string> Aliases,
    string? Snippet);

/// <summary>一份资料里的一个切片文本（抽取的输入）。</summary>
/// <param name="ChunkId">切片 ID。</param>
/// <param name="ChunkIndex">切片序号，从 0 开始。</param>
/// <param name="Content">切片正文。</param>
public sealed record EntitySourceChunk(long ChunkId, int ChunkIndex, string Content);

/// <summary>
/// 抽取目标的完整输入：资料元数据 + 当前版本的切片。
/// </summary>
/// <param name="DocumentId">资料 ID。</param>
/// <param name="KnowledgeBaseId">所属知识库。</param>
/// <param name="FileName">文件名（用于提示词上下文）。</param>
/// <param name="ContentVersion">内容版本；用于幂等键，重新解析后需要重新抽取。</param>
/// <param name="Chunks">当前版本的切片。</param>
public sealed record EntityExtractionTarget(
    Guid DocumentId,
    Guid KnowledgeBaseId,
    string FileName,
    int ContentVersion,
    IReadOnlyList<EntitySourceChunk> Chunks);

/// <summary>
/// 归一后、准备落库的一个实体命中。
/// </summary>
/// <param name="EntityId">命中已有实体时为该 ID；<c>null</c> 表示需要新建。</param>
/// <param name="Name">显示名。</param>
/// <param name="NormalizedName">归一化名字。</param>
/// <param name="Kind">归一后的类型。</param>
/// <param name="Aliases">额外别名。</param>
/// <param name="ChunkIndex">首次出现的切片序号。</param>
/// <param name="MentionCount">在这份资料里命中的切片数。</param>
/// <param name="Snippet">证据片段。</param>
public sealed record EntityHit(
    Guid? EntityId,
    string Name,
    string NormalizedName,
    string Kind,
    IReadOnlyList<string> Aliases,
    int ChunkIndex,
    int MentionCount,
    string? Snippet);

/// <summary>写入一份资料的命中结果。</summary>
/// <param name="Created">新建的实体数。</param>
/// <param name="Linked">命中已有实体的条数。</param>
/// <param name="SkippedBlocked">因为被用户屏蔽而跳过的条数。</param>
/// <param name="SkippedLimit">因为实体数达上限而跳过的条数。</param>
public sealed record EntityWriteResult(int Created, int Linked, int SkippedBlocked, int SkippedLimit);

/// <summary>合并结果。</summary>
/// <param name="Merged">是否真的执行了合并。</param>
/// <param name="Error">未合并的原因（可读文本）。</param>
/// <param name="Target">合并后的目标实体。</param>
public sealed record EntityMergeResult(bool Merged, string? Error, KnowledgeEntity? Target)
{
    /// <summary>构造一个失败结果。</summary>
    /// <param name="error">原因。</param>
    /// <returns>失败结果。</returns>
    public static EntityMergeResult Failed(string error) => new(false, error, null);
}

/// <summary>
/// 用于构图的一批实体：只需要"这个名字出现在哪些资料里"。
/// </summary>
/// <param name="Id">实体 ID。</param>
/// <param name="Name">显示名。</param>
/// <param name="Kind">类型。</param>
/// <param name="MentionCount">出现次数（切片命中数之和）。</param>
/// <param name="DocumentCount">出现在多少份资料里（<b>完整</b>计数，不受 <paramref name="DocumentIds"/> 裁剪影响）。</param>
/// <param name="DocumentIds">出现在哪些资料里（去重，可能被裁剪；仅用于画"提及"边）。</param>
public sealed record GraphEntity(
    Guid Id,
    string Name,
    string Kind,
    int MentionCount,
    int DocumentCount,
    IReadOnlyList<Guid> DocumentIds);

/// <summary>
/// 两个实体共同出现在多少份资料里。共现在 SQL 里算，避免把全部提及行拉到内存。
/// </summary>
/// <param name="Left">实体 A（ID 较小的一方，保证不重复）。</param>
/// <param name="Right">实体 B。</param>
/// <param name="SharedDocuments">共同出现的资料数。</param>
public sealed record EntityCooccurrence(Guid Left, Guid Right, int SharedDocuments);

/// <summary>
/// 实体仓储端口：读取（构图 / 列表）、纠错（改名 / 别名 / 合并 / 屏蔽）、写入（抽取结果）。
///
/// <para>
/// 「哪个名字归哪个实体」的判定不在这里，而在 <see cref="EntityDirectory"/>：
/// 那是一段纯逻辑，放在领域层才能被穷举测试，而不是只能连真库试。
/// </para>
/// </summary>
public interface IEntityRepository
{
    /// <summary>建表。结构检查由 <c>SchemaStamp</c> 决定是否跳过。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="ensureSchema">是否执行 DDL。</param>
    Task InitializeAsync(CancellationToken cancellationToken, bool ensureSchema = true);

    /// <summary>读取构图所需实体（只含 active 且至少出现在一份资料里的）。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="maxEntities">最多返回多少个（按出现资料数、次数排序）。</param>
    /// <param name="maxDocumentsPerEntity">每个实体最多带多少份资料 ID（只影响"提及"边）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实体、以及它们之间的共现对。</returns>
    Task<EntityGraphData> LoadForGraphAsync(
        Guid knowledgeBaseId,
        int maxEntities,
        int maxDocumentsPerEntity,
        CancellationToken cancellationToken);

    /// <summary>列出实体。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="includeInactive">是否包含已合并与被屏蔽的。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<KnowledgeEntity>> ListAsync(
        Guid knowledgeBaseId,
        bool includeInactive,
        CancellationToken cancellationToken);

    /// <summary>读取单个实体（含任何状态）。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<KnowledgeEntity?> GetAsync(Guid entityId, CancellationToken cancellationToken);

    /// <summary>改名。归一化后与其他实体重名时返回失败。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="name">新名字。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<EntityMergeResult> RenameAsync(Guid entityId, string name, CancellationToken cancellationToken);

    /// <summary>追加别名。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="aliases">别名列表。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<EntityMergeResult> AddAliasesAsync(
        Guid entityId,
        IReadOnlyList<string> aliases,
        CancellationToken cancellationToken);

    /// <summary>把 <paramref name="sourceId"/> 合并进 <paramref name="targetId"/>。</summary>
    /// <param name="targetId">保留的实体。</param>
    /// <param name="sourceId">被合并掉的实体。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<EntityMergeResult> MergeAsync(Guid targetId, Guid sourceId, CancellationToken cancellationToken);

    /// <summary>屏蔽（等价于"删除"，但保留名字占位，避免下次抽取复活）。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> BlockAsync(Guid entityId, CancellationToken cancellationToken);

    /// <summary>取消屏蔽。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> UnblockAsync(Guid entityId, CancellationToken cancellationToken);

    /// <summary>
    /// 用一份资料的新抽取结果替换它原有的命中。
    ///
    /// <para>
    /// <b>先删后插</b>：重新抽取同一份资料必须得到同样的结果，而不是越抽越多。
    /// </para>
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="documentId">资料 ID。</param>
    /// <param name="hits">归一后的命中。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<EntityWriteResult> ReplaceDocumentMentionsAsync(
        Guid knowledgeBaseId,
        Guid documentId,
        IReadOnlyList<EntityHit> hits,
        CancellationToken cancellationToken);

    /// <summary>删除一份资料的全部命中（资料被删除时调用）。</summary>
    /// <param name="documentId">资料 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<int> DeleteDocumentMentionsAsync(Guid documentId, CancellationToken cancellationToken);

    /// <summary>需要抽取的资料队列：Ready 且已发布内容版本的资料。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="limit">最多返回多少条。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<EntityExtractionTask>> ListExtractionTargetsAsync(
        Guid knowledgeBaseId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>记录某份资料在某个内容版本上已经抽取过（用于跳过重复抽取）。</summary>
    /// <param name="documentId">资料 ID。</param>
    /// <param name="contentVersion">内容版本。</param>
    /// <param name="entityCount">本次抽出的实体数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task MarkExtractedAsync(Guid documentId, int contentVersion, int entityCount, CancellationToken cancellationToken);

    /// <summary>读取已抽取记录：资料 ID → 已抽取的内容版本。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyDictionary<Guid, int>> LoadExtractionStateAsync(
        Guid knowledgeBaseId,
        CancellationToken cancellationToken);
}

/// <summary>一份待抽取的资料。</summary>
/// <param name="DocumentId">资料 ID。</param>
/// <param name="FileName">文件名。</param>
/// <param name="ContentVersion">当前内容版本。</param>
/// <param name="ExtractedVersion">已抽取过的版本；0 表示从未抽取。</param>
public sealed record EntityExtractionTask(
    Guid DocumentId,
    string FileName,
    int ContentVersion,
    int ExtractedVersion);

/// <summary>构图用的实体数据。</summary>
/// <param name="Entities">实体。</param>
/// <param name="Cooccurrences">共现对（可能因行数上限而被截断）。</param>
public sealed record EntityGraphData(
    IReadOnlyList<GraphEntity> Entities,
    IReadOnlyList<EntityCooccurrence> Cooccurrences)
{
    /// <summary>没有任何实体。</summary>
    public static EntityGraphData Empty { get; } = new([], []);
}
