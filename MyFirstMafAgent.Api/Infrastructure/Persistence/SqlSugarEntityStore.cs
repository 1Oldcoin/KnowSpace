using System.Globalization;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Persistence;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// <c>kb_entities</c> 的映射实体。
///
/// <para>
/// 刻意<b>不</b>存 <c>mention_count</c> / <c>document_count</c>：这两个数随时可以从提及表算出来，
/// 存一份就得在新增、替换、合并、删除四条路径上都记得维护，漏一处就永久对不上。
/// 代价是读的时候多一个 <c>GROUP BY</c>——几百个实体的聚合比"修数据"便宜得多。
/// </para>
/// </summary>
[SugarTable("kb_entities")]
[SugarIndex(
    "ux_kb_entities_base_name",
    nameof(KnowledgeBaseId), OrderByType.Asc,
    nameof(NormalizedName), OrderByType.Asc,
    true)]
[SugarIndex("ix_kb_entities_base_status", nameof(KnowledgeBaseId), OrderByType.Asc, nameof(Status), OrderByType.Asc, false)]
public sealed class KnowledgeEntitySchemaEntity
{
    /// <summary>主键。</summary>
    [SugarColumn(ColumnName = "id", ColumnDataType = "uuid", IsPrimaryKey = true, IsNullable = false)]
    public Guid Id { get; set; }

    /// <summary>所属知识库。</summary>
    [SugarColumn(ColumnName = "knowledge_base_id", ColumnDataType = "uuid", IsNullable = false)]
    public Guid KnowledgeBaseId { get; set; }

    /// <summary>显示名。</summary>
    [SugarColumn(ColumnName = "name", ColumnDataType = "text", IsNullable = false)]
    public string Name { get; set; } = string.Empty;

    /// <summary>归一化名字；同库唯一，是"同一概念"的唯一判据。</summary>
    [SugarColumn(ColumnName = "normalized_name", ColumnDataType = "text", IsNullable = false)]
    public string NormalizedName { get; set; } = string.Empty;

    /// <summary>类型。</summary>
    [SugarColumn(ColumnName = "kind", ColumnDataType = "text", IsNullable = false, DefaultValue = "'other'")]
    public string Kind { get; set; } = EntityKinds.Other;

    /// <summary>状态，见 <see cref="EntityStatuses"/>。</summary>
    [SugarColumn(ColumnName = "status", ColumnDataType = "text", IsNullable = false, DefaultValue = "'active'")]
    public string Status { get; set; } = EntityStatuses.Active;

    /// <summary>被合并到哪个实体；仅在合并后有意义。</summary>
    [SugarColumn(ColumnName = "merged_into_id", ColumnDataType = "uuid", IsNullable = true)]
    public Guid? MergedIntoId { get; set; }

    /// <summary>
    /// 别名，换行分隔。
    ///
    /// <para>
    /// 用文本列而不是关联表：别名只用于内存里的名字索引，规模是"每个实体几个"，
    /// 为它多一张表和一套唯一约束不值得。代价是"别名不能与其他实体的正式名冲突"
    /// 这条规则只能由应用层保证（单用户桌面应用，不存在并发写入压力）。
    /// </para>
    /// </summary>
    [SugarColumn(ColumnName = "aliases", ColumnDataType = "text", IsNullable = false, DefaultValue = "''")]
    public string Aliases { get; set; } = string.Empty;

    /// <summary>创建时间。</summary>
    [SugarColumn(ColumnName = "created_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>最后更新时间。</summary>
    [SugarColumn(ColumnName = "updated_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// <c>kb_entity_mentions</c> 的映射实体：一个实体在一份资料里的命中。
///
/// <para>
/// 主键是 <c>(entity_id, document_id)</c>：同一份资料里同一个实体只留一行，
/// 记 <c>mention_count</c>（命中切片数）与首次出现的切片序号。
/// 这样"替换一份资料的抽取结果"就是简单的"删这文档的行 + 插新行"。
/// </para>
/// </summary>
[SugarTable("kb_entity_mentions")]
[SugarIndex("ix_kb_entity_mentions_document", nameof(DocumentId), OrderByType.Asc, false)]
public sealed class KnowledgeEntityMentionSchemaEntity
{
    /// <summary>实体 ID（联合主键之一）。</summary>
    [SugarColumn(ColumnName = "entity_id", ColumnDataType = "uuid", IsPrimaryKey = true, IsNullable = false)]
    public Guid EntityId { get; set; }

    /// <summary>资料 ID（联合主键之一）。</summary>
    [SugarColumn(ColumnName = "document_id", ColumnDataType = "uuid", IsPrimaryKey = true, IsNullable = false)]
    public Guid DocumentId { get; set; }

    /// <summary>首次出现的切片序号。</summary>
    [SugarColumn(ColumnName = "chunk_index", ColumnDataType = "int4", IsNullable = false, DefaultValue = "0")]
    public int ChunkIndex { get; set; }

    /// <summary>在这份资料里命中的切片数。</summary>
    [SugarColumn(ColumnName = "mention_count", ColumnDataType = "int4", IsNullable = false, DefaultValue = "1")]
    public int MentionCount { get; set; }

    /// <summary>证据片段。</summary>
    [SugarColumn(ColumnName = "snippet", ColumnDataType = "text", IsNullable = true)]
    public string? Snippet { get; set; }

    /// <summary>写入时间。</summary>
    [SugarColumn(ColumnName = "created_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// <c>kb_entity_extractions</c>：每份资料抽过的内容版本。
///
/// <para>
/// 用来跳过已经抽过且内容没变的资料。变化检测靠 <c>content_version</c> 而不是时间戳：
/// 资料重新解析后内容版本会 +1，此时必须重新抽取；而仅仅"打开一次"不算变化。
/// </para>
/// </summary>
[SugarTable("kb_entity_extractions")]
public sealed class KnowledgeEntityExtractionSchemaEntity
{
    /// <summary>资料 ID。</summary>
    [SugarColumn(ColumnName = "document_id", ColumnDataType = "uuid", IsPrimaryKey = true, IsNullable = false)]
    public Guid DocumentId { get; set; }

    /// <summary>抽取时的内容版本。</summary>
    [SugarColumn(ColumnName = "content_version", ColumnDataType = "int4", IsNullable = false)]
    public int ContentVersion { get; set; }

    /// <summary>抽出的实体数。</summary>
    [SugarColumn(ColumnName = "entity_count", ColumnDataType = "int4", IsNullable = false, DefaultValue = "0")]
    public int EntityCount { get; set; }

    /// <summary>抽取时间。</summary>
    [SugarColumn(ColumnName = "extracted_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset ExtractedAt { get; set; }
}

/// <summary>
/// 实体仓储（SqlSugar 实现）。
///
/// <para>
/// 这里只做"存取"，不做"这个名字该归谁"的判断——后者在
/// <see cref="EntityDirectory"/> 与 <see cref="EntityMentionAggregator"/> 里，
/// 因为它们必须能被穷举测试。
/// </para>
/// </summary>
public sealed class SqlSugarEntityStore(
    SqlSugarScope database,
    ILogger<SqlSugarEntityStore>? logger = null) : IEntityRepository
{
    /// <summary>别名分隔符。用换行：概念名里可能合法地出现逗号（"Kubernetes, 简称 k8s"）。</summary>
    private const char AliasSeparator = '\n';

    /// <summary>共现查询最多返回多少对。再多说明实体太碎，图也画不清。</summary>
    private const int MaxCooccurrenceRows = 4000;

    /// <summary>实体按"出现在多少份资料"排序时的读法（计数在 SQL 里聚合）。</summary>
    private const string EntityStatsSql = """
        SELECT e.id AS "Id", e.name AS "Name", e.kind AS "Kind",
               COALESCE(m.mentions, 0)::int AS "MentionCount",
               COALESCE(m.documents, 0)::int AS "DocumentCount"
        FROM kb_entities AS e
        LEFT JOIN (
            SELECT entity_id, SUM(mention_count) AS mentions, COUNT(*) AS documents
            FROM kb_entity_mentions
            GROUP BY entity_id
        ) AS m ON m.entity_id = e.id
        WHERE e.knowledge_base_id = @kb AND e.status = 'active'
        ORDER BY COALESCE(m.documents, 0) DESC, COALESCE(m.mentions, 0) DESC, e.name ASC
        LIMIT @limit
        """;

    /// <summary>
    /// 某个实体出现在哪些资料里。
    ///
    /// <para>
    /// 用 <c>knowledge_base_id</c> 关联而不是 <c>entity_id = ANY(@ids)</c>：
    /// SqlSugar 会把数组参数展开成 <c>@ids0,@ids1,…</c>，在 <c>ANY(…)</c> 里就是语法错误。
    /// 一个库最多几百个实体，多一个 JOIN 比"拼一长串参数"更可预测。
    /// </para>
    /// </summary>
    private const string EntityDocumentsSql = """
        SELECT m.entity_id AS "EntityId", m.document_id AS "DocumentId"
        FROM kb_entity_mentions AS m
        JOIN kb_entities AS e ON e.id = m.entity_id
        WHERE e.knowledge_base_id = @kb AND e.status = 'active'
        ORDER BY m.entity_id, m.chunk_index
        """;

    /// <summary>
    /// 共现对：同处一份资料的实体两两配对，按共享资料数倒序。
    /// 用 <c>a.entity_id &lt; b.entity_id</c> 去重，天然避免 (A,B) 与 (B,A) 各来一次。
    /// </summary>
    private const string CooccurrenceSql = """
        SELECT a.entity_id AS "Left", b.entity_id AS "Right", COUNT(*)::int AS "SharedDocuments"
        FROM kb_entity_mentions AS a
        JOIN kb_entity_mentions AS b
          ON a.document_id = b.document_id AND a.entity_id < b.entity_id
        JOIN kb_entities AS ea ON ea.id = a.entity_id AND ea.status = 'active' AND ea.knowledge_base_id = @kb
        JOIN kb_entities AS eb ON eb.id = b.entity_id AND eb.status = 'active' AND eb.knowledge_base_id = @kb
        GROUP BY a.entity_id, b.entity_id
        ORDER BY COUNT(*) DESC
        LIMIT @limit
        """;

    /// <summary>建表。结构检查由 <c>SchemaStamp</c> 决定是否跳过。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="ensureSchema">是否执行 DDL。</param>
    public Task InitializeAsync(CancellationToken cancellationToken, bool ensureSchema = true)
    {
        if (!ensureSchema) return Task.CompletedTask;

        database.CodeFirst.InitTables<KnowledgeEntitySchemaEntity>();
        database.CodeFirst.InitTables<KnowledgeEntityMentionSchemaEntity>();
        database.CodeFirst.InitTables<KnowledgeEntityExtractionSchemaEntity>();
        logger?.LogInformation("Entity schema ready");
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task<EntityGraphData> LoadForGraphAsync(
        Guid knowledgeBaseId,
        int maxEntities,
        int maxDocumentsPerEntity,
        CancellationToken cancellationToken)
    {
        var limit = Math.Clamp(maxEntities, 1, EntityLimits.MaxEntitiesPerKnowledgeBase);
        var stats = await database.Ado.SqlQueryAsync<EntityStatsRow>(
            EntityStatsSql,
            new SugarParameter("@kb", knowledgeBaseId),
            new SugarParameter("@limit", limit)).ConfigureAwait(false);

        // 没有实体时不要再去查共现：那条 SQL 在没有行的情况下也要扫两张表。
        if (stats.Count == 0) return EntityGraphData.Empty;

        var entityIds = stats.Select(row => row.Id).ToArray();
        var documentCap = Math.Clamp(maxDocumentsPerEntity, 1, 500);
        var links = await database.Ado.SqlQueryAsync<EntityDocumentRow>(
            EntityDocumentsSql,
            new SugarParameter("@kb", knowledgeBaseId)).ConfigureAwait(false);

        var documentsByEntity = new Dictionary<Guid, List<Guid>>(entityIds.Length);
        foreach (var link in links)
        {
            if (!documentsByEntity.TryGetValue(link.EntityId, out var list))
            {
                list = [];
                documentsByEntity[link.EntityId] = list;
            }

            if (list.Count < documentCap) list.Add(link.DocumentId);
        }

        var entities = new List<GraphEntity>(stats.Count);
        foreach (var row in stats)
        {
            entities.Add(new GraphEntity(
                row.Id,
                row.Name ?? string.Empty,
                row.Kind ?? EntityKinds.Other,
                row.MentionCount,
                row.DocumentCount,
                documentsByEntity.TryGetValue(row.Id, out var ids) ? ids : []));
        }

        var cooccurrences = await database.Ado.SqlQueryAsync<CooccurrenceRow>(
            CooccurrenceSql,
            new SugarParameter("@kb", knowledgeBaseId),
            new SugarParameter("@limit", MaxCooccurrenceRows)).ConfigureAwait(false);

        var pairs = cooccurrences
            .Select(row => new EntityCooccurrence(row.Left, row.Right, row.SharedDocuments))
            .ToList();

        return new EntityGraphData(entities, pairs);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<KnowledgeEntity>> ListAsync(
        Guid knowledgeBaseId,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.KnowledgeBaseId == knowledgeBaseId)
            .WhereIF(!includeInactive, entity => entity.Status == EntityStatuses.Active)
            .OrderBy(entity => entity.Name, OrderByType.Asc)
            .ToListAsync(cancellationToken);

        if (rows.Count == 0) return [];

        var counts = await LoadCountsAsync(knowledgeBaseId).ConfigureAwait(false);

        return rows
            .Select(row => ToDomain(row, counts))
            .OrderByDescending(entity => entity.DocumentCount)
            .ThenByDescending(entity => entity.MentionCount)
            .ThenBy(entity => entity.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc/>
    public async Task<KnowledgeEntity?> GetAsync(Guid entityId, CancellationToken cancellationToken)
    {
        var row = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.Id == entityId)
            .FirstAsync(cancellationToken);
        if (row is null) return null;

        var counts = await LoadCountsAsync(row.KnowledgeBaseId).ConfigureAwait(false);
        return ToDomain(row, counts);
    }

    /// <inheritdoc/>
    public async Task<EntityMergeResult> RenameAsync(
        Guid entityId,
        string name,
        CancellationToken cancellationToken)
    {
        var normalized = EntityNames.Normalize(name);
        var display = EntityNames.ToDisplayName(name);
        if (normalized is null || display is null)
            return EntityMergeResult.Failed($"名字不合法（需要 {EntityLimits.MinNameLength}~{EntityLimits.MaxNameLength} 个字符，且包含字母或汉字）。");

        var row = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.Id == entityId)
            .FirstAsync(cancellationToken);
        if (row is null) return EntityMergeResult.Failed("实体不存在。");
        if (row.Status == EntityStatuses.Merged) return EntityMergeResult.Failed("这个实体已经被合并，请先还原它。");

        if (await IsNameTakenAsync(row.KnowledgeBaseId, normalized, entityId).ConfigureAwait(false))
            return EntityMergeResult.Failed("已经有一个同名或同别名的实体了，请改用「合并」。");

        // 旧名字降级成别名，否则改名之后下次抽取会把旧名字当新实体重新建出来。
        var aliases = ReadAliases(row.Aliases);
        if (!string.Equals(row.NormalizedName, normalized, StringComparison.Ordinal))
            AddAlias(aliases, row.Name);

        await database.Updateable<KnowledgeEntitySchemaEntity>()
            .SetColumns(entity => new KnowledgeEntitySchemaEntity
            {
                Name = display,
                NormalizedName = normalized,
                Aliases = string.Join(AliasSeparator, aliases),
                UpdatedAt = DateTimeOffset.UtcNow
            })
            .Where(entity => entity.Id == entityId)
            .ExecuteCommandAsync(cancellationToken);

        return new EntityMergeResult(true, null, await GetAsync(entityId, cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public async Task<EntityMergeResult> AddAliasesAsync(
        Guid entityId,
        IReadOnlyList<string> aliases,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aliases);

        var row = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.Id == entityId)
            .FirstAsync(cancellationToken);
        if (row is null) return EntityMergeResult.Failed("实体不存在。");
        if (row.Status != EntityStatuses.Active) return EntityMergeResult.Failed("只有正常状态的实体才能加别名。");

        var existing = ReadAliases(row.Aliases);
        foreach (var raw in aliases)
        {
            var normalized = EntityNames.Normalize(raw);
            var display = EntityNames.ToDisplayName(raw);
            if (normalized is null || display is null) continue;
            if (string.Equals(normalized, row.NormalizedName, StringComparison.Ordinal)) continue;

            // 别名与别的实体重名会让"这个名字归谁"出现二义，必须拒绝而不是默默接受。
            if (await IsNameTakenAsync(row.KnowledgeBaseId, normalized, entityId).ConfigureAwait(false))
                return EntityMergeResult.Failed($"「{display}」已经是另一个实体的名字或别名。");

            AddAlias(existing, display);
        }

        if (existing.Count > EntityLimits.MaxAliases)
            existing = existing.Take(EntityLimits.MaxAliases).ToList();

        await database.Updateable<KnowledgeEntitySchemaEntity>()
            .SetColumns(entity => new KnowledgeEntitySchemaEntity
            {
                Aliases = string.Join(AliasSeparator, existing),
                UpdatedAt = DateTimeOffset.UtcNow
            })
            .Where(entity => entity.Id == entityId)
            .ExecuteCommandAsync(cancellationToken);

        return new EntityMergeResult(true, null, await GetAsync(entityId, cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public async Task<EntityMergeResult> MergeAsync(
        Guid targetId,
        Guid sourceId,
        CancellationToken cancellationToken)
    {
        if (targetId == sourceId) return EntityMergeResult.Failed("不能把实体合并到自己。");

        var target = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.Id == targetId)
            .FirstAsync(cancellationToken);
        if (target is null) return EntityMergeResult.Failed("目标实体不存在。");
        if (target.Status != EntityStatuses.Active) return EntityMergeResult.Failed("目标实体不是正常状态。");

        var source = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.Id == sourceId)
            .FirstAsync(cancellationToken);
        if (source is null) return EntityMergeResult.Failed("被合并的实体不存在。");
        if (source.KnowledgeBaseId != target.KnowledgeBaseId) return EntityMergeResult.Failed("两个实体不属于同一个知识库。");
        if (source.Status == EntityStatuses.Merged) return EntityMergeResult.Failed("这个实体已经被合并过了。");
        if (source.Status == EntityStatuses.Blocked) return EntityMergeResult.Failed("被屏蔽的实体不能合并，请先取消屏蔽。");

        // 别名继承：被合并实体的名字与全部别名都要变成目标实体的别名，
        // 否则旧名字会在下一次抽取里复活成一个新实体。
        var aliases = ReadAliases(target.Aliases);
        AddAlias(aliases, source.Name);
        foreach (var alias in ReadAliases(source.Aliases)) AddAlias(aliases, alias);
        if (aliases.Count > EntityLimits.MaxAliases) aliases = aliases.Take(EntityLimits.MaxAliases).ToList();

        await database.UseTransactionAsync(async () =>
        {
            // 提及行搬到目标实体。冲突（两边都提到同一份资料）时只保留一条，
            // 提及次数与切片序号取"更早 + 更多"，避免合并后重要性反而下降。
            await MergeMentionsAsync(targetId, sourceId, cancellationToken).ConfigureAwait(false);

            await database.Updateable<KnowledgeEntitySchemaEntity>()
                .SetColumns(entity => new KnowledgeEntitySchemaEntity
                {
                    Aliases = string.Join(AliasSeparator, aliases),
                    UpdatedAt = DateTimeOffset.UtcNow
                })
                .Where(entity => entity.Id == targetId)
                .ExecuteCommandAsync(cancellationToken);

            await database.Updateable<KnowledgeEntitySchemaEntity>()
                .SetColumns(entity => new KnowledgeEntitySchemaEntity
                {
                    Status = EntityStatuses.Merged,
                    MergedIntoId = targetId,
                    UpdatedAt = DateTimeOffset.UtcNow
                })
                .Where(entity => entity.Id == sourceId)
                .ExecuteCommandAsync(cancellationToken);

            return true;
        });

        logger?.LogInformation("Merged entity {SourceId} into {TargetId}", sourceId, targetId);
        return new EntityMergeResult(true, null, await GetAsync(targetId, cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc/>
    public Task<bool> BlockAsync(Guid entityId, CancellationToken cancellationToken) =>
        SetStatusAsync(entityId, EntityStatuses.Blocked, cancellationToken);

    /// <inheritdoc/>
    public Task<bool> UnblockAsync(Guid entityId, CancellationToken cancellationToken) =>
        SetStatusAsync(entityId, EntityStatuses.Active, cancellationToken);

    /// <inheritdoc/>
    public async Task<EntityWriteResult> ReplaceDocumentMentionsAsync(
        Guid knowledgeBaseId,
        Guid documentId,
        IReadOnlyList<EntityHit> hits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hits);

        var created = 0;
        var linked = 0;

        await database.UseTransactionAsync(async () =>
        {
            // 先删后插：重新抽取必须得到同样的结果，而不是越抽越多。
            await database.Deleteable<KnowledgeEntityMentionSchemaEntity>()
                .Where(mention => mention.DocumentId == documentId)
                .ExecuteCommandAsync(cancellationToken);

            if (hits.Count == 0) return true;

            var existingCount = await database.Queryable<KnowledgeEntitySchemaEntity>()
                .Where(entity => entity.KnowledgeBaseId == knowledgeBaseId)
                .CountAsync(cancellationToken);
            var remainingSlots = Math.Max(0, EntityLimits.MaxEntitiesPerKnowledgeBase - existingCount);

            var now = DateTimeOffset.UtcNow;
            var mentions = new List<KnowledgeEntityMentionSchemaEntity>(hits.Count);

            foreach (var hit in hits)
            {
                var entityId = hit.EntityId;
                if (entityId is null)
                {
                    if (remainingSlots <= 0) continue; // 上限：宁可少一个概念，也不让表无限长
                    remainingSlots--;
                    created++;

                    var created_entity = new KnowledgeEntitySchemaEntity
                    {
                        Id = Guid.NewGuid(),
                        KnowledgeBaseId = knowledgeBaseId,
                        Name = hit.Name,
                        NormalizedName = hit.NormalizedName,
                        Kind = hit.Kind,
                        Status = EntityStatuses.Active,
                        Aliases = string.Join(AliasSeparator, hit.Aliases),
                        CreatedAt = now,
                        UpdatedAt = now,
                    };
                    entityId = created_entity.Id;
                    await database.Insertable(created_entity).ExecuteCommandAsync(cancellationToken);
                }
                else
                {
                    linked++;

                    // 别名随抽取结果累积：模型每次给的别名可能不同，合并比覆盖更有用。
                    if (hit.Aliases.Count > 0)
                        await AppendAliasesAsync(entityId.Value, hit.Aliases, cancellationToken).ConfigureAwait(false);
                }

                mentions.Add(new KnowledgeEntityMentionSchemaEntity
                {
                    EntityId = entityId.Value,
                    DocumentId = documentId,
                    ChunkIndex = Math.Max(0, hit.ChunkIndex),
                    MentionCount = Math.Max(1, hit.MentionCount),
                    Snippet = hit.Snippet,
                    CreatedAt = now,
                });
            }

            if (mentions.Count > 0)
                await database.Insertable(mentions).ExecuteCommandAsync(cancellationToken);

            return true;
        });

        return new EntityWriteResult(created, linked, 0, 0);
    }

    /// <inheritdoc/>
    public async Task<int> DeleteDocumentMentionsAsync(Guid documentId, CancellationToken cancellationToken) =>
        await database.Deleteable<KnowledgeEntityMentionSchemaEntity>()
            .Where(mention => mention.DocumentId == documentId)
            .ExecuteCommandAsync(cancellationToken);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<EntityExtractionTask>> ListExtractionTargetsAsync(
        Guid knowledgeBaseId,
        int limit,
        CancellationToken cancellationToken)
    {
        var state = await LoadExtractionStateAsync(knowledgeBaseId, cancellationToken).ConfigureAwait(false);

        var rows = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(document => document.KnowledgeBaseId == knowledgeBaseId
                && document.Status == "Ready"
                && document.ContentVersion > 0)
            .OrderBy(document => document.UpdatedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(document => new ExtractionTargetRow
            {
                DocumentId = document.Id,
                FileName = document.FileName,
                ContentVersion = document.ContentVersion
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(row => new EntityExtractionTask(
                row.DocumentId,
                row.FileName ?? string.Empty,
                row.ContentVersion,
                state.TryGetValue(row.DocumentId, out var version) ? version : 0))
            .ToList();
    }

    /// <inheritdoc/>
    public async Task MarkExtractedAsync(
        Guid documentId,
        int contentVersion,
        int entityCount,
        CancellationToken cancellationToken)
    {
        // 先删后插而不是 upsert：同一份资料只应有一行记录，删+插在事务里等价且不依赖主键推断。
        await database.UseTransactionAsync(async () =>
        {
            await database.Deleteable<KnowledgeEntityExtractionSchemaEntity>()
                .Where(row => row.DocumentId == documentId)
                .ExecuteCommandAsync(cancellationToken);

            await database.Insertable(new KnowledgeEntityExtractionSchemaEntity
            {
                DocumentId = documentId,
                ContentVersion = contentVersion,
                EntityCount = entityCount,
                ExtractedAt = DateTimeOffset.UtcNow,
            }).ExecuteCommandAsync(cancellationToken);

            return true;
        });
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<Guid, int>> LoadExtractionStateAsync(
        Guid knowledgeBaseId,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<KnowledgeEntityExtractionSchemaEntity>()
            .InnerJoin<KnowledgeDocumentSchemaEntity>((state, document) => state.DocumentId == document.Id)
            .Where((state, document) => document.KnowledgeBaseId == knowledgeBaseId)
            .Select((state, document) => new ExtractionStateRow
            {
                DocumentId = state.DocumentId,
                ContentVersion = state.ContentVersion
            })
            .ToListAsync(cancellationToken);

        var result = new Dictionary<Guid, int>(rows.Count);
        foreach (var row in rows) result[row.DocumentId] = row.ContentVersion;
        return result;
    }

    /// <summary>
    /// 把源实体的提及行搬到目标实体，并处理"两边都提到同一份资料"的冲突。
    /// </summary>
    /// <param name="targetId">目标实体。</param>
    /// <param name="sourceId">源实体。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task MergeMentionsAsync(Guid targetId, Guid sourceId, CancellationToken cancellationToken)
    {
        var sourceMentions = await database.Queryable<KnowledgeEntityMentionSchemaEntity>()
            .Where(mention => mention.EntityId == sourceId)
            .ToListAsync(cancellationToken);

        if (sourceMentions.Count == 0) return;

        var targetDocumentIds = await database.Queryable<KnowledgeEntityMentionSchemaEntity>()
            .Where(mention => mention.EntityId == targetId)
            .Select(mention => mention.DocumentId)
            .ToListAsync(cancellationToken);
        var targetSet = new HashSet<Guid>(targetDocumentIds);

        // 冲突行：目标已有该资料的记录，把次数加上去、切片序号取更早的那个。
        var conflicts = sourceMentions.Where(mention => targetSet.Contains(mention.DocumentId)).ToList();
        foreach (var conflict in conflicts)
        {
            await database.Ado.ExecuteCommandAsync(
                UpsertMentionSql,
                new SugarParameter("@entityId", targetId),
                new SugarParameter("@documentId", conflict.DocumentId),
                new SugarParameter("@chunkIndex", conflict.ChunkIndex),
                new SugarParameter("@mentionCount", conflict.MentionCount),
                new SugarParameter("@snippet", conflict.Snippet)).ConfigureAwait(false);
        }

        // 非冲突行直接改归属。
        var movedIds = sourceMentions.Where(mention => !targetSet.Contains(mention.DocumentId))
            .Select(mention => mention.DocumentId)
            .ToList();
        if (movedIds.Count > 0)
        {
            await database.Updateable<KnowledgeEntityMentionSchemaEntity>()
                .SetColumns(mention => new KnowledgeEntityMentionSchemaEntity { EntityId = targetId })
                .Where(mention => mention.EntityId == sourceId && movedIds.Contains(mention.DocumentId))
                .ExecuteCommandAsync(cancellationToken);
        }

        // 冲突行已经把次数加总到目标上了，源这边必须删掉——否则同一段提及会被统计两次
        // （目标算一次、被合并的"路标"再算一次），提及总数直接翻倍。
        // 这一句必须放在最后：上面已经把非冲突行改成归属目标，所以此时
        // "entity_id = sourceId" 剩下的正好就是那些冲突行。
        await database.Deleteable<KnowledgeEntityMentionSchemaEntity>()
            .Where(mention => mention.EntityId == sourceId)
            .ExecuteCommandAsync(cancellationToken);
    }

    /// <summary>
    /// 冲突提及的合并写法。用参数化 SQL 而不是 <c>Updateable.SetColumns</c>：
    /// 这里要同时改 <c>mention_count</c>（加总）与 <c>chunk_index</c>（取小），
    /// 表达式更新写不出"字段 = 字段 + 参数"，硬写容易踩到本项目的 Npgsql 类型映射坑。
    /// </summary>
    private const string UpsertMentionSql = """
        UPDATE kb_entity_mentions
        SET mention_count = mention_count + @mentionCount,
            chunk_index = LEAST(chunk_index, @chunkIndex),
            snippet = COALESCE(snippet, @snippet)
        WHERE entity_id = @entityId AND document_id = @documentId
        """;

    /// <summary>按实体聚合提及次数与资料数（整个知识库一次算完，按实体 ID 索引）。</summary>
    /// <param name="knowledgeBaseId">知识库 ID；只算这个库里的实体。</param>
    /// <returns>实体 ID → 计数。</returns>
    private async Task<Dictionary<Guid, CountRow>> LoadCountsAsync(Guid knowledgeBaseId)
    {
        var rows = await database.Ado.SqlQueryAsync<CountRow>(
            CountsSql,
            new SugarParameter("@kb", knowledgeBaseId)).ConfigureAwait(false);

        var result = new Dictionary<Guid, CountRow>(rows.Count);
        foreach (var row in rows) result[row.EntityId] = row;
        return result;
    }

    /// <summary>按实体聚合计数（同样按库关联，不用参数数组）。</summary>
    private const string CountsSql = """
        SELECT m.entity_id AS "EntityId", SUM(m.mention_count)::int AS "MentionCount", COUNT(*)::int AS "DocumentCount"
        FROM kb_entity_mentions AS m
        JOIN kb_entities AS e ON e.id = m.entity_id
        WHERE e.knowledge_base_id = @kb
        GROUP BY m.entity_id
        """;

    /// <summary>改名或加别名前的重名检查：正式名与别名都不能与其它实体冲突。</summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="normalizedName">候选归一化名字。</param>
    /// <param name="exceptEntityId">排除自己。</param>
    /// <returns>true 表示已被占用。</returns>
    private async Task<bool> IsNameTakenAsync(Guid knowledgeBaseId, string normalizedName, Guid exceptEntityId)
    {
        var rows = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.KnowledgeBaseId == knowledgeBaseId && entity.Id != exceptEntityId)
            .Select(entity => new NameRow { Name = entity.Name, NormalizedName = entity.NormalizedName, Aliases = entity.Aliases })
            .ToListAsync(CancellationToken.None);

        foreach (var row in rows)
        {
            if (string.Equals(row.NormalizedName, normalizedName, StringComparison.Ordinal)) return true;
            foreach (var alias in ReadAliases(row.Aliases))
            {
                if (string.Equals(EntityNames.Normalize(alias), normalizedName, StringComparison.Ordinal)) return true;
            }
        }

        return false;
    }

    /// <summary>累加别名（去重、忽略规范名本身、受上限约束）。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="aliases">候选别名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task AppendAliasesAsync(
        Guid entityId,
        IReadOnlyList<string> aliases,
        CancellationToken cancellationToken)
    {
        var row = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.Id == entityId)
            .FirstAsync(cancellationToken);
        if (row is null) return;

        var existing = ReadAliases(row.Aliases);
        var before = existing.Count;
        foreach (var alias in aliases)
        {
            var display = EntityNames.ToDisplayName(alias);
            if (display is null) continue;
            if (string.Equals(EntityNames.Normalize(display), row.NormalizedName, StringComparison.Ordinal)) continue;
            AddAlias(existing, display);
        }

        if (existing.Count > EntityLimits.MaxAliases) existing = existing.Take(EntityLimits.MaxAliases).ToList();
        if (existing.Count == before) return;

        await database.Updateable<KnowledgeEntitySchemaEntity>()
            .SetColumns(entity => new KnowledgeEntitySchemaEntity
            {
                Aliases = string.Join(AliasSeparator, existing),
                UpdatedAt = DateTimeOffset.UtcNow
            })
            .Where(entity => entity.Id == entityId)
            .ExecuteCommandAsync(cancellationToken);
    }

    /// <summary>改状态（屏蔽 / 取消屏蔽）。只允许在 active 与 blocked 之间切换。</summary>
    /// <param name="entityId">实体 ID。</param>
    /// <param name="status">目标状态。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>是否成功。</returns>
    private async Task<bool> SetStatusAsync(Guid entityId, string status, CancellationToken cancellationToken)
    {
        var row = await database.Queryable<KnowledgeEntitySchemaEntity>()
            .Where(entity => entity.Id == entityId)
            .FirstAsync(cancellationToken);
        if (row is null) return false;

        // 已合并的实体不能直接屏蔽/还原：它是一条"路标"，改了会让合并链断掉。
        if (row.Status == EntityStatuses.Merged) return false;

        await database.Updateable<KnowledgeEntitySchemaEntity>()
            .SetColumns(entity => new KnowledgeEntitySchemaEntity
            {
                Status = status,
                UpdatedAt = DateTimeOffset.UtcNow
            })
            .Where(entity => entity.Id == entityId)
            .ExecuteCommandAsync(cancellationToken);

        return true;
    }

    /// <summary>映射实体 → 领域对象。</summary>
    /// <param name="row">行。</param>
    /// <param name="counts">计数表。</param>
    /// <returns>领域对象。</returns>
    private static KnowledgeEntity ToDomain(KnowledgeEntitySchemaEntity row, Dictionary<Guid, CountRow> counts)
    {
        var count = counts.TryGetValue(row.Id, out var found) ? found : null;
        return new KnowledgeEntity(
            row.Id,
            row.KnowledgeBaseId,
            row.Name,
            row.NormalizedName,
            row.Kind,
            row.Status,
            row.MergedIntoId,
            count?.MentionCount ?? 0,
            count?.DocumentCount ?? 0,
            ReadAliases(row.Aliases),
            row.CreatedAt,
            row.UpdatedAt);
    }

    /// <summary>读别名列。</summary>
    /// <param name="text">换行分隔的别名。</param>
    /// <returns>别名列表。</returns>
    private static List<string> ReadAliases(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var result = new List<string>();
        foreach (var part in text.Split(AliasSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0) result.Add(trimmed);
        }

        return result;
    }

    /// <summary>加一个别名（大小写不敏感去重）。</summary>
    /// <param name="aliases">别名列表。</param>
    /// <param name="value">候选别名。</param>
    private static void AddAlias(List<string> aliases, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (aliases.Contains(value, StringComparer.OrdinalIgnoreCase)) return;
        aliases.Add(value);
    }

    /// <summary>实体统计行。</summary>
    private sealed class EntityStatsRow
    {
        /// <summary>实体 ID。</summary>
        public Guid Id { get; set; }

        /// <summary>显示名。</summary>
        public string? Name { get; set; }

        /// <summary>类型。</summary>
        public string? Kind { get; set; }

        /// <summary>提及次数。</summary>
        public int MentionCount { get; set; }

        /// <summary>资料数。</summary>
        public int DocumentCount { get; set; }
    }

    /// <summary>实体 → 资料 链接行。</summary>
    private sealed class EntityDocumentRow
    {
        /// <summary>实体 ID。</summary>
        public Guid EntityId { get; set; }

        /// <summary>资料 ID。</summary>
        public Guid DocumentId { get; set; }
    }

    /// <summary>共现行。</summary>
    private sealed class CooccurrenceRow
    {
        /// <summary>实体 A。</summary>
        public Guid Left { get; set; }

        /// <summary>实体 B。</summary>
        public Guid Right { get; set; }

        /// <summary>共享资料数。</summary>
        public int SharedDocuments { get; set; }
    }

    /// <summary>计数行。</summary>
    private sealed class CountRow
    {
        /// <summary>实体 ID。</summary>
        public Guid EntityId { get; set; }

        /// <summary>提及次数。</summary>
        public int MentionCount { get; set; }

        /// <summary>资料数。</summary>
        public int DocumentCount { get; set; }
    }

    /// <summary>重名检查用的轻量投影。</summary>
    private sealed class NameRow
    {
        /// <summary>显示名。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>归一化名字。</summary>
        public string NormalizedName { get; set; } = string.Empty;

        /// <summary>别名列。</summary>
        public string Aliases { get; set; } = string.Empty;
    }

    /// <summary>抽取目标行。</summary>
    private sealed class ExtractionTargetRow
    {
        /// <summary>资料 ID。</summary>
        public Guid DocumentId { get; set; }

        /// <summary>文件名。</summary>
        public string? FileName { get; set; }

        /// <summary>内容版本。</summary>
        public int ContentVersion { get; set; }
    }

    /// <summary>已抽取状态行。</summary>
    private sealed class ExtractionStateRow
    {
        /// <summary>资料 ID。</summary>
        public Guid DocumentId { get; set; }

        /// <summary>已抽取的内容版本。</summary>
        public int ContentVersion { get; set; }
    }
}
