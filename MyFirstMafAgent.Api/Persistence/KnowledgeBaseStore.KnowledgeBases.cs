using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Infrastructure.Persistence;
using SqlSugar;

namespace MyFirstMafAgent.Api.Persistence;

/// <summary>
/// 知识库本体的增删查。
///
/// <para>
/// 删除是最复杂的一条：<see cref="DeleteKnowledgeBaseAsync"/> 必须按「子表 → 父表」顺序清理
/// 十几张表，并把统计数字带回给调用方（用于提示用户删掉了多少资料/笔记/会话）。
/// </para>
/// </summary>
public sealed partial class KnowledgeBaseStore
{
    public async Task<IReadOnlyList<KnowledgeBaseInfo>> ListKnowledgeBasesAsync(CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<KnowledgeBaseSchemaEntity>()
            .OrderBy(entity => entity.CreatedAt, OrderByType.Asc)
            .OrderBy(entity => entity.Name, OrderByType.Asc)
            .ToListAsync(cancellationToken);
        return rows.Select(ToKnowledgeBase).ToList();
    }

    public async Task<KnowledgeBaseInfo?> GetKnowledgeBaseAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await database.Queryable<KnowledgeBaseSchemaEntity>()
            .Where(entity => entity.Id == id)
            .FirstAsync(cancellationToken);
        return row is null ? null : ToKnowledgeBase(row);
    }

    public async Task<KnowledgeBaseInfo?> CreateKnowledgeBaseAsync(string name, CancellationToken cancellationToken)
    {
        var exists = await database.Queryable<KnowledgeBaseSchemaEntity>()
            .AnyAsync(entity => entity.Name.ToLower() == name.ToLower(), cancellationToken);
        if (exists) return null;

        var now = DateTimeOffset.UtcNow;
        var knowledgeBase = new KnowledgeBaseSchemaEntity { Id = Guid.NewGuid(), Name = name, CreatedAt = now };
        await database.Insertable(knowledgeBase).ExecuteCommandAsync(cancellationToken);
        return ToKnowledgeBase(knowledgeBase);
    }

    /// <summary>
    /// 删除知识库及其全部从属数据：资料、切片、分块版本、摘要、索引、向量、笔记、专题、
    /// 问答会话与消息、上传会话、Outbox 事件、插件映射。
    ///
    /// <para>
    /// 顺序固定为「子表 → 父表」。运行时的表结构由 SqlSugar CodeFirst 建立、不带外键，
    /// 但早期按 <c>database/schema.sql</c> 手工建过的库是有外键的，而且
    /// <c>kb_documents.knowledge_base_id</c> 那一条没有 <c>ON DELETE CASCADE</c>——
    /// 先删父行会直接抛 23503。按子表优先的顺序删，两种库都能过。
    /// </para>
    ///
    /// <para>
    /// 只负责数据库，磁盘文件由调用方在事务提交后再删：文件系统不在事务里，
    /// 反过来做会留下「资料还在库里、文件已经没了」的坏状态。
    /// </para>
    /// </summary>
    public Task<KnowledgeBaseDeletionReport?> DeleteKnowledgeBaseAsync(
        Guid knowledgeBaseId,
        CancellationToken cancellationToken) =>
        DatabaseTransaction.UseTransactionAsync<KnowledgeBaseDeletionReport?>(database, async () =>
        {
            var knowledgeBase = await database.Queryable<KnowledgeBaseSchemaEntity>()
                .Where(entity => entity.Id == knowledgeBaseId)
                .FirstAsync(cancellationToken);
            if (knowledgeBase is null) return null;

            // 先把要删的主键收集齐：删完父表就查不出子表该删哪些了。
            var documentIds = await database.Queryable<KnowledgeDocumentSchemaEntity>()
                .Where(document => document.KnowledgeBaseId == knowledgeBaseId)
                .Select(document => document.Id)
                .ToListAsync(cancellationToken);
            var indexIds = await database.Queryable<KnowledgeIndexSchemaEntity>()
                .Where(index => index.KnowledgeBaseId == knowledgeBaseId)
                .Select(index => index.Id)
                .ToListAsync(cancellationToken);
            var sessionIds = await database.Queryable<KnowledgeChatSessionSchemaEntity>()
                .Where(session => session.KnowledgeBaseId == knowledgeBaseId)
                .Select(session => session.Id)
                .ToListAsync(cancellationToken);

            var chunkCount = documentIds.Count == 0
                ? 0
                : await database.Queryable<KnowledgeChunkSchemaEntity>()
                    .Where(chunk => documentIds.Contains(chunk.DocumentId))
                    .CountAsync(cancellationToken);
            var noteCount = await database.Queryable<NoteSchemaEntity>()
                .Where(note => note.KnowledgeBaseId == knowledgeBaseId)
                .CountAsync(cancellationToken);
            var topicCount = await database.Queryable<TopicSchemaEntity>()
                .Where(topic => topic.KnowledgeBaseId == knowledgeBaseId)
                .CountAsync(cancellationToken);

            // ── 向量：既按索引删，也按资料删 ──
            // 正常情况下两者等价；但历史数据里可能存在「索引已换、向量行还挂在旧 index_id」的情况，
            // 只按其中一种删会留下孤儿行。
            if (indexIds.Count > 0)
            {
                await database.Deleteable<IndexVectorSchemaEntity>()
                    .Where(vector => indexIds.Contains(vector.IndexId))
                    .ExecuteCommandAsync(cancellationToken);
            }

            if (documentIds.Count > 0)
            {
                await database.Deleteable<IndexVectorSchemaEntity>()
                    .Where(vector => documentIds.Contains(vector.DocumentId))
                    .ExecuteCommandAsync(cancellationToken);
                await database.Deleteable<KnowledgeChunkSchemaEntity>()
                    .Where(chunk => documentIds.Contains(chunk.DocumentId))
                    .ExecuteCommandAsync(cancellationToken);
                await database.Deleteable<DocumentVersionSchemaEntity>()
                    .Where(version => documentIds.Contains(version.DocumentId))
                    .ExecuteCommandAsync(cancellationToken);
                await database.Deleteable<DocumentSummarySchemaEntity>()
                    .Where(summary => documentIds.Contains(summary.DocumentId))
                    .ExecuteCommandAsync(cancellationToken);
            }

            // ── 问答会话：消息先删，否则历史库的级联外键会把会话删除挡下来 ──
            if (sessionIds.Count > 0)
            {
                await database.Deleteable<KnowledgeChatMessageSchemaEntity>()
                    .Where(message => sessionIds.Contains(message.SessionId))
                    .ExecuteCommandAsync(cancellationToken);
            }

            await database.Deleteable<KnowledgeChatSessionSchemaEntity>()
                .Where(session => session.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);

            // ── 索引生命周期 ──
            await database.Deleteable<KnowledgeIndexSchemaEntity>()
                .Where(index => index.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<ActiveIndexSchemaEntity>()
                .Where(active => active.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<ModelBindingSchemaEntity>()
                .Where(binding => binding.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);

            // ── 未消费的 Outbox 事件：知识库都没了，再让索引 Worker 去处理只会刷错误日志 ──
            await database.Deleteable<OutboxEventSchemaEntity>()
                .Where(outbox => outbox.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);

            // ── 上传会话（含未完成的断点续传） ──
            await database.Deleteable<KnowledgeUploadSessionSchemaEntity>()
                .Where(session => session.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);

            // ── 笔记 / 专题 / 插件映射 ──
            await database.Deleteable<NoteSchemaEntity>()
                .Where(note => note.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<TopicSchemaEntity>()
                .Where(topic => topic.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<PluginPlatformItemSchemaEntity>()
                .Where(item => item.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);

            // ── 资料本体与知识库本体 ──
            await database.Deleteable<KnowledgeDocumentSchemaEntity>()
                .Where(document => document.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<KnowledgeBaseSchemaEntity>()
                .Where(entity => entity.Id == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);

            // ── 概念实体（N5）：提及 → 抽取状态 → 实体 ──
            // 必须在资料删完之后做：提及表按 document_id 关联，资料还在的时候删会让图谱
            // 短暂出现"实体指向已删除资料"的悬空边。
            if (documentIds.Count > 0)
            {
                await database.Deleteable<KnowledgeEntityMentionSchemaEntity>()
                    .Where(mention => documentIds.Contains(mention.DocumentId))
                    .ExecuteCommandAsync(cancellationToken);
                await database.Deleteable<KnowledgeEntityExtractionSchemaEntity>()
                    .Where(state => documentIds.Contains(state.DocumentId))
                    .ExecuteCommandAsync(cancellationToken);
            }

            // 实体按知识库删：已合并的"路标"行也一起删，否则下次抽到同名概念会跟随一条指向
            // 不存在实体的合并链。
            await database.Deleteable<KnowledgeEntityMentionSchemaEntity>()
                .Where(mention => SqlFunc.Subqueryable<KnowledgeEntitySchemaEntity>()
                    .Where(entity => entity.Id == mention.EntityId && entity.KnowledgeBaseId == knowledgeBaseId)
                    .Any())
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<KnowledgeEntitySchemaEntity>()
                .Where(entity => entity.KnowledgeBaseId == knowledgeBaseId)
                .ExecuteCommandAsync(cancellationToken);

            return new KnowledgeBaseDeletionReport(
                knowledgeBaseId,
                knowledgeBase.Name,
                documentIds.Count,
                chunkCount,
                noteCount,
                topicCount,
                sessionIds.Count);
        });

    private static KnowledgeBaseInfo ToKnowledgeBase(KnowledgeBaseSchemaEntity entity) =>
        new(entity.Id, entity.Name, entity.CreatedAt, entity.Id == DefaultKnowledgeBaseId);
}
