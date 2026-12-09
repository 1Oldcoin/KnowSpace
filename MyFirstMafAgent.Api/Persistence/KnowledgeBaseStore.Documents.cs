using System.Security.Cryptography;
using System.Text;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Infrastructure.Persistence;
using SqlSugar;

namespace MyFirstMafAgent.Api.Persistence;

/// <summary>
/// 资料生命周期：状态机（Queued → Processing → Ready/Failed）、抢占、失败释放、分块发布与列表查询。
///
/// <para>
/// 所有状态迁移都用「带旧状态条件的 UPDATE」实现 CAS：并发 Worker 抢同一篇资料时，
/// 只有一个能拿到 <c>affected &gt; 0</c>，另一个安静返回 null。这条约定不能改成
/// 先查后改，否则两个人会同时开始解析同一篇。
/// </para>
/// </summary>
public sealed partial class KnowledgeBaseStore
{
    public async Task<bool> RetryDocumentAsync(Guid id, CancellationToken cancellationToken)
    {
        var updated = await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                Status = QueuedStatus,
                Progress = 0,
                ProcessingStage = QueuedStage,
                Error = null,
                Summary = null,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Id == id && (document.Status == FailedStatus || document.Status == ReadyStatus))
            .ExecuteCommandAsync(cancellationToken);
        return updated > 0;
    }

    public async Task<string?> GetDocumentStoragePathAsync(Guid id, CancellationToken cancellationToken)
    {
        var paths = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(document => document.Id == id)
            .Select(document => document.StoragePath)
            .Take(1)
            .ToListAsync(cancellationToken);
        return paths.Count == 0 ? null : paths[0];
    }

    /// <summary>读取资料所属知识库；不存在返回 null。用于"按知识库范围授权"的判定。</summary>
    public async Task<Guid?> GetDocumentKnowledgeBaseIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(document => document.Id == id)
            .Select(document => document.KnowledgeBaseId)
            .Take(1)
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// 替换资料的源文件并重新排队解析。
    ///
    /// <para>
    /// 只接受 Ready/Failed 状态的资料：正在 Queued/Processing 时替换源文件，
    /// 会让 Worker 手上的旧路径失效（文件已被删除），导致处理失败。
    /// 返回 false 表示"稍后再试"，由调用方保留旧哈希，下次同步重新判定。
    /// </para>
    /// </summary>
    public async Task<bool> ReplaceDocumentSourceAsync(
        Guid id,
        string storagePath,
        string fileName,
        string contentType,
        long sizeBytes,
        CancellationToken cancellationToken)
    {
        var updated = await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                StoragePath = storagePath,
                FileName = fileName,
                ContentType = contentType,
                SizeBytes = sizeBytes,
                Status = QueuedStatus,
                Progress = 0,
                ProcessingStage = QueuedStage,
                Error = null,
                // 旧摘要已过期；Worker 重新解析后会重新生成。
                Summary = null,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Id == id
                && document.Status != QueuedStatus
                && document.Status != ProcessingStatus)
            .ExecuteCommandAsync(cancellationToken);

        return updated > 0;
    }

    /// <summary>删除资料及其从属数据；返回原文件路径供调用方在事务提交后删磁盘文件。</summary>
    /// <param name="id">资料 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task<string?> DeleteDocumentAsync(Guid id, CancellationToken cancellationToken) =>
        DatabaseTransaction.UseTransactionAsync(database, async () =>
        {
            var document = await database.Queryable<KnowledgeDocumentSchemaEntity>()
                .Where(item => item.Id == id)
                .FirstAsync(cancellationToken);
            if (document is null) return null;

            // 删除事件与资料删除在同一事务内写入，索引 Worker 可据此清理向量。
            var idempotencyKey = $"document:{id}:deleted";
            var eventExists = await database.Queryable<OutboxEventSchemaEntity>()
                .AnyAsync(item => item.IdempotencyKey == idempotencyKey, cancellationToken);
            if (!eventExists)
            {
                await database.Insertable(new OutboxEventSchemaEntity
                {
                    EventType = "DocumentDeleted",
                    KnowledgeBaseId = document.KnowledgeBaseId,
                    DocumentId = document.Id,
                    DocumentVersion = document.ContentVersion,
                    IdempotencyKey = idempotencyKey,
                    OccurredAt = DateTimeOffset.UtcNow
                }).ExecuteCommandAsync(cancellationToken);
            }

            // 上传会话对文档的外键没有级联删除，需要先解除引用，否则删除文档会违反外键约束。
            await database.Updateable<KnowledgeUploadSessionSchemaEntity>()
                .SetColumns(session => new KnowledgeUploadSessionSchemaEntity { DocumentId = null })
                .Where(session => session.DocumentId == id)
                .ExecuteCommandAsync(cancellationToken);

            await database.Deleteable<KnowledgeChunkSchemaEntity>()
                .Where(chunk => chunk.DocumentId == id)
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<DocumentVersionSchemaEntity>()
                .Where(version => version.DocumentId == id)
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<DocumentSummarySchemaEntity>()
                .Where(summary => summary.DocumentId == id)
                .ExecuteCommandAsync(cancellationToken);

            // 概念实体（N5）：资料没了，它的提及与"已抽取"记录也必须一起走，
            // 否则实体上的"出现在 N 份资料里"会永远虚高。
            await database.Deleteable<KnowledgeEntityMentionSchemaEntity>()
                .Where(mention => mention.DocumentId == id)
                .ExecuteCommandAsync(cancellationToken);
            await database.Deleteable<KnowledgeEntityExtractionSchemaEntity>()
                .Where(state => state.DocumentId == id)
                .ExecuteCommandAsync(cancellationToken);

            var deleted = await database.Deleteable<KnowledgeDocumentSchemaEntity>()
                .Where(item => item.Id == id)
                .ExecuteCommandAsync(cancellationToken);

            // deleted == 0 时什么都没删，空事务提交与原来的回滚等价。
            return deleted == 0 ? null : document.StoragePath;
        });

    /// <summary>把上次进程异常退出时停在 <c>Processing</c> 的资料放回队列。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task RecoverProcessingDocumentsAsync(CancellationToken cancellationToken)
    {
        await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                Status = QueuedStatus,
                Progress = 0,
                ProcessingStage = WaitingStage,
                Error = null,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Status == ProcessingStatus)
            .ExecuteCommandAsync(cancellationToken);
    }

    public async Task<QueuedDocument?> TryClaimQueuedDocumentAsync(CancellationToken cancellationToken)
    {
        var candidate = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(document => document.Status == QueuedStatus)
            .OrderBy(document => document.CreatedAt, OrderByType.Asc)
            .FirstAsync(cancellationToken);
        if (candidate is null) return null;

        // 条件更新保证只有一个处理者能抢到该文档；抢不到时下一个轮询周期会重试。
        var claimed = await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                Status = ProcessingStatus,
                Progress = 1,
                ProcessingStage = StartingStage,
                Error = null,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Id == candidate.Id && document.Status == QueuedStatus)
            .ExecuteCommandAsync(cancellationToken);
        if (claimed == 0) return null;

        return new QueuedDocument(candidate.Id, candidate.KnowledgeBaseId, candidate.FileName, candidate.Extension,
            candidate.ContentType, candidate.SizeBytes, candidate.StoragePath);
    }

    /// <summary>
    /// 按 ID 抢占指定资料（<c>Queued → Processing</c>）。
    ///
    /// <para>
    /// 与 <see cref="TryClaimQueuedDocumentAsync"/> 的区别是"指定目标"而不是"随便一篇"：
    /// 任务系统是按资料 ID 派活的，抢占失败必须明确返回 null，让任务可以判定为
    /// 「已在别处处理」而不是「随便捡了另一篇」。
    /// </para>
    /// </summary>
    public async Task<QueuedDocument?> TryClaimDocumentAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var candidate = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(document => document.Id == documentId && document.Status == QueuedStatus)
            .FirstAsync(cancellationToken);
        if (candidate is null) return null;

        var claimed = await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                Status = ProcessingStatus,
                Progress = 1,
                ProcessingStage = StartingStage,
                Error = null,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Id == documentId && document.Status == QueuedStatus)
            .ExecuteCommandAsync(cancellationToken);
        if (claimed == 0) return null;

        return new QueuedDocument(candidate.Id, candidate.KnowledgeBaseId, candidate.FileName, candidate.Extension,
            candidate.ContentType, candidate.SizeBytes, candidate.StoragePath);
    }

    /// <summary>
    /// 把资料放回排队状态，供失败重试使用。
    /// 不清空内容版本：重新解析成功后会发布新版本，旧版本按 Superseded 清理。
    /// </summary>
    public async Task ResetDocumentToQueuedAsync(Guid documentId, CancellationToken cancellationToken)
    {
        await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                Status = QueuedStatus,
                Progress = 0,
                ProcessingStage = WaitingStage,
                Error = null,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Id == documentId)
            .ExecuteCommandAsync(cancellationToken);
    }

    /// <summary>
    /// 任务异常退出时释放资料：<paramref name="requeue"/> 为 true 放回 <c>Queued</c>，否则落 <c>Failed</c>。
    ///
    /// <para>
    /// 只处理 <c>Processing</c>/<c>Failed</c> 两种状态。解析可能已经发布成功（异常发生在成功之后的读取），
    /// 这时把它退回队列会让补投器再解析一遍同一篇资料，所以必须有这条状态护栏。
    /// </para>
    ///
    /// <para>
    /// 存在的理由：处理器里的异常一旦绕过解析链路自身的失败写回（例如进度上报或数据库故障），
    /// 资料就会永久停在 <c>Processing</c>——后续每次重试都读到“处理中，无需重复解析”，
    /// 任务显示失败而资料再也不会被处理。返回 false 表示资料已经不在可释放状态，不是错误。
    /// </para>
    /// </summary>
    /// <param name="documentId">资料 ID。</param>
    /// <param name="requeue">true 放回排队（还有重试机会），false 标记失败。</param>
    /// <param name="error">失败原因；仅 <paramref name="requeue"/> 为 false 时写入。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>是否真的改动了资料状态。</returns>
    public async Task<bool> ReleaseDocumentAfterJobFailureAsync(
        Guid documentId,
        bool requeue,
        string? error,
        CancellationToken cancellationToken)
    {
        int affected;
        if (requeue)
        {
            affected = await database.Updateable<KnowledgeDocumentSchemaEntity>()
                .SetColumns(document => new KnowledgeDocumentSchemaEntity
                {
                    Status = QueuedStatus,
                    Progress = 0,
                    ProcessingStage = WaitingStage,
                    Error = null,
                    UpdatedAt = SqlFunc.GetDate()
                })
                .Where(document => document.Id == documentId
                    && (document.Status == ProcessingStatus || document.Status == FailedStatus))
                .ExecuteCommandAsync(cancellationToken);
        }
        else
        {
            affected = await database.Updateable<KnowledgeDocumentSchemaEntity>()
                .SetColumns(document => new KnowledgeDocumentSchemaEntity
                {
                    Status = FailedStatus,
                    ProcessingStage = FailedStatus,
                    Error = error,
                    UpdatedAt = SqlFunc.GetDate()
                })
                .Where(document => document.Id == documentId
                    && (document.Status == ProcessingStatus || document.Status == FailedStatus))
                .ExecuteCommandAsync(cancellationToken);
        }

        return affected > 0;
    }

    /// <summary>列出仍处于排队状态的资料，供任务系统补投（带上 UpdatedAt，用于判断“是用户重新排的队”）。</summary>
    public async Task<IReadOnlyList<QueuedDocumentEntry>> ListQueuedDocumentIdsAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(document => document.Status == QueuedStatus)
            .OrderBy(document => document.CreatedAt, OrderByType.Asc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(cancellationToken);

        return rows.Select(row => new QueuedDocumentEntry(row.Id, row.KnowledgeBaseId, row.UpdatedAt)).ToList();
    }

    public async Task AddDocumentAsync(KnowledgeDocument document, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await database.Insertable(new KnowledgeDocumentSchemaEntity
        {
            Id = document.Id,
            KnowledgeBaseId = document.KnowledgeBaseId,
            FileName = document.FileName,
            Extension = document.Extension,
            ContentType = document.ContentType,
            SizeBytes = document.SizeBytes,
            StoragePath = document.StoragePath,
            Status = document.Status,
            ProcessingStage = QueuedStage,
            CreatedAt = now,
            UpdatedAt = now
        }).ExecuteCommandAsync(cancellationToken);
    }

    public async Task SetDocumentStatusAsync(Guid id, string status, string? error, CancellationToken cancellationToken)
    {
        await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                Status = status,
                Error = error,
                ProcessingStage = status,
                Progress = SqlFunc.IIF(status == ReadyStatus, 100, document.Progress),
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Id == id)
            .ExecuteCommandAsync(cancellationToken);
    }

    public async Task UpdateDocumentProgressAsync(Guid id, int progress, string stage, CancellationToken cancellationToken)
    {
        var clamped = Math.Clamp(progress, 0, 99);
        await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                Progress = clamped,
                ProcessingStage = stage,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Id == id && document.Status == ProcessingStatus)
            .ExecuteCommandAsync(cancellationToken);
    }

    public async Task SetDocumentSummaryAsync(Guid id, string summary, CancellationToken cancellationToken)
    {
        await database.Updateable<KnowledgeDocumentSchemaEntity>()
            .SetColumns(document => new KnowledgeDocumentSchemaEntity
            {
                Summary = summary,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(document => document.Id == id)
            .ExecuteCommandAsync(cancellationToken);
    }

    /// <summary>
    /// 兼容旧调用：把切片视为一个内容版本发布。分组与向量化已解耦，向量由索引 Worker 生成。
    /// </summary>
    public async Task ReplaceChunksAsync(Guid documentId, IReadOnlyList<KnowledgeChunk> chunks, CancellationToken cancellationToken)
    {
        var document = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(item => item.Id == documentId)
            .FirstAsync(cancellationToken)
            ?? throw new InvalidOperationException($"Document {documentId} does not exist.");

        var parts = chunks.Select(chunk => chunk.Content).ToList();
        var contentHash = ComputeSha256(string.Join("\n", parts));
        await PublishChunksAsync(documentId, document.KnowledgeBaseId, null, contentHash, parts, cancellationToken);
    }

    /// <summary>
    /// 在单个事务内发布新的分块版本并写入 Outbox 事件。内容哈希未变化时保持既有版本，避免无意义重建。
    ///
    /// <para>
    /// 两个恢复性约束：
    /// </para>
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>版本号不能只按 <c>kb_documents.content_version</c> 递增</b>：两个来源一旦不同步
    ///     （历史失败留下的 <c>kb_document_versions</c> 行、回滚失败、手工修库），
    ///     下一版就会撞上 <c>ux_kb_document_versions_document_version</c>，
    ///     资料永久卡在发布阶段并反复报 23505。
    ///   </description></item>
    ///   <item><description>
    ///     <b>写库前清掉孤立代理项</b>：切片边界可能切在代理对中间，Npgsql 的严格 UTF-8 编码
    ///     会直接拒绝这类文本（见 <see cref="Domain.Knowledge.TextSanitizer"/>）。
    ///   </description></item>
    /// </list>
    /// </summary>
    /// <param name="documentId">资料 ID。</param>
    /// <param name="knowledgeBaseId">资料所属知识库；用于 Outbox 事件的路由。</param>
    /// <param name="fileHash">原始文件哈希；为 null 时沿用资料上的旧值。</param>
    /// <param name="contentHash">本次解析文本的哈希，用于判定内容是否真的变化。</param>
    /// <param name="parts">切片内容（未清洗，清洗在方法内部完成）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次发布后的内容版本号。</returns>
    public async Task<int> PublishChunksAsync(
        Guid documentId,
        Guid knowledgeBaseId,
        string? fileHash,
        string contentHash,
        IReadOnlyList<string> parts,
        CancellationToken cancellationToken)
    {
        if (parts.Count == 0)
            throw new InvalidOperationException("No searchable text could be extracted from the file.");

        // 写库边界统一清洗：调用方既有解析链路，也有插件与兼容接口，不能指望每个入口都记得处理。
        // 除了孤立代理项（Npgsql 严格 UTF-8 会拒绝），还要清掉 Unicode 非字符——它们能入库，
        // 但会让向量模型的 ICU 归一化抛异常，进而卡死索引重放（见 TextSanitizer 注释）。
        var publishParts = parts
            .Select(part => TextSanitizer.RemoveUnsafeCodePoints(part).Trim())
            .Where(part => part.Length > 0)
            .ToList();
        if (publishParts.Count == 0)
            throw new InvalidOperationException("No searchable text could be extracted from the file.");

        return await DatabaseTransaction.UseTransactionAsync(database, async () =>
        {
            var document = await database.Queryable<KnowledgeDocumentSchemaEntity>()
                .Where(item => item.Id == documentId)
                .FirstAsync(cancellationToken)
                ?? throw new InvalidOperationException($"Document {documentId} does not exist.");

            int version;
            if (document.ContentVersion > 0
                && string.Equals(document.ContentHash, contentHash, StringComparison.Ordinal)
                && await HasChunksAsync(documentId, document.ContentVersion, cancellationToken))
            {
                // 解析结果没变：保留旧版本，仅刷新状态并确保发布事件存在。
                version = document.ContentVersion;
                var resolvedFileHash = fileHash ?? document.FileHash;
                await database.Updateable<KnowledgeDocumentSchemaEntity>()
                    .SetColumns(item => new KnowledgeDocumentSchemaEntity
                    {
                        FileHash = resolvedFileHash,
                        Status = ReadyStatus,
                        Error = null,
                        ProcessingStage = ReadyStatus,
                        Progress = 100,
                        UpdatedAt = SqlFunc.GetDate()
                    })
                    .Where(item => item.Id == documentId)
                    .ExecuteCommandAsync(cancellationToken);

                // 版本元数据行可能因历史回滚失败而缺失；补齐它，否则索引生命周期看不到这个版本。
                var versionRowExists = await database.Queryable<DocumentVersionSchemaEntity>()
                    .AnyAsync(item => item.DocumentId == documentId && item.Version == version, cancellationToken);
                if (!versionRowExists)
                {
                    await database.Insertable(new DocumentVersionSchemaEntity
                    {
                        Id = Guid.NewGuid(),
                        DocumentId = documentId,
                        Version = version,
                        ContentHash = contentHash,
                        ChunkCount = publishParts.Count,
                        Status = "Published",
                        CreatedAt = DateTimeOffset.UtcNow
                    }).ExecuteCommandAsync(cancellationToken);
                }
            }
            else
            {
                // 版本表里的最大版本也必须参与计算，否则残留版本行会让发布永远撞唯一索引。
                var existingVersions = await database.Queryable<DocumentVersionSchemaEntity>()
                    .Where(item => item.DocumentId == documentId)
                    .Select(item => item.Version)
                    .ToListAsync(cancellationToken);
                version = NextContentVersion(document.ContentVersion, existingVersions);
                var now = DateTimeOffset.UtcNow;

                await database.Updateable<DocumentVersionSchemaEntity>()
                    .SetColumns(item => new DocumentVersionSchemaEntity { Status = "Superseded" })
                    .Where(item => item.DocumentId == documentId && item.Status == "Published")
                    .ExecuteCommandAsync(cancellationToken);

                // 上一轮尝试可能留下了同版本号的切片（回滚失败、进程被杀），先清掉，
                // 否则会撞 (document_id, document_version, chunk_index) 唯一索引。
                await database.Deleteable<KnowledgeChunkSchemaEntity>()
                    .Where(chunk => chunk.DocumentId == documentId && chunk.DocumentVersion == version)
                    .ExecuteCommandAsync(cancellationToken);

                await database.Insertable(new DocumentVersionSchemaEntity
                {
                    Id = Guid.NewGuid(),
                    DocumentId = documentId,
                    Version = version,
                    ContentHash = contentHash,
                    ChunkCount = publishParts.Count,
                    Status = "Published",
                    CreatedAt = now
                }).ExecuteCommandAsync(cancellationToken);

                var rows = publishParts.Select((content, index) => new KnowledgeChunkSchemaEntity
                {
                    DocumentId = documentId,
                    DocumentVersion = version,
                    ChunkIndex = index,
                    Content = content,
                    ContentHash = ComputeSha256(content),
                    LexicalTokens = LexicalTokens.Build(content),
                    CreatedAt = now
                }).ToList();

                foreach (var batch in rows.Chunk(200))
                {
                    // embedding 是历史兼容列，新切片不再写入向量；
                    // 显式忽略可避开 SqlSugar 批量插入对 InsertSql 的错误拼接。
                    await database.Insertable(batch)
                        .IgnoreColumns(chunk => new { chunk.Embedding })
                        .ExecuteCommandAsync(cancellationToken);
                }

                var resolvedFileHash = fileHash ?? document.FileHash;
                await database.Updateable<KnowledgeDocumentSchemaEntity>()
                    .SetColumns(item => new KnowledgeDocumentSchemaEntity
                    {
                        ContentVersion = version,
                        ContentHash = contentHash,
                        FileHash = resolvedFileHash,
                        Status = ReadyStatus,
                        Error = null,
                        ProcessingStage = ReadyStatus,
                        Progress = 100,
                        UpdatedAt = SqlFunc.GetDate()
                    })
                    .Where(item => item.Id == documentId)
                    .ExecuteCommandAsync(cancellationToken);
            }

            var idempotencyKey = $"document:{documentId}:v{version}:published";
            var eventExists = await database.Queryable<OutboxEventSchemaEntity>()
                .AnyAsync(item => item.IdempotencyKey == idempotencyKey, cancellationToken);
            if (!eventExists)
            {
                await database.Insertable(new OutboxEventSchemaEntity
                {
                    EventType = OutboxEventTypes.DocumentPublished,
                    KnowledgeBaseId = knowledgeBaseId,
                    DocumentId = documentId,
                    DocumentVersion = version,
                    ContentHash = contentHash,
                    IdempotencyKey = idempotencyKey,
                    OccurredAt = DateTimeOffset.UtcNow
                }).ExecuteCommandAsync(cancellationToken);
            }

            return version;
        });
    }

    /// <summary>
    /// 计算下一个内容版本号：取「资料表记录已发布版本」与「版本表最大版本」较大者 + 1。
    ///
    /// <para>
    /// 两个来源必须一起看。历史上出现过 <c>kb_documents.content_version = 0</c> 而
    /// <c>kb_document_versions</c> 已有 version=1 行的状态（发布事务没能整体回滚），
    /// 只按资料表递增就会撞上 <c>(document_id, version)</c> 唯一索引：
    /// 每次重试都在同一处报 23505，资料永远好不了。
    /// </para>
    /// </summary>
    /// <param name="documentVersion">资料表记录的当前内容版本（0 表示尚未发布）。</param>
    /// <param name="existingVersions">版本表里该资料已有的全部版本号。</param>
    /// <returns>下一版要使用的版本号。</returns>
    internal static int NextContentVersion(int documentVersion, IReadOnlyCollection<int> existingVersions)
    {
        var lastPublished = existingVersions.Count == 0 ? 0 : existingVersions.Max();
        return Math.Max(documentVersion, lastPublished) + 1;
    }

    /// <summary>判断某资料某个版本是否真的有切片；用于识别「版本行在、内容没了」的残缺状态。</summary>
    /// <param name="documentId">资料 ID。</param>
    /// <param name="version">内容版本号。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>存在至少一条切片时为 true。</returns>
    private async Task<bool> HasChunksAsync(Guid documentId, int version, CancellationToken cancellationToken) =>
        await database.Queryable<KnowledgeChunkSchemaEntity>()
            .AnyAsync(chunk => chunk.DocumentId == documentId && chunk.DocumentVersion == version, cancellationToken);

    public async Task<IReadOnlyList<DocumentListItem>> ListDocumentsAsync(CancellationToken cancellationToken)
        => await ListDocumentsAsync(DefaultKnowledgeBaseId, cancellationToken);

    public async Task<IReadOnlyList<DocumentListItem>> ListDocumentsAsync(Guid knowledgeBaseId, CancellationToken cancellationToken)
    {
        var rows = await QueryDocumentsAsync(document => document.KnowledgeBaseId == knowledgeBaseId, cancellationToken);
        return rows.Select(ToDocumentListItem).ToList();
    }

    public async Task<DocumentListItem?> GetDocumentAsync(Guid id, CancellationToken cancellationToken)
    {
        var rows = await QueryDocumentsAsync(document => document.Id == id, cancellationToken);
        return rows.Count == 0 ? null : ToDocumentListItem(rows[0]);
    }

    private async Task<List<DocumentListRow>> QueryDocumentsAsync(
        System.Linq.Expressions.Expression<Func<KnowledgeDocumentSchemaEntity, bool>> predicate,
        CancellationToken cancellationToken) =>
        await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(predicate)
            .OrderBy(document => document.CreatedAt, OrderByType.Desc)
            .Select(document => new DocumentListRow
            {
                Id = document.Id,
                FileName = document.FileName,
                Extension = document.Extension,
                ContentType = document.ContentType,
                SizeBytes = document.SizeBytes,
                Status = document.Status,
                Error = document.Error,
                CreatedAt = document.CreatedAt,
                TopicId = document.TopicId,
                Summary = document.Summary,
                Progress = document.Progress,
                ProcessingStage = document.ProcessingStage,
                ChunkCount = SqlFunc.Subqueryable<KnowledgeChunkSchemaEntity>()
                    .Where(chunk => chunk.DocumentId == document.Id && chunk.DocumentVersion == document.ContentVersion)
                    .Count()
            })
            .ToListAsync(cancellationToken);

    private static DocumentListItem ToDocumentListItem(DocumentListRow row) =>
        new(row.Id, row.FileName, row.Extension, row.ContentType, row.SizeBytes,
            row.Status, row.Error, row.CreatedAt, row.ChunkCount, row.Summary, row.Progress, row.ProcessingStage, row.TopicId);
}
