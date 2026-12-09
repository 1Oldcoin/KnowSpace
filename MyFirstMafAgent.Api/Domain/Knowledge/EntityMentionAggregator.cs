namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>一个切片抽出来的候选实体。</summary>
/// <param name="ChunkIndex">切片序号。</param>
/// <param name="Candidates">该切片抽出的候选。</param>
public sealed record ChunkCandidates(int ChunkIndex, IReadOnlyList<EntityCandidate> Candidates);

/// <summary>聚合结果。</summary>
/// <param name="Hits">归一后的命中（同名已合并）。</param>
/// <param name="SkippedBlocked">因为被屏蔽而跳过的候选数。</param>
/// <param name="SkippedLimit">因为超出单份资料上限而被丢弃的候选数。</param>
public sealed record EntityAggregation(
    IReadOnlyList<EntityHit> Hits,
    int SkippedBlocked,
    int SkippedLimit);

/// <summary>
/// 把"每个切片各抽了一批候选"聚合成"这份资料命中了哪些实体"。
///
/// <para>
/// 纯函数，是 N5 唯一真正容易算错的地方：同一概念在 5 个切片里都出现，
/// 必须只产出 1 条命中、但记 5 次提及；两个不同写法归一后相同，必须合成 1 条；
/// 命中已有实体时要跟随合并链，而不是新建一个同名实体。
/// </para>
///
/// <para>
/// 「提及次数」按<b>不同切片</b>计数，不按出现字数：同一段里刷 20 次同一个词不代表更重要，
/// 只在多个切片都出现才说明它是这篇文章的主线。
/// </para>
/// </summary>
public static class EntityMentionAggregator
{
    /// <summary>
    /// 聚合。
    /// </summary>
    /// <param name="chunks">每个切片的候选。</param>
    /// <param name="directory">已有实体索引。</param>
    /// <returns>聚合结果。</returns>
    public static EntityAggregation Aggregate(
        IReadOnlyList<ChunkCandidates> chunks,
        EntityDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(directory);

        // 聚合键：命中已有实体时用实体 ID，需要新建时用归一化名字。
        // 用字符串统一承载，避免"同名但一个命中、一个新建"这种分裂。
        var order = new List<string>();
        var buckets = new Dictionary<string, Bucket>(StringComparer.Ordinal);
        var skippedBlocked = 0;
        var skippedLimit = 0;

        foreach (var chunk in chunks)
        {
            // 同一切片里重复出现只算一次提及，所以按切片去重。
            var seenInChunk = new HashSet<string>(StringComparer.Ordinal);

            foreach (var candidate in chunk.Candidates)
            {
                var normalized = EntityNames.Normalize(candidate.Name);
                var display = EntityNames.ToDisplayName(candidate.Name);
                if (normalized is null || display is null) continue;

                var resolution = directory.Resolve(normalized);
                if (resolution.Kind == EntityResolutionKind.Blocked)
                {
                    skippedBlocked++;
                    continue;
                }

                var key = resolution.ResolvedId is { } id ? $"id:{id:D}" : $"name:{normalized}";
                if (!seenInChunk.Add(key)) continue;

                if (!buckets.TryGetValue(key, out var bucket))
                {
                    if (buckets.Count >= EntityLimits.MaxEntitiesPerDocument)
                    {
                        skippedLimit++;
                        continue;
                    }

                    bucket = new Bucket(resolution.ResolvedId, display, normalized, EntityKinds.Normalize(candidate.Kind), chunk.ChunkIndex);
                    buckets[key] = bucket;
                    order.Add(key);
                }

                bucket.MentionChunks.Add(chunk.ChunkIndex);
                bucket.Snippet ??= EntityNames.TruncateSnippet(candidate.Snippet);
                foreach (var alias in candidate.Aliases)
                {
                    if (bucket.Aliases.Count >= EntityLimits.MaxAliases) break;
                    var aliasDisplay = EntityNames.ToDisplayName(alias);
                    if (aliasDisplay is null) continue;
                    if (string.Equals(EntityNames.Normalize(aliasDisplay), normalized, StringComparison.Ordinal)) continue;
                    if (!bucket.Aliases.Contains(aliasDisplay, StringComparer.OrdinalIgnoreCase)) bucket.Aliases.Add(aliasDisplay);
                }
            }
        }

        var hits = new List<EntityHit>(order.Count);
        foreach (var key in order)
        {
            var bucket = buckets[key];
            hits.Add(new EntityHit(
                bucket.EntityId,
                bucket.DisplayName,
                bucket.NormalizedName,
                bucket.Kind,
                bucket.Aliases,
                bucket.FirstChunkIndex,
                bucket.MentionChunks.Count,
                bucket.Snippet));
        }

        return new EntityAggregation(hits, skippedBlocked, skippedLimit);
    }

    /// <summary>聚合过程中的一个桶。可变，只在一次聚合内部使用。</summary>
    private sealed class Bucket(Guid? entityId, string displayName, string normalizedName, string kind, int firstChunkIndex)
    {
        /// <summary>命中已有实体时为该 ID；null 表示需要新建。</summary>
        public Guid? EntityId { get; } = entityId;

        /// <summary>显示名。</summary>
        public string DisplayName { get; } = displayName;

        /// <summary>归一化名字。</summary>
        public string NormalizedName { get; } = normalizedName;

        /// <summary>归一后的类型。</summary>
        public string Kind { get; } = kind;

        /// <summary>首次出现的切片序号。</summary>
        public int FirstChunkIndex { get; } = firstChunkIndex;

        /// <summary>出现过的切片序号（用集合去重）。</summary>
        public HashSet<int> MentionChunks { get; } = [];

        /// <summary>别名。</summary>
        public List<string> Aliases { get; } = [];

        /// <summary>证据片段（取第一个非空）。</summary>
        public string? Snippet { get; set; }
    }
}
