using System.Text.Json;
using MyFirstMafAgent.Api.Domain.Avatar;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 分身模块的 SqlSugar 仓储实现。
///
/// <para>
/// 这个聚合的读写面很宽（碎片、记忆、证据、投喂、洞察、对话、画像、关系、推演、实体、评测），
/// 单个文件曾接近 1800 行。按聚合拆成多个 <c>partial</c> 分部：
/// <list type="bullet">
///   <item>本文件：建表补列 + 碎片；</item>
///   <item><c>.Memories.cs</c>：记忆条目与记忆向量检索；</item>
///   <item><c>.Ingestion.cs</c>：证据/版本、投喂任务、洞察版本与反馈、实体；</item>
///   <item><c>.Evaluation.cs</c>：评测用例/运行/结果与全部实体映射。</item>
/// </list>
/// 分部之间共享同一份 <see cref="database"/> 与 <see cref="JsonOptions"/>，
/// 因此这里不再使用主构造函数：主构造参数在其它分部里不可见。
/// </para>
/// </summary>
public sealed partial class SqlSugarAvatarRepository : IAvatarRepository
{
    /// <summary>共享的 SqlSugar 客户端；由组合根以单例注入，生命周期与进程一致。</summary>
    private readonly SqlSugarScope database;

    /// <summary>反序列化数据库里 JSON 文本列的选项；与前端约定的 camelCase 保持一致。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>创建仓储。</summary>
    /// <param name="database">共享的 SqlSugar 客户端。</param>
    public SqlSugarAvatarRepository(SqlSugarScope database) => this.database = database;

    /// <param name="ensureSchema">
    /// false = 结构已由 <see cref="Hosting.SchemaStamp"/> 证明是最新的，跳过全部建表检查。
    /// 这里 20 张表的 catalog 往返实测约 1.4 秒，是启动耗时第二大户。
    /// </param>
    public async Task InitializeAsync(CancellationToken cancellationToken, bool ensureSchema = true)
    {
        if (ensureSchema)
            await EnsureSchemaAsync(cancellationToken);
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        database.CodeFirst.InitTables<AvatarProfileSchemaEntity>();
        database.CodeFirst.InitTables<AvatarFragmentSchemaEntity>();
        database.CodeFirst.InitTables<AvatarInsightSchemaEntity>();
        database.CodeFirst.InitTables<AvatarChatSessionSchemaEntity>();
        database.CodeFirst.InitTables<AvatarChatMessageSchemaEntity>();
        database.CodeFirst.InitTables<AvatarExperienceSchemaEntity>();
        database.CodeFirst.InitTables<AvatarBehaviorSchemaEntity>();
        database.CodeFirst.InitTables<AvatarRelationshipSchemaEntity>();
        database.CodeFirst.InitTables<AvatarSimulationSchemaEntity>();
        database.CodeFirst.InitTables<AvatarMemorySchemaEntity>();
        database.CodeFirst.InitTables<AvatarFeedEntrySchemaEntity>();

        // v2：证据链、版本、投喂任务、反馈、实体与评测。
        database.CodeFirst.InitTables<AvatarIngestionSchemaEntity>();
        database.CodeFirst.InitTables<AvatarMemoryEvidenceSchemaEntity>();
        database.CodeFirst.InitTables<AvatarMemoryVersionSchemaEntity>();
        database.CodeFirst.InitTables<AvatarInsightVersionSchemaEntity>();
        database.CodeFirst.InitTables<AvatarFeedbackSchemaEntity>();
        database.CodeFirst.InitTables<AvatarEntitySchemaEntity>();
        database.CodeFirst.InitTables<AvatarMemoryEntitySchemaEntity>();
        database.CodeFirst.InitTables<AvatarEvalCaseSchemaEntity>();
        database.CodeFirst.InitTables<AvatarEvalRunSchemaEntity>();
        database.CodeFirst.InitTables<AvatarEvalResultSchemaEntity>();

        EnsureMemoryColumns();
        EnsureFragmentColumns();

        // 记忆向量表依赖 pgvector 扩展；扩展已在知识库初始化时创建，这里做幂等兜底。
        await PgVectorSql.EnsureExtensionAsync(database, cancellationToken);
        database.CodeFirst.InitTables<AvatarMemoryVectorSchemaEntity>();
    }

    /// <summary>
    /// CodeFirst 对既有表的加列行为依赖版本，这里对 v2 新列做幂等兜底，
    /// 保证老库升级后不会因缺列直接失败。
    /// </summary>
    private void EnsureMemoryColumns()
    {
        if (!database.DbMaintenance.IsAnyTable("avatar_memories", false)) return;

        EnsureColumn("avatar_memories", "memory_type", "text", false, "'fact'");
        EnsureColumn("avatar_memories", "stability", "text", false, "'situational'");
        EnsureColumn("avatar_memories", "confidence", "integer", false, "60");
        EnsureColumn("avatar_memories", "lifecycle_status", "text", false, "'active'");
        EnsureColumn("avatar_memories", "valid_from", "timestamptz", true, null);
        EnsureColumn("avatar_memories", "valid_to", "timestamptz", true, null);
        EnsureColumn("avatar_memories", "supersedes_id", "uuid", true, null);
        EnsureColumn("avatar_memories", "structured_data", "text", false, "'{}'");
        EnsureColumn("avatar_memories", "privacy_level", "text", false, "'normal'");
        EnsureColumn("avatar_memories", "last_confirmed_at", "timestamptz", true, null);
        EnsureColumn("avatar_memories", "last_used_at", "timestamptz", true, null);
        EnsureColumn("avatar_memories", "evidence_count", "integer", false, "0");
    }

    private void EnsureFragmentColumns()
    {
        if (!database.DbMaintenance.IsAnyTable("avatar_fragments", false)) return;

        EnsureColumn("avatar_fragments", "source_hash", "text", true, null);
        EnsureColumn("avatar_fragments", "segment_index", "integer", false, "0");
        EnsureColumn("avatar_fragments", "extractor_version", "text", false, "''");
        EnsureColumn("avatar_fragments", "ingestion_id", "uuid", true, null);
    }

    private void EnsureColumn(string table, string column, string dataType, bool nullable, string? defaultValue)
    {
        if (database.DbMaintenance.IsAnyColumn(table, column, false)) return;
        database.DbMaintenance.AddColumn(table, new DbColumnInfo
        {
            DbColumnName = column,
            DataType = dataType,
            IsNullable = nullable,
            DefaultValue = defaultValue
        });
    }

    // ---- 碎片素材 ----

    public async Task<IReadOnlyList<AvatarFragment>> ListFragmentsAsync(int limit, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarFragmentSchemaEntity>()
            .OrderBy(entity => entity.OccurredAt, OrderByType.Desc)
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 1_000))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public Task<int> CountFragmentsAsync(CancellationToken cancellationToken) =>
        database.Queryable<AvatarFragmentSchemaEntity>().CountAsync(cancellationToken);

    public Task<int> CountUndigestedFragmentsAsync(CancellationToken cancellationToken) =>
        database.Queryable<AvatarFragmentSchemaEntity>()
            .Where(entity => !entity.IsDigested)
            .CountAsync(cancellationToken);

    public async Task AddFragmentsAsync(IReadOnlyList<AvatarFragment> fragments, CancellationToken cancellationToken)
    {
        if (fragments.Count == 0) return;
        await database.Insertable(fragments.Select(ToEntity).ToList()).ExecuteCommandAsync(cancellationToken);
    }

    public async Task AddFragmentsAsync(
        IReadOnlyList<AvatarFragment> fragments,
        string? sourceHash,
        int startSegmentIndex,
        string extractorVersion,
        Guid? ingestionId,
        CancellationToken cancellationToken)
    {
        if (fragments.Count == 0) return;

        var rows = new List<AvatarFragmentSchemaEntity>(fragments.Count);
        for (var index = 0; index < fragments.Count; index++)
        {
            var entity = ToEntity(fragments[index]);
            entity.SourceHash = sourceHash;
            entity.SegmentIndex = startSegmentIndex + index;
            entity.ExtractorVersion = extractorVersion ?? string.Empty;
            entity.IngestionId = ingestionId;
            rows.Add(entity);
        }

        await database.Insertable(rows).ExecuteCommandAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AvatarFragment>> GetFragmentsAsync(
        IReadOnlyList<Guid> fragmentIds,
        CancellationToken cancellationToken)
    {
        if (fragmentIds.Count == 0) return [];

        var rows = new List<AvatarFragmentSchemaEntity>();
        for (var offset = 0; offset < fragmentIds.Count; offset += 500)
        {
            var batch = fragmentIds.Skip(offset).Take(500).ToList();
            rows.AddRange(await database.Queryable<AvatarFragmentSchemaEntity>()
                .Where(entity => batch.Contains(entity.Id))
                .ToListAsync(cancellationToken));
        }

        var byId = rows.ToDictionary(row => row.Id);
        return fragmentIds
            .Where(id => byId.ContainsKey(id))
            .Select(id => ToDomain(byId[id]))
            .ToList();
    }

    public async Task<bool> FragmentExistsAsync(
        string sourceHash,
        int segmentIndex,
        string extractorVersion,
        CancellationToken cancellationToken) =>
        await database.Queryable<AvatarFragmentSchemaEntity>()
            .Where(entity => entity.SourceHash == sourceHash
                && entity.SegmentIndex == segmentIndex
                && entity.ExtractorVersion == extractorVersion)
            .AnyAsync(cancellationToken);

    public async Task<bool> DeleteFragmentAsync(Guid fragmentId, CancellationToken cancellationToken) =>
        await database.Deleteable<AvatarFragmentSchemaEntity>()
            .Where(entity => entity.Id == fragmentId)
            .ExecuteCommandAsync(cancellationToken) > 0;

    public async Task<IReadOnlyList<AvatarFragment>> ListUndigestedFragmentsAsync(int limit, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarFragmentSchemaEntity>()
            .Where(entity => !entity.IsDigested)
            .OrderBy(entity => entity.OccurredAt, OrderByType.Asc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task MarkFragmentsDigestedAsync(IReadOnlyList<Guid> fragmentIds, CancellationToken cancellationToken)
    {
        if (fragmentIds.Count == 0) return;
        await database.Updateable<AvatarFragmentSchemaEntity>()
            .SetColumns(entity => new AvatarFragmentSchemaEntity { IsDigested = true })
            .Where(entity => fragmentIds.Contains(entity.Id))
            .ExecuteCommandAsync(cancellationToken);
    }

    // ---- 投喂对话 ----

    public async Task AddFeedEntryAsync(AvatarFeedEntry entry, CancellationToken cancellationToken) =>
        await database.Insertable(new AvatarFeedEntrySchemaEntity
        {
            Role = entry.Role,
            Content = entry.Content,
            Payload = entry.Payload,
            CreatedAt = entry.CreatedAt
        }).ExecuteCommandAsync(cancellationToken);

    public async Task<IReadOnlyList<AvatarFeedEntry>> ListFeedEntriesAsync(int limit, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarFeedEntrySchemaEntity>()
            .OrderBy(entity => entity.Id, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);

        return rows
            .OrderBy(entity => entity.Id)
            .Select(entity => new AvatarFeedEntry(entity.Id, entity.Role, entity.Content, entity.Payload, entity.CreatedAt))
            .ToList();
    }

    public async Task ClearFeedAsync(CancellationToken cancellationToken) =>
        await database.Deleteable<AvatarFeedEntrySchemaEntity>()
            .Where(entity => entity.Id > 0)
            .ExecuteCommandAsync(cancellationToken);

    // ---- 人格洞察 ----

    public async Task<IReadOnlyList<AvatarInsight>> ListInsightsAsync(CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarInsightSchemaEntity>()
            .OrderBy(entity => entity.Dimension, OrderByType.Asc)
            .OrderBy(entity => entity.Confidence, OrderByType.Desc)
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task SaveInsightsAsync(IReadOnlyList<AvatarInsight> insights, CancellationToken cancellationToken)
    {
        if (insights.Count == 0) return;

        foreach (var insight in insights)
        {
            var entity = ToEntity(insight);
            var existing = await database.Queryable<AvatarInsightSchemaEntity>()
                .Where(item => item.Dimension == entity.Dimension && item.Title == entity.Title)
                .Take(1)
                .ToListAsync(cancellationToken);

            if (existing.Count == 0)
            {
                await database.Insertable(entity).ExecuteCommandAsync(cancellationToken);
                continue;
            }

            await database.Updateable<AvatarInsightSchemaEntity>()
                .SetColumns(item => new AvatarInsightSchemaEntity
                {
                    Content = entity.Content,
                    Confidence = entity.Confidence,
                    EvidenceCount = entity.EvidenceCount,
                    Evidence = entity.Evidence,
                    UpdatedAt = entity.UpdatedAt
                })
                .Where(item => item.Id == existing[0].Id)
                .ExecuteCommandAsync(cancellationToken);
        }
    }

    public async Task ClearInsightsAsync(CancellationToken cancellationToken) =>
        await database.Deleteable<AvatarInsightSchemaEntity>()
            .Where(entity => entity.Id != Guid.Empty)
            .ExecuteCommandAsync(cancellationToken);

    // ---- 分身对话 ----

    public async Task<IReadOnlyList<AvatarChatSession>> ListChatSessionsAsync(CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarChatSessionSchemaEntity>()
            .OrderBy(entity => entity.UpdatedAt, OrderByType.Desc)
            .Take(100)
            .ToListAsync(cancellationToken);
        return rows.Select(entity => AvatarChatSession.Restore(entity.Id, entity.Title, entity.CreatedAt, entity.UpdatedAt)).ToList();
    }

    public async Task<AvatarChatSession?> GetChatSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarChatSessionSchemaEntity>()
            .Where(entity => entity.Id == sessionId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0
            ? null
            : AvatarChatSession.Restore(rows[0].Id, rows[0].Title, rows[0].CreatedAt, rows[0].UpdatedAt);
    }

    public async Task AddChatSessionAsync(AvatarChatSession session, CancellationToken cancellationToken) =>
        await database.Insertable(new AvatarChatSessionSchemaEntity
        {
            Id = session.Id,
            Title = session.Title,
            CreatedAt = session.CreatedAt,
            UpdatedAt = session.UpdatedAt
        }).ExecuteCommandAsync(cancellationToken);

    public async Task TouchChatSessionAsync(Guid sessionId, string? title, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(title))
        {
            await database.Updateable<AvatarChatSessionSchemaEntity>()
                .SetColumns(entity => new AvatarChatSessionSchemaEntity { UpdatedAt = now })
                .Where(entity => entity.Id == sessionId)
                .ExecuteCommandAsync(cancellationToken);
            return;
        }

        var normalized = title.Trim();
        if (normalized.Length > AvatarChatSession.MaxTitleLength)
            normalized = normalized[..AvatarChatSession.MaxTitleLength];

        await database.Updateable<AvatarChatSessionSchemaEntity>()
            .SetColumns(entity => new AvatarChatSessionSchemaEntity { Title = normalized, UpdatedAt = now })
            .Where(entity => entity.Id == sessionId && entity.Title == "新的对话")
            .ExecuteCommandAsync(cancellationToken);

        await database.Updateable<AvatarChatSessionSchemaEntity>()
            .SetColumns(entity => new AvatarChatSessionSchemaEntity { UpdatedAt = now })
            .Where(entity => entity.Id == sessionId)
            .ExecuteCommandAsync(cancellationToken);
    }

    public async Task AddChatMessageAsync(AvatarChatMessage message, CancellationToken cancellationToken) =>
        await database.Insertable(new AvatarChatMessageSchemaEntity
        {
            SessionId = message.SessionId,
            Role = message.Role,
            Content = message.Content,
            Citations = Serialize(message.Citations),
            CreatedAt = message.CreatedAt
        }).ExecuteCommandAsync(cancellationToken);

    public async Task<long> AddChatMessageReturningIdAsync(
        AvatarChatMessage message,
        CancellationToken cancellationToken) =>
        await database.Insertable(new AvatarChatMessageSchemaEntity
        {
            SessionId = message.SessionId,
            Role = message.Role,
            Content = message.Content,
            Citations = Serialize(message.Citations),
            CreatedAt = message.CreatedAt
        }).ExecuteReturnBigIdentityAsync();

    public async Task<AvatarChatMessage?> GetChatMessageAsync(long messageId, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarChatMessageSchemaEntity>()
            .Where(entity => entity.Id == messageId)
            .Take(1)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return null;

        var row = rows[0];
        return new AvatarChatMessage(
            row.Id,
            row.SessionId,
            row.Role,
            row.Content,
            Deserialize<AvatarChatCitation>(row.Citations),
            row.CreatedAt);
    }

    public async Task<IReadOnlyList<AvatarChatMessage>> ListChatMessagesAsync(
        Guid sessionId,
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarChatMessageSchemaEntity>()
            .Where(entity => entity.SessionId == sessionId)
            .OrderBy(entity => entity.Id, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);

        return rows
            .OrderBy(entity => entity.Id)
            .Select(entity => new AvatarChatMessage(
                entity.Id,
                entity.SessionId,
                entity.Role,
                entity.Content,
                Deserialize<AvatarChatCitation>(entity.Citations),
                entity.CreatedAt))
            .ToList();
    }

    public async Task<bool> DeleteChatSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await database.Deleteable<AvatarChatMessageSchemaEntity>()
            .Where(entity => entity.SessionId == sessionId)
            .ExecuteCommandAsync(cancellationToken);
        return await database.Deleteable<AvatarChatSessionSchemaEntity>()
            .Where(entity => entity.Id == sessionId)
            .ExecuteCommandAsync(cancellationToken) > 0;
    }

    public async Task<AvatarProfile?> GetProfileAsync(CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarProfileSchemaEntity>()
            .Where(entity => entity.Id == AvatarProfile.SingletonId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDomain(rows[0]);
    }

    public async Task SaveProfileAsync(AvatarProfile profile, CancellationToken cancellationToken)
    {
        var entity = ToEntity(profile);
        var existing = await database.Queryable<AvatarProfileSchemaEntity>()
            .Where(item => item.Id == profile.Id)
            .Take(1)
            .ToListAsync(cancellationToken);

        if (existing.Count == 0)
        {
            await database.Insertable(entity).ExecuteCommandAsync(cancellationToken);
            return;
        }

        await database.Updateable<AvatarProfileSchemaEntity>()
            .SetColumns(item => new AvatarProfileSchemaEntity
            {
                DisplayName = entity.DisplayName,
                Headline = entity.Headline,
                Personality = entity.Personality,
                Values = entity.Values,
                Strengths = entity.Strengths,
                Weaknesses = entity.Weaknesses,
                Skills = entity.Skills,
                Resources = entity.Resources,
                Constraints = entity.Constraints,
                LongTermGoals = entity.LongTermGoals,
                RiskPreference = entity.RiskPreference,
                UpdatedAt = entity.UpdatedAt
            })
            .Where(item => item.Id == profile.Id)
            .ExecuteCommandAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AvatarExperience>> ListExperiencesAsync(int limit, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarExperienceSchemaEntity>()
            .OrderBy(entity => entity.OccurredAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task AddExperienceAsync(AvatarExperience experience, CancellationToken cancellationToken) =>
        await database.Insertable(ToEntity(experience)).ExecuteCommandAsync(cancellationToken);

    public async Task<bool> DeleteExperienceAsync(Guid experienceId, CancellationToken cancellationToken) =>
        await database.Deleteable<AvatarExperienceSchemaEntity>()
            .Where(entity => entity.Id == experienceId)
            .ExecuteCommandAsync(cancellationToken) > 0;

    public async Task<IReadOnlyList<AvatarBehavior>> ListBehaviorsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarBehaviorSchemaEntity>()
            .Where(entity => entity.OccurredOn >= from && entity.OccurredOn <= to)
            .OrderBy(entity => entity.OccurredOn, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 2_000))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task AddBehaviorsAsync(IReadOnlyList<AvatarBehavior> behaviors, CancellationToken cancellationToken)
    {
        if (behaviors.Count == 0) return;
        await database.Insertable(behaviors.Select(ToEntity).ToList()).ExecuteCommandAsync(cancellationToken);
    }

    public async Task<bool> DeleteBehaviorAsync(Guid behaviorId, CancellationToken cancellationToken) =>
        await database.Deleteable<AvatarBehaviorSchemaEntity>()
            .Where(entity => entity.Id == behaviorId)
            .ExecuteCommandAsync(cancellationToken) > 0;

    public async Task<IReadOnlyList<AvatarRelationship>> ListRelationshipsAsync(CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarRelationshipSchemaEntity>()
            .OrderBy(entity => entity.Influence, OrderByType.Desc)
            .OrderBy(entity => entity.Closeness, OrderByType.Desc)
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task AddRelationshipAsync(AvatarRelationship relationship, CancellationToken cancellationToken) =>
        await database.Insertable(ToEntity(relationship)).ExecuteCommandAsync(cancellationToken);

    public async Task<bool> UpdateRelationshipAsync(AvatarRelationship relationship, CancellationToken cancellationToken) =>
        await database.Updateable<AvatarRelationshipSchemaEntity>()
            .SetColumns(item => new AvatarRelationshipSchemaEntity
            {
                Name = relationship.Name,
                Role = relationship.Role,
                Closeness = relationship.Closeness,
                Influence = relationship.Influence,
                Notes = relationship.Notes,
                UpdatedAt = relationship.UpdatedAt
            })
            .Where(item => item.Id == relationship.Id)
            .ExecuteCommandAsync(cancellationToken) > 0;

    public async Task<bool> DeleteRelationshipAsync(Guid relationshipId, CancellationToken cancellationToken) =>
        await database.Deleteable<AvatarRelationshipSchemaEntity>()
            .Where(entity => entity.Id == relationshipId)
            .ExecuteCommandAsync(cancellationToken) > 0;

    public async Task<IReadOnlyList<AvatarSimulation>> ListSimulationsAsync(int limit, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarSimulationSchemaEntity>()
            .OrderBy(entity => entity.CreatedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task<AvatarSimulation?> GetSimulationAsync(Guid simulationId, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarSimulationSchemaEntity>()
            .Where(entity => entity.Id == simulationId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDomain(rows[0]);
    }

    public async Task AddSimulationAsync(AvatarSimulation simulation, CancellationToken cancellationToken) =>
        await database.Insertable(ToEntity(simulation)).ExecuteCommandAsync(cancellationToken);

    public async Task UpdateSimulationAsync(AvatarSimulation simulation, CancellationToken cancellationToken)
    {
        // completed_at 可空：SetColumns 会把 null 推断成 AnsiString → 42804，故走实体驱动的 UpdateColumns。
        var entity = new AvatarSimulationSchemaEntity
        {
            Id = simulation.Id,
            Status = simulation.Status,
            SuccessProbability = simulation.SuccessProbability,
            Confidence = simulation.Confidence,
            Summary = simulation.Summary,
            Report = simulation.Report,
            KeyFactors = Serialize(simulation.KeyFactors),
            Milestones = Serialize(simulation.Milestones),
            Risks = Serialize(simulation.Risks),
            NextActions = Serialize(simulation.NextActions),
            Model = simulation.Model,
            ErrorMessage = simulation.ErrorMessage,
            CompletedAt = simulation.CompletedAt
        };

        await database.Updateable(entity)
            .UpdateColumns(item => new
            {
                item.Status,
                item.SuccessProbability,
                item.Confidence,
                item.Summary,
                item.Report,
                item.KeyFactors,
                item.Milestones,
                item.Risks,
                item.NextActions,
                item.Model,
                item.ErrorMessage,
                item.CompletedAt
            })
            .ExecuteCommandAsync(cancellationToken);
    }

    public async Task<bool> DeleteSimulationAsync(Guid simulationId, CancellationToken cancellationToken) =>
        await database.Deleteable<AvatarSimulationSchemaEntity>()
            .Where(entity => entity.Id == simulationId)
            .ExecuteCommandAsync(cancellationToken) > 0;

    // ---- 评测 ----

    public async Task AddEvalCaseAsync(AvatarEvalCase evalCase, CancellationToken cancellationToken) =>
        await database.Insertable(new AvatarEvalCaseSchemaEntity
        {
            Id = evalCase.Id,
            Category = evalCase.Category,
            Question = evalCase.Question,
            ExpectedAnswer = evalCase.ExpectedAnswer,
            MustMemoryIds = Serialize(evalCase.MustMemoryIds),
            ForbiddenMemoryIds = Serialize(evalCase.ForbiddenMemoryIds),
            Rubric = Serialize(evalCase.Rubric),
            Split = evalCase.Split,
            Active = evalCase.Active,
            CreatedAt = evalCase.CreatedAt,
            UpdatedAt = evalCase.UpdatedAt
        }).ExecuteCommandAsync(cancellationToken);

    public async Task<AvatarEvalCase?> GetEvalCaseAsync(Guid caseId, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarEvalCaseSchemaEntity>()
            .Where(entity => entity.Id == caseId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDomain(rows[0]);
    }

    public async Task<IReadOnlyList<AvatarEvalCase>> ListEvalCasesAsync(
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        var query = database.Queryable<AvatarEvalCaseSchemaEntity>();
        if (!includeInactive) query = query.Where(entity => entity.Active);

        var rows = await query
            .OrderBy(entity => entity.Category, OrderByType.Asc)
            .OrderBy(entity => entity.CreatedAt, OrderByType.Asc)
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task<bool> DeleteEvalCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
        await database.Deleteable<AvatarEvalCaseSchemaEntity>()
            .Where(entity => entity.Id == caseId)
            .ExecuteCommandAsync(cancellationToken) > 0;

    public async Task AddEvalRunAsync(AvatarEvalRun run, CancellationToken cancellationToken) =>
        await database.Insertable(new AvatarEvalRunSchemaEntity
        {
            Id = run.Id,
            Status = run.Status,
            Total = run.Total,
            Passed = run.Passed,
            FactErrorCount = run.FactErrorCount,
            CitationAccuracy = run.CitationAccuracy,
            StyleScore = run.StyleScore,
            Summary = run.Summary,
            StartedAt = run.StartedAt,
            CompletedAt = run.CompletedAt
        }).ExecuteCommandAsync(cancellationToken);

    public async Task UpdateEvalRunAsync(AvatarEvalRun run, CancellationToken cancellationToken)
    {
        // completed_at 可空：同 UpdateMemoriesAsync，用实体驱动绑定避免 null 被推断成 AnsiString。
        var entity = new AvatarEvalRunSchemaEntity
        {
            Id = run.Id,
            Status = run.Status,
            Total = run.Total,
            Passed = run.Passed,
            FactErrorCount = run.FactErrorCount,
            CitationAccuracy = run.CitationAccuracy,
            StyleScore = run.StyleScore,
            Summary = run.Summary,
            CompletedAt = run.CompletedAt
        };

        await database.Updateable(entity)
            .UpdateColumns(item => new
            {
                item.Status,
                item.Total,
                item.Passed,
                item.FactErrorCount,
                item.CitationAccuracy,
                item.StyleScore,
                item.Summary,
                item.CompletedAt
            })
            .ExecuteCommandAsync(cancellationToken);
    }

    public async Task<AvatarEvalRun?> GetEvalRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarEvalRunSchemaEntity>()
            .Where(entity => entity.Id == runId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : ToDomain(rows[0]);
    }

    public async Task<IReadOnlyList<AvatarEvalRun>> ListEvalRunsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarEvalRunSchemaEntity>()
            .OrderBy(entity => entity.StartedAt, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToList();
    }

    public async Task AddEvalResultsAsync(
        IReadOnlyList<AvatarEvalResult> results,
        CancellationToken cancellationToken)
    {
        if (results.Count == 0) return;
        await database.Insertable(results.Select(result => new AvatarEvalResultSchemaEntity
        {
            Id = result.Id,
            RunId = result.RunId,
            CaseId = result.CaseId,
            Question = result.Question,
            Answer = result.Answer,
            CitationIds = Serialize(result.CitationIds),
            Passed = result.Passed,
            Score = result.Score,
            Detail = result.Detail,
            CreatedAt = result.CreatedAt
        }).ToList()).ExecuteCommandAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AvatarEvalResult>> ListEvalResultsAsync(
        Guid runId,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<AvatarEvalResultSchemaEntity>()
            .Where(entity => entity.RunId == runId)
            .OrderBy(entity => entity.CreatedAt, OrderByType.Asc)
            .ToListAsync(cancellationToken);

        return rows.Select(row => AvatarEvalResult.Restore(
            row.Id,
            row.RunId,
            row.CaseId,
            row.Question,
            row.Answer,
            Deserialize<Guid>(row.CitationIds),
            row.Passed,
            row.Score,
            row.Detail,
            row.CreatedAt)).ToList();
    }

}

/// <summary>pgvector 检索投影行。列名在 SQL 中显式引用，避免 Npgsql 读取 vector 类型。</summary>
public sealed class AvatarMemoryVectorRow
{
    public AvatarMemoryVectorRow()
    {
    }

    public Guid MemoryId { get; set; }

    public double Similarity { get; set; }
}
