using System.Security.Cryptography;
using System.Text;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Infrastructure.Persistence;
using SqlSugar;

namespace MyFirstMafAgent.Api.Persistence;

/// <summary>
/// 建表、补列、默认知识库与历史数据回填。
///
/// <para>
/// 这一段是启动耗时的大头（实测 1.0–1.5 秒），因此由
/// <see cref="Hosting.SchemaStamp"/> 指纹决定是否整体跳过；
/// 但「默认知识库不存在就插一条」属于数据步骤，跳过建表也必须执行。
/// </para>
/// </summary>
public sealed partial class KnowledgeBaseStore
{
    /// <param name="ensureSchema">
    /// false = 结构已由 <see cref="Hosting.SchemaStamp"/> 证明是最新的，跳过建表/补列/建索引。
    /// 这一段是本项目启动耗时第一大户（实测 1.0–1.5 秒）：15 张表的 catalog 往返加上
    /// <c>kb_chunks</c> 的兼容性检查，结果在两次启动之间完全一致。
    /// </param>
    public async Task InitializeAsync(CancellationToken cancellationToken, bool ensureSchema = true)
    {
        if (ensureSchema)
            await EnsureSchemaAsync(cancellationToken);

        // 默认知识库的"没有就插一条"是数据步骤，与建表无关：跳过了建表也必须有这个库。
        await EnsureDefaultKnowledgeBaseAsync(cancellationToken);
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        // pgvector 扩展是数据库级对象，SqlSugar 没有对应的 DbMaintenance API，DDL 统一封装在 PgVectorSql。
        await PgVectorSql.EnsureExtensionAsync(database, cancellationToken);

        database.CodeFirst.InitTables<KnowledgeBaseSchemaEntity>();

        // 历史库需要先补齐 kb_documents 的列，再让 CodeFirst 同步表结构。
        EnsureDocumentColumns();
        await PgVectorSql.EnsureChunkCompatibilityAsync(database, cancellationToken);
        EnsureChunkColumns();

        database.CodeFirst.InitTables<KnowledgeDocumentSchemaEntity>();
        database.CodeFirst.InitTables<KnowledgeChunkSchemaEntity>();
        database.CodeFirst.InitTables<KnowledgeUploadSessionSchemaEntity>();

        // 词法检索依赖 kb_chunks.lexical_tokens 的 GIN 表达式索引；按列建索引，必须在补列之后。
        await database.Ado.ExecuteCommandAsync(LexicalSearchSql.EnsureIndexSql, null, cancellationToken);

        // 索引生命周期、事务性 Outbox、摘要缓存与模型规格表。
        database.CodeFirst.InitTables<EmbeddingSpecSchemaEntity>();
        database.CodeFirst.InitTables<ModelBindingSchemaEntity>();
        database.CodeFirst.InitTables<DocumentVersionSchemaEntity>();
        database.CodeFirst.InitTables<KnowledgeIndexSchemaEntity>();
        database.CodeFirst.InitTables<ActiveIndexSchemaEntity>();
        database.CodeFirst.InitTables<IndexVectorSchemaEntity>();
        database.CodeFirst.InitTables<OutboxEventSchemaEntity>();
        database.CodeFirst.InitTables<DocumentSummarySchemaEntity>();
    }

    private async Task EnsureDefaultKnowledgeBaseAsync(CancellationToken cancellationToken)
    {
        var storage = await database.Storageable(new KnowledgeBaseSchemaEntity
        {
            Id = DefaultKnowledgeBaseId,
            Name = DefaultKnowledgeBaseName,
            CreatedAt = DateTimeOffset.UtcNow
        }).WhereColumns(entity => entity.Id).ToStorageAsync();

        if (storage.InsertList.Count > 0)
            await storage.AsInsertable.ExecuteCommandAsync(cancellationToken);
    }

    private void EnsureDocumentColumns()
    {
        if (!database.DbMaintenance.IsAnyTable("kb_documents", false)) return;

        // knowledge_base_id 带上默认值，旧的文档行会随新增列一起归属默认知识库。
        EnsureDocumentColumn("knowledge_base_id", "uuid", false, DefaultKnowledgeBaseId.ToString());
        EnsureDocumentColumn("topic_id", "uuid", true, null);
        EnsureDocumentColumn("summary", "text", true, null);
        EnsureDocumentColumn("progress", "integer", false, "0");
        EnsureDocumentColumn("processing_stage", "text", true, null);
        EnsureDocumentColumn("updated_at", "timestamptz", false, "now()");
        EnsureDocumentColumn("file_hash", "text", true, null);
        EnsureDocumentColumn("content_hash", "text", true, null);
        EnsureDocumentColumn("content_version", "integer", false, "0");
    }

    private void EnsureDocumentColumn(string columnName, string dataType, bool isNullable, string? defaultValue)
    {
        if (database.DbMaintenance.IsAnyColumn("kb_documents", columnName, false)) return;

        database.DbMaintenance.AddColumn("kb_documents", new DbColumnInfo
        {
            DbColumnName = columnName,
            DataType = dataType,
            IsNullable = isNullable,
            DefaultValue = defaultValue
        });
    }

    private void EnsureChunkColumns()
    {
        if (!database.DbMaintenance.IsAnyTable("kb_chunks", false)) return;

        EnsureChunkColumn("document_version", "integer", false, "1");
        EnsureChunkColumn("content_hash", "text", true, null);

        // 词法检索的预分词列：旧库必须显式补列，否则 GIN 索引建不出来。
        EnsureChunkColumn("lexical_tokens", "text", true, null);
    }

    private void EnsureChunkColumn(string columnName, string dataType, bool isNullable, string? defaultValue)
    {
        if (database.DbMaintenance.IsAnyColumn("kb_chunks", columnName, false)) return;

        database.DbMaintenance.AddColumn("kb_chunks", new DbColumnInfo
        {
            DbColumnName = columnName,
            DataType = dataType,
            IsNullable = isNullable,
            DefaultValue = defaultValue
        });
    }

    /// <summary>
    /// 为缺少预分词的历史切片补齐 <c>lexical_tokens</c>（一次一批，返回处理条数）。
    /// <para>
    /// 分词必须在应用侧完成（PostgreSQL 默认解析器不认中文），所以无法用一条 UPDATE 补齐；
    /// 由 <c>LexicalIndexWorker</c> 在后台分批推进，新切片在发布时已经带分词。
    /// 空内容会写成空字符串而不是 NULL，避免同一行被反复拾取。
    /// </para>
    /// </summary>
    public async Task<int> BackfillLexicalTokensAsync(int batchSize, CancellationToken cancellationToken)
    {
        var rows = await database.Ado.SqlQueryAsync<LexicalBackfillRow>(
            LexicalSearchSql.PendingTokensSql,
            new { limit = Math.Clamp(batchSize, 1, 2_000) },
            cancellationToken);

        if (rows.Count == 0) return 0;

        foreach (var row in rows)
        {
            await database.Updateable<KnowledgeChunkSchemaEntity>()
                .SetColumns(chunk => new KnowledgeChunkSchemaEntity
                {
                    LexicalTokens = LexicalTokens.Build(row.Content)
                })
                .Where(chunk => chunk.Id == row.Id)
                .ExecuteCommandAsync(cancellationToken);
        }

        return rows.Count;
    }

    public async Task<int> BackfillLegacyVersionsAsync(CancellationToken cancellationToken)
    {
        // 升级前的资料没有版本号，也没有 Outbox 事件。这里一次性把它们提升为版本 1，
        // 让新索引生命周期能够识别并接管已有内容。
        var documents = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(item => item.Status == ReadyStatus && item.ContentVersion == 0)
            .ToListAsync(cancellationToken);

        var migrated = 0;
        foreach (var document in documents)
        {
            // 必须显式投影：kb_chunks.embedding 是 pgvector 的 vector 类型，
            // Npgsql 无法把它读成 object/string，整行读取会抛 InvalidCastException。
            var chunks = await database.Queryable<KnowledgeChunkSchemaEntity>()
                .Where(item => item.DocumentId == document.Id)
                .OrderBy(item => item.ChunkIndex, OrderByType.Asc)
                .Select(item => new LegacyChunkRow
                {
                    Id = item.Id,
                    ChunkIndex = item.ChunkIndex,
                    Content = item.Content,
                    ContentHash = item.ContentHash
                })
                .ToListAsync(cancellationToken);
            if (chunks.Count == 0) continue;

            var contentHash = ComputeSha256(string.Join("\n", chunks.Select(chunk => chunk.Content)));
            await DatabaseTransaction.UseTransactionAsync(database, async () =>
            {
                foreach (var chunk in chunks)
                {
                    var chunkHash = chunk.ContentHash ?? ComputeSha256(chunk.Content);
                    await database.Updateable<KnowledgeChunkSchemaEntity>()
                        .SetColumns(item => new KnowledgeChunkSchemaEntity
                        {
                            DocumentVersion = 1,
                            ContentHash = chunkHash
                        })
                        .Where(item => item.Id == chunk.Id)
                        .ExecuteCommandAsync(cancellationToken);
                }

                var versionExists = await database.Queryable<DocumentVersionSchemaEntity>()
                    .AnyAsync(item => item.DocumentId == document.Id && item.Version == 1, cancellationToken);
                if (!versionExists)
                {
                    await database.Insertable(new DocumentVersionSchemaEntity
                    {
                        Id = Guid.NewGuid(),
                        DocumentId = document.Id,
                        Version = 1,
                        ContentHash = contentHash,
                        ChunkCount = chunks.Count,
                        Status = "Published",
                        CreatedAt = DateTimeOffset.UtcNow
                    }).ExecuteCommandAsync(cancellationToken);
                }

                await database.Updateable<KnowledgeDocumentSchemaEntity>()
                    .SetColumns(item => new KnowledgeDocumentSchemaEntity
                    {
                        ContentVersion = 1,
                        ContentHash = contentHash,
                        UpdatedAt = SqlFunc.GetDate()
                    })
                    .Where(item => item.Id == document.Id && item.ContentVersion == 0)
                    .ExecuteCommandAsync(cancellationToken);

                var idempotencyKey = $"document:{document.Id}:v1:published";
                var eventExists = await database.Queryable<OutboxEventSchemaEntity>()
                    .AnyAsync(item => item.IdempotencyKey == idempotencyKey, cancellationToken);
                if (!eventExists)
                {
                    await database.Insertable(new OutboxEventSchemaEntity
                    {
                        EventType = OutboxEventTypes.DocumentPublished,
                        KnowledgeBaseId = document.KnowledgeBaseId,
                        DocumentId = document.Id,
                        DocumentVersion = 1,
                        ContentHash = contentHash,
                        IdempotencyKey = idempotencyKey,
                        OccurredAt = DateTimeOffset.UtcNow
                    }).ExecuteCommandAsync(cancellationToken);
                }

                migrated++;
            });
        }

        return migrated;
    }

    /// <summary>计算内容哈希（小写十六进制 SHA-256），用于判断解析结果是否变化。</summary>
    /// <param name="value">参与哈希的文本。</param>
    internal static string ComputeSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
