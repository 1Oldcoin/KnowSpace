using MyFirstMafAgent.Api.Domain.Avatar;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 分身仓储的「记忆」分部：整理后的记忆条目、记忆向量与向量检索。
///
/// <para>
/// 拆分原因见 <see cref="SqlSugarAvatarRepository"/> 的类注释；这里只放记忆聚合根的读写。
/// 向量列写入与检索依赖 pgvector 的字面量语法，统一走 <see cref="PgVectorSql"/>，
/// 避免在多个分部里各写一份 SQL 片段。
/// </para>
/// </summary>
public sealed partial class SqlSugarAvatarRepository
{
    // ---- 整理后的记忆 ----

    public async Task AddMemoriesAsync(IReadOnlyList<AvatarMemory> memories, CancellationToken cancellationToken)
    {
        if (memories.Count == 0) return;
        await database.Insertable(memories.Select(ToEntity).ToList()).ExecuteCommandAsync(cancellationToken);
    }

    public async Task UpdateMemoryAsync(AvatarMemory memory, CancellationToken cancellationToken) =>
        await UpdateMemoriesAsync([memory], cancellationToken);

    public async Task UpdateMemoriesAsync(IReadOnlyList<AvatarMemory> memories, CancellationToken cancellationToken)
    {
        foreach (var memory in memories)
        {
            var entity = ToEntity(memory);

            // 必须用实体驱动的 UpdateColumns：SetColumns 会把「求值为 null 的可空列」
            // （valid_from/valid_to/supersedes_id/last_confirmed_at/last_used_at）推断成
            // AnsiString 参数，PostgreSQL 报 42804，整条记忆更新失败。
            // UpdateColumns 按实体属性类型绑定，空值仍然是 timestamptz / uuid。
            await database.Updateable(entity)
                .UpdateColumns(item => new
                {
                    item.FragmentId,
                    item.Kind,
                    item.Title,
                    item.Summary,
                    item.Content,
                    item.OccurredAt,
                    item.People,
                    item.Tags,
                    item.Emotion,
                    item.Importance,
                    item.Source,
                    item.VectorState,
                    item.MemoryType,
                    item.Stability,
                    item.Confidence,
                    item.LifecycleStatus,
                    item.ValidFrom,
                    item.ValidTo,
                    item.SupersedesId,
                    item.StructuredData,
                    item.PrivacyLevel,
                    item.LastConfirmedAt,
                    item.LastUsedAt,
                    item.EvidenceCount,
                    item.UpdatedAt
                })
                .ExecuteCommandAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<AvatarMemory>> ListMemoriesForRetrievalAsync(
        int limit,
        bool includeHistorical,
        CancellationToken cancellationToken)
    {
        var query = database.Queryable<AvatarMemorySchemaEntity>();
        if (!includeHistorical)
        {
            query = query.Where(entity =>
                entity.LifecycleStatus == AvatarMemoryLifecycle.Active
                || entity.LifecycleStatus == AvatarMemoryLifecycle.Candidate
                || entity.LifecycleStatus == AvatarMemoryLifecycle.PendingConfirmation);
        }

        var rows = await query
            .OrderBy(entity => entity.OccurredAt, OrderByType.Desc)
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 2_000))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task TouchMemoriesUsedAsync(IReadOnlyList<Guid> memoryIds, CancellationToken cancellationToken)
    {
        if (memoryIds.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        for (var offset = 0; offset < memoryIds.Count; offset += 500)
        {
            var batch = memoryIds.Skip(offset).Take(500).ToList();
            await database.Updateable<AvatarMemorySchemaEntity>()
                .SetColumns(entity => new AvatarMemorySchemaEntity { LastUsedAt = now, UpdatedAt = now })
                .Where(entity => batch.Contains(entity.Id))
                .ExecuteCommandAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<AvatarMemory>> ListMemoriesAsync(int limit, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarMemorySchemaEntity>()
            .OrderBy(entity => entity.OccurredAt, OrderByType.Desc)
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 2_000))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task<IReadOnlyList<AvatarMemory>> GetMemoriesAsync(
        IReadOnlyList<Guid> memoryIds,
        CancellationToken cancellationToken)
    {
        if (memoryIds.Count == 0) return [];
        var rows = await database.Queryable<AvatarMemorySchemaEntity>()
            .Where(entity => memoryIds.Contains(entity.Id))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task<AvatarMemory?> GetMemoryAsync(Guid memoryId, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarMemorySchemaEntity>()
            .Where(entity => entity.Id == memoryId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDomain(rows[0]);
    }

    public async Task<bool> DeleteMemoryAsync(Guid memoryId, CancellationToken cancellationToken)
    {
        await database.Deleteable<AvatarMemoryVectorSchemaEntity>()
            .Where(entity => entity.MemoryId == memoryId)
            .ExecuteCommandAsync(cancellationToken);
        return await database.Deleteable<AvatarMemorySchemaEntity>()
            .Where(entity => entity.Id == memoryId)
            .ExecuteCommandAsync(cancellationToken) > 0;
    }

    public Task<int> CountMemoriesAsync(CancellationToken cancellationToken) =>
        database.Queryable<AvatarMemorySchemaEntity>().CountAsync(cancellationToken);

    public Task<int> CountPendingMemoryVectorsAsync(CancellationToken cancellationToken) =>
        database.Queryable<AvatarMemorySchemaEntity>()
            .Where(entity => entity.VectorState != "ready")
            .CountAsync(cancellationToken);

    public async Task<IReadOnlyList<AvatarMemory>> ListMemoriesPendingVectorAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarMemorySchemaEntity>()
            .Where(entity => entity.VectorState != "ready")
            .OrderBy(entity => entity.CreatedAt, OrderByType.Asc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task MarkMemoryVectorStateAsync(Guid memoryId, string state, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await database.Updateable<AvatarMemorySchemaEntity>()
            .SetColumns(entity => new AvatarMemorySchemaEntity
            {
                VectorState = state,
                UpdatedAt = now
            })
            .Where(entity => entity.Id == memoryId)
            .ExecuteCommandAsync(cancellationToken);
    }

    public async Task UpsertMemoryVectorsAsync(
        IReadOnlyList<AvatarMemoryVector> vectors,
        CancellationToken cancellationToken)
    {
        if (vectors.Count == 0) return;

        await DatabaseTransaction.UseTransactionAsync(database, async () =>
        {
            var ids = vectors.Select(vector => vector.MemoryId).ToList();
            for (var offset = 0; offset < ids.Count; offset += 500)
            {
                var batch = ids.Skip(offset).Take(500).ToList();
                await database.Deleteable<AvatarMemoryVectorSchemaEntity>()
                    .Where(entity => batch.Contains(entity.MemoryId))
                    .ExecuteCommandAsync(cancellationToken);
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var vector in vectors)
            {
                await database.Insertable(new AvatarMemoryVectorSchemaEntity
                {
                    MemoryId = vector.MemoryId,
                    EmbeddingSpecId = vector.EmbeddingSpecId,
                    EmbeddingFingerprint = vector.SpecFingerprint,
                    Dimensions = vector.Dimensions,
                    Embedding = PgVectorSql.ToVectorLiteral(vector.Embedding),
                    UpdatedAt = now
                }).ExecuteCommandAsync(cancellationToken);
            }

            return true;
        });
    }

    public async Task<IReadOnlyList<AvatarMemoryVectorMatch>> SearchMemoryVectorsAsync(
        float[] embedding,
        string embeddingFingerprint,
        int limit,
        CancellationToken cancellationToken)
    {
        var sql = PgVectorSql.BuildAvatarMemorySearchSql(PgVectorSql.ToVectorLiteral(embedding));
        var rows = await database.Ado.SqlQueryAsync<AvatarMemoryVectorRow>(sql, new
        {
            fingerprint = embeddingFingerprint,
            limit = Math.Clamp(limit, 1, 100)
        }, cancellationToken);
        return rows
            .Select(row => new AvatarMemoryVectorMatch(row.MemoryId, row.Similarity))
            .ToList();
    }
}
