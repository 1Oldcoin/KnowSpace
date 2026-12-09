namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>名字解析的三种结局。</summary>
public enum EntityResolutionKind
{
    /// <summary>命中已有实体。</summary>
    Existing,

    /// <summary>库里没有，需要新建。</summary>
    New,

    /// <summary>这个写法被用户屏蔽了，直接跳过。</summary>
    Blocked,
}

/// <summary>
/// 名字解析结果。
/// </summary>
/// <param name="Kind">结局。</param>
/// <param name="EntityId">命中时指向的实体（已跟随合并链走到最终目标）。</param>
/// <param name="MatchedName">命中的是哪个写法（用于说明"为什么归到这里"）。</param>
public readonly record struct EntityResolution(EntityResolutionKind Kind, Guid? EntityId, string? MatchedName)
{
    /// <summary>命中的实体 ID；需要新建或已屏蔽时为 null。</summary>
    public Guid? ResolvedId => Kind == EntityResolutionKind.Existing ? EntityId : null;
}

/// <summary>
/// 「这个名字归哪个实体」的判定表。
///
/// <para>
/// 纯内存结构，由一批实体构造，之后只读。这样合并链、别名、屏蔽三件事
/// 都能被穷举测试钉住，而不是只能连真库点一遍。
/// </para>
///
/// <para>
/// <b>为什么必须跟随合并链</b>：A 合并进 B、B 又合并进 C 之后，
/// 名字表里仍然留着 A→B、B→C 两条路标。如果只走一跳，
/// 下次抽取会把 A 又挂到 B 上（B 已经是 Merged 状态），于是出现"幽灵实体"。
/// </para>
/// </summary>
public sealed class EntityDirectory
{
    /// <summary>合并链的最大跟随跳数。超过就当作"数据坏了"，不再跟随。</summary>
    public const int MaxMergeDepth = 8;

    /// <summary>归一化名字（含别名）→ 实体 ID。</summary>
    private readonly Dictionary<string, Guid> _nameIndex = new(StringComparer.Ordinal);

    /// <summary>实体 ID → 实体。</summary>
    private readonly Dictionary<Guid, KnowledgeEntity> _byId;

    /// <summary>用一批实体构造索引。后加入的同名项不会覆盖先加入的（先来的赢，保证确定性）。</summary>
    /// <param name="entities">实体列表。</param>
    public EntityDirectory(IReadOnlyList<KnowledgeEntity> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);

        _byId = new Dictionary<Guid, KnowledgeEntity>(entities.Count);
        foreach (var entity in entities)
        {
            _byId[entity.Id] = entity;
            _nameIndex.TryAdd(entity.NormalizedName, entity.Id);

            foreach (var alias in entity.Aliases)
            {
                if (EntityNames.Normalize(alias) is { } normalized) _nameIndex.TryAdd(normalized, entity.Id);
            }
        }
    }

    /// <summary>建库时的空目录。</summary>
    public static EntityDirectory Empty { get; } = new([]);

    /// <summary>已知实体数量。</summary>
    public int Count => _byId.Count;

    /// <summary>
    /// 解析一个（已归一化的）名字。
    /// </summary>
    /// <param name="normalizedName">归一化名字。</param>
    /// <returns>解析结果。</returns>
    public EntityResolution Resolve(string normalizedName)
    {
        if (string.IsNullOrEmpty(normalizedName)) return new EntityResolution(EntityResolutionKind.New, null, null);

        if (!_nameIndex.TryGetValue(normalizedName, out var entityId))
            return new EntityResolution(EntityResolutionKind.New, null, null);

        var final = FollowMergeChain(entityId, out var matched);
        if (final is null) return new EntityResolution(EntityResolutionKind.Blocked, null, matched);

        return final.Status == EntityStatuses.Blocked
            ? new EntityResolution(EntityResolutionKind.Blocked, null, matched)
            : new EntityResolution(EntityResolutionKind.Existing, final.Id, matched);
    }

    /// <summary>
    /// 取某个实体及其全部"合并到它"的前身名字，用于合并时保留可追溯的别名。
    /// </summary>
    /// <param name="entityId">实体 ID。</param>
    /// <returns>指向该实体的所有名字（含别名）；实体不存在时为空。</returns>
    public IReadOnlyList<string> CollectNames(Guid entityId)
    {
        if (!_byId.ContainsKey(entityId)) return [];

        var names = new List<string>();
        foreach (var (name, owner) in _nameIndex)
        {
            if (owner != entityId) continue;
            names.Add(name);
        }

        // 名字表里的 key 是归一化形式，可能丢掉原始大小写，所以补上规范名本身。
        if (_byId[entityId].Name is { Length: > 0 } display) names.Add(display);
        return names;
    }

    /// <summary>
    /// 沿着 <c>MergedIntoId</c> 走到最终目标。
    /// </summary>
    /// <param name="entityId">起点。</param>
    /// <param name="matchedName">命中时的名字（用于解释归属）。</param>
    /// <returns>最终实体；链断了或成环时返回 null。</returns>
    private KnowledgeEntity? FollowMergeChain(Guid entityId, out string? matchedName)
    {
        matchedName = null;

        var current = entityId;
        var visited = new HashSet<Guid>();
        for (var depth = 0; depth < MaxMergeDepth; depth++)
        {
            if (!visited.Add(current)) return null; // 成环：数据坏了，拒绝跟随
            if (!_byId.TryGetValue(current, out var entity)) return null;

            matchedName ??= entity.Name;
            if (entity.Status != EntityStatuses.Merged) return entity;

            if (entity.MergedIntoId is not { } next) return null; // 标记合并却没有目标
            current = next;
        }

        // 链条太长：说明有人手工造了循环合并，拒绝跟随而不是死循环。
        return null;
    }
}
