using MyFirstMafAgent.Api.Domain.Avatar;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 分身仓储的「摄取」分部：记忆证据与版本、投喂任务的排队/认领/推进、洞察版本、回答反馈、实体。
///
/// <para>
/// 这一组的共同点是**状态机推进**：投喂任务用显式 SQL 做 CAS 式认领，
/// 时间列一律 <c>CAST(... AS timestamptz)</c>（原因见
/// <see cref="BuildIngestionUpdateParameters"/> 的注释）。SQL 常量集中在本分部，
/// 便于和 <c>docs/</c> 里的任务流程说明对照。
/// </para>
/// </summary>
public sealed partial class SqlSugarAvatarRepository
{
    // ---- 证据 / 版本 ----

    public async Task AddMemoryEvidenceAsync(
        IReadOnlyList<AvatarMemoryEvidence> evidence,
        CancellationToken cancellationToken)
    {
        if (evidence.Count == 0) return;

        await database.Insertable(evidence.Select(item => new AvatarMemoryEvidenceSchemaEntity
        {
            Id = item.Id,
            MemoryId = item.MemoryId,
            FragmentId = item.FragmentId,
            EvidenceText = item.EvidenceText,
            StartOffset = item.StartOffset,
            EndOffset = item.EndOffset,
            PageNo = item.PageNo,
            MessageId = item.MessageId,
            SourceHash = item.SourceHash,
            OccurredAt = item.OccurredAt,
            RecordedAt = item.RecordedAt
        }).ToList()).ExecuteCommandAsync(cancellationToken);

        var memoryIds = evidence.Select(item => item.MemoryId).Distinct().ToList();
        var currentRows = await database.Queryable<AvatarMemorySchemaEntity>()
            .Where(entity => memoryIds.Contains(entity.Id))
            .Select(entity => new AvatarMemorySchemaEntity
            {
                Id = entity.Id,
                EvidenceCount = entity.EvidenceCount
            })
            .ToListAsync(cancellationToken);
        var currentCounts = currentRows.ToDictionary(row => row.Id, row => row.EvidenceCount);

        var now = DateTimeOffset.UtcNow;
        foreach (var memoryId in memoryIds)
        {
            var increment = evidence.Count(item => item.MemoryId == memoryId);
            await database.Updateable<AvatarMemorySchemaEntity>()
                .SetColumns(entity => new AvatarMemorySchemaEntity
                {
                    EvidenceCount = currentCounts.GetValueOrDefault(memoryId) + increment,
                    UpdatedAt = now
                })
                .Where(entity => entity.Id == memoryId)
                .ExecuteCommandAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<AvatarMemoryEvidence>> ListMemoryEvidenceAsync(
        Guid memoryId,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarMemoryEvidenceSchemaEntity>()
            .Where(entity => entity.MemoryId == memoryId)
            .OrderBy(entity => entity.RecordedAt, OrderByType.Asc)
            .ToListAsync(cancellationToken);

        return rows.Select(row => AvatarMemoryEvidence.Restore(
            row.Id,
            row.MemoryId,
            row.FragmentId,
            row.EvidenceText,
            row.StartOffset,
            row.EndOffset,
            row.PageNo,
            row.MessageId,
            row.SourceHash,
            row.OccurredAt,
            row.RecordedAt)).ToList();
    }

    public async Task AddMemoryVersionsAsync(
        IReadOnlyList<AvatarMemoryVersion> versions,
        CancellationToken cancellationToken)
    {
        if (versions.Count == 0) return;

        await database.Insertable(versions.Select(version => new AvatarMemoryVersionSchemaEntity
        {
            Id = version.Id,
            MemoryId = version.MemoryId,
            Version = version.Version,
            SnapshotJson = version.SnapshotJson,
            ChangeType = version.ChangeType,
            SupersedesId = version.SupersedesId,
            Reason = version.Reason,
            CreatedAt = version.CreatedAt
        }).ToList()).ExecuteCommandAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AvatarMemoryVersion>> ListMemoryVersionsAsync(
        Guid memoryId,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarMemoryVersionSchemaEntity>()
            .Where(entity => entity.MemoryId == memoryId)
            .OrderBy(entity => entity.Version, OrderByType.Asc)
            .ToListAsync(cancellationToken);

        return rows.Select(row => AvatarMemoryVersion.Restore(
            row.Id,
            row.MemoryId,
            row.Version,
            row.SnapshotJson,
            row.ChangeType,
            row.SupersedesId,
            row.Reason,
            row.CreatedAt)).ToList();
    }

    public Task<int> CountMemoryVersionsAsync(Guid memoryId, CancellationToken cancellationToken) =>
        database.Queryable<AvatarMemoryVersionSchemaEntity>()
            .Where(entity => entity.MemoryId == memoryId)
            .CountAsync(cancellationToken);

    // ---- 投喂任务 ----

    public async Task AddIngestionAsync(AvatarIngestion ingestion, CancellationToken cancellationToken) =>
        await database.Insertable(ToEntity(ingestion)).ExecuteCommandAsync(cancellationToken);

    public async Task<AvatarIngestion?> GetIngestionAsync(Guid ingestionId, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarIngestionSchemaEntity>()
            .Where(entity => entity.Id == ingestionId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDomain(rows[0]);
    }

    public async Task<IReadOnlyList<AvatarIngestion>> ListIngestionsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarIngestionSchemaEntity>()
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public Task<int> RequeueStaleIngestionsAsync(
        TimeSpan staleAfter,
        CancellationToken cancellationToken)
    {
        var threshold = DateTimeOffset.UtcNow - staleAfter;
        return database.Ado.ExecuteCommandAsync(
            RequeueStaleIngestionsSql,
            new SugarParameter[]
            {
                new("@status", AvatarIngestion.Running),
                new("@queued", AvatarIngestion.Queued),
                new("@stage", AvatarIngestion.StageReceived),
                new("@now", DateTimeOffset.UtcNow),
                new("@threshold", threshold)
            },
            cancellationToken);
    }

    public async Task<AvatarIngestion?> ClaimNextIngestionAsync(CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarIngestionSchemaEntity>()
            .Where(entity => entity.Status == AvatarIngestion.Queued)
            .OrderBy(entity => entity.CreatedAt, OrderByType.Asc)
            .Take(1)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return null;

        var now = DateTimeOffset.UtcNow;
        var affected = await database.Ado.ExecuteCommandAsync(
            ClaimIngestionSql,
            new SugarParameter[]
            {
                new("@id", rows[0].Id),
                new("@queued", AvatarIngestion.Queued),
                new("@running", AvatarIngestion.Running),
                new("@stage", AvatarIngestion.StageExtracting),
                new("@now", now)
            },
            cancellationToken);
        if (affected == 0) return null;

        rows[0].Status = AvatarIngestion.Running;
        rows[0].Stage = AvatarIngestion.StageExtracting;
        rows[0].StartedAt ??= now;
        rows[0].UpdatedAt = now;
        rows[0].Error = null;
        return ToDomain(rows[0]);
    }

    public Task UpdateIngestionAsync(AvatarIngestion ingestion, CancellationToken cancellationToken) =>
        database.Ado.ExecuteCommandAsync(
            UpdateIngestionSql,
            BuildIngestionUpdateParameters(ingestion),
            cancellationToken);

    /// <summary>
    /// 投喂任务的状态推进必须走显式 SQL，不能用 <c>Updateable.SetColumns</c>：
    /// SqlSugar 把「求值为 null 的 DateTimeOffset?」声明成 <c>DbType.AnsiString</c> 参数，
    /// PostgreSQL 不做 text → timestamptz 的隐式赋值，直接报
    /// <c>42804: column "completed_at" is of type timestamp with time zone but expression is of type text</c>。
    /// 这条语句是投喂流程的第一次状态回写，一旦失败任务就永远停在 running/extracting，
    /// 原文永远不进记忆、不建向量。时间列因此统一加 CAST，参数类型不再影响写入。
    /// </summary>
    internal static SugarParameter[] BuildIngestionUpdateParameters(AvatarIngestion ingestion) =>
    [
        new("@id", ingestion.Id),
        new("@sourceRef", (object?)ingestion.SourceRef ?? DBNull.Value),
        new("@status", ingestion.Status),
        new("@stage", ingestion.Stage),
        new("@error", (object?)ingestion.Error ?? DBNull.Value),
        new("@memoryCount", ingestion.MemoryCount),
        new("@insightCount", ingestion.InsightCount),
        new("@statsJson", ingestion.StatsJson),
        new("@updatedAt", ingestion.UpdatedAt),
        new("@startedAt", ingestion.StartedAt.HasValue ? (object)ingestion.StartedAt.Value : DBNull.Value),
        new("@completedAt", ingestion.CompletedAt.HasValue ? (object)ingestion.CompletedAt.Value : DBNull.Value)
    ];

    internal const string UpdateIngestionSql = """
        UPDATE avatar_ingestions SET
            source_ref = @sourceRef,
            status = @status,
            stage = @stage,
            error = @error,
            memory_count = @memoryCount,
            insight_count = @insightCount,
            stats_json = @statsJson,
            updated_at = CAST(@updatedAt AS timestamptz),
            started_at = CAST(@startedAt AS timestamptz),
            completed_at = CAST(@completedAt AS timestamptz)
        WHERE id = @id
        """;

    private const string RequeueStaleIngestionsSql = """
        UPDATE avatar_ingestions SET
            status = @queued,
            stage = @stage,
            error = NULL,
            started_at = NULL,
            updated_at = CAST(@now AS timestamptz)
        WHERE status = @status
            AND (started_at IS NULL OR started_at < CAST(@threshold AS timestamptz))
        """;

    private const string ClaimIngestionSql = """
        UPDATE avatar_ingestions SET
            status = @running,
            stage = @stage,
            started_at = CAST(@now AS timestamptz),
            updated_at = CAST(@now AS timestamptz),
            error = NULL
        WHERE id = @id AND status = @queued
        """;

    public async Task<AvatarIngestion?> FindIngestionByKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return null;

        var rows = await database.Queryable<AvatarIngestionSchemaEntity>()
            .Where(entity => entity.IdempotencyKey == idempotencyKey)
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDomain(rows[0]);
    }

    // ---- 人格洞察版本 ----

    public async Task AddInsightVersionAsync(
        AvatarInsightVersion version,
        CancellationToken cancellationToken) =>
        await database.Insertable(new AvatarInsightVersionSchemaEntity
        {
            Id = version.Id,
            InsightId = version.InsightId,
            Dimension = version.Dimension,
            Title = version.Title,
            Content = version.Content,
            Confidence = version.Confidence,
            Status = version.Status,
            Scope = version.Scope,
            EvidenceIds = Serialize(version.EvidenceIds),
            SupersedesId = version.SupersedesId,
            CreatedAt = version.CreatedAt,
            UpdatedAt = version.UpdatedAt
        }).ExecuteCommandAsync(cancellationToken);

    public async Task<AvatarInsightVersion?> GetInsightVersionAsync(
        Guid versionId,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarInsightVersionSchemaEntity>()
            .Where(entity => entity.Id == versionId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDomain(rows[0]);
    }

    public async Task<IReadOnlyList<AvatarInsightVersion>> ListInsightVersionsAsync(
        string? status,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = database.Queryable<AvatarInsightVersionSchemaEntity>();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = status.Trim().ToLowerInvariant();
            query = query.Where(entity => entity.Status == normalized);
        }

        var rows = await query
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task UpdateInsightVersionAsync(
        AvatarInsightVersion version,
        CancellationToken cancellationToken) =>
        await database.Updateable<AvatarInsightVersionSchemaEntity>()
            .SetColumns(entity => new AvatarInsightVersionSchemaEntity
            {
                InsightId = version.InsightId,
                Status = version.Status,
                Content = version.Content,
                Confidence = version.Confidence,
                UpdatedAt = version.UpdatedAt
            })
            .Where(entity => entity.Id == version.Id)
            .ExecuteCommandAsync(cancellationToken);

    // ---- 回答反馈 ----

    public async Task AddFeedbackAsync(AvatarFeedback feedback, CancellationToken cancellationToken) =>
        await database.Insertable(new AvatarFeedbackSchemaEntity
        {
            Id = feedback.Id,
            ChatMessageId = feedback.ChatMessageId,
            MemoryIds = Serialize(feedback.MemoryIds),
            FeedbackType = feedback.FeedbackType,
            ReasonCode = feedback.ReasonCode,
            Comment = feedback.Comment,
            CorrectedText = feedback.CorrectedText,
            IngestionId = feedback.IngestionId,
            CreatedAt = feedback.CreatedAt
        }).ExecuteCommandAsync(cancellationToken);

    public async Task<IReadOnlyList<AvatarFeedback>> ListFeedbackAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarFeedbackSchemaEntity>()
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 1_000))
            .ToListAsync(cancellationToken);

        return rows.Select(row => AvatarFeedback.Restore(
            row.Id,
            row.ChatMessageId,
            Deserialize<Guid>(row.MemoryIds),
            row.FeedbackType,
            row.ReasonCode,
            row.Comment,
            row.CorrectedText,
            row.IngestionId,
            row.CreatedAt)).ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, (int Like, int Unlike)>> GetMemoryFeedbackStatsAsync(
        IReadOnlyList<Guid> memoryIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, (int Like, int Unlike)>();
        if (memoryIds.Count == 0) return result;

        var wanted = memoryIds.ToHashSet();
        var rows = await database.Queryable<AvatarFeedbackSchemaEntity>()
            .Where(entity => entity.FeedbackType == AvatarFeedback.Like
                || entity.FeedbackType == AvatarFeedback.Unlike)
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(2_000)
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
        {
            foreach (var memoryId in Deserialize<Guid>(row.MemoryIds))
            {
                if (!wanted.Contains(memoryId)) continue;
                var current = result.GetValueOrDefault(memoryId);
                result[memoryId] = row.FeedbackType == AvatarFeedback.Like
                    ? (current.Like + 1, current.Unlike)
                    : (current.Like, current.Unlike + 1);
            }
        }

        return result;
    }

    // ---- 实体 ----

    public async Task<IReadOnlyList<AvatarEntity>> ListEntitiesAsync(CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarEntitySchemaEntity>()
            .OrderBy(entity => entity.UpdatedAt, OrderByType.Desc)
            .Take(1_000)
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task UpsertEntitiesAsync(
        IReadOnlyList<AvatarEntity> entities,
        CancellationToken cancellationToken)
    {
        foreach (var entity in entities)
        {
            var existing = await database.Queryable<AvatarEntitySchemaEntity>()
                .Where(item => item.EntityType == entity.EntityType && item.Name == entity.Name)
                .Take(1)
                .ToListAsync(cancellationToken);

            if (existing.Count == 0)
            {
                await database.Insertable(ToEntity(entity)).ExecuteCommandAsync(cancellationToken);
                continue;
            }

            await database.Updateable<AvatarEntitySchemaEntity>()
                .SetColumns(item => new AvatarEntitySchemaEntity
                {
                    Aliases = Serialize(entity.Aliases),
                    MetadataJson = entity.MetadataJson,
                    UpdatedAt = entity.UpdatedAt
                })
                .Where(item => item.Id == existing[0].Id)
                .ExecuteCommandAsync(cancellationToken);
        }
    }

    public async Task AddMemoryEntityLinksAsync(
        IReadOnlyList<AvatarMemoryEntityLink> links,
        CancellationToken cancellationToken)
    {
        if (links.Count == 0) return;

        var memoryIds = links.Select(link => link.MemoryId).Distinct().ToList();
        await database.Deleteable<AvatarMemoryEntitySchemaEntity>()
            .Where(entity => memoryIds.Contains(entity.MemoryId))
            .ExecuteCommandAsync(cancellationToken);

        var rows = links
            .GroupBy(link => (link.MemoryId, link.EntityId))
            .Select(group => new AvatarMemoryEntitySchemaEntity
            {
                Id = Guid.NewGuid(),
                MemoryId = group.Key.MemoryId,
                EntityId = group.Key.EntityId,
                Role = group.First().Role
            })
            .ToList();
        await database.Insertable(rows).ExecuteCommandAsync(cancellationToken);
    }
}
