using MyFirstMafAgent.Api.Domain.Knowledge;
using SqlSugar;

namespace MyFirstMafAgent.Api.Persistence;

/// <summary>
/// 索引 Worker 的只读数据源（<see cref="IDocumentIndexSource"/> 的实现部分）。
///
/// <para>
/// 这里只读「已发布」的内容：<c>content_version &gt; 0</c> 且状态为 Ready。
/// 切片必须按资料当前的内容版本过滤，否则新旧版本混合会让向量库出现重复行。
/// </para>
/// </summary>
public sealed partial class KnowledgeBaseStore
{
    public async Task<IReadOnlyList<Guid>> ListKnowledgeBaseIdsAsync(CancellationToken cancellationToken)
    {
        var ids = await database.Queryable<KnowledgeBaseSchemaEntity>()
            .OrderBy(item => item.CreatedAt, OrderByType.Asc)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        return ids;
    }

    public async Task<IReadOnlyList<IndexSourceDocument>> ListPublishedDocumentsAsync(Guid knowledgeBaseId, CancellationToken cancellationToken)
    {
        var rows = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(item => item.KnowledgeBaseId == knowledgeBaseId
                && item.Status == ReadyStatus
                && item.ContentVersion > 0)
            .OrderBy(item => item.CreatedAt, OrderByType.Asc)
            .Select(item => new IndexSourceDocumentRow
            {
                DocumentId = item.Id,
                KnowledgeBaseId = item.KnowledgeBaseId,
                FileName = item.FileName,
                Extension = item.Extension,
                ContentVersion = item.ContentVersion,
                ContentHash = item.ContentHash,
                Status = item.Status
            })
            .ToListAsync(cancellationToken);
        return rows.Select(ToIndexSourceDocument).ToList();
    }

    public async Task<IndexSourceDocument?> GetPublishedDocumentAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var row = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(item => item.Id == documentId && item.ContentVersion > 0)
            .Select(item => new IndexSourceDocumentRow
            {
                DocumentId = item.Id,
                KnowledgeBaseId = item.KnowledgeBaseId,
                FileName = item.FileName,
                Extension = item.Extension,
                ContentVersion = item.ContentVersion,
                ContentHash = item.ContentHash,
                Status = item.Status
            })
            .FirstAsync(cancellationToken);
        return row is null ? null : ToIndexSourceDocument(row);
    }

    public async Task<IReadOnlyList<IndexSourceChunk>> GetPublishedChunksAsync(Guid documentId, CancellationToken cancellationToken)
    {
        // 标量 FirstAsync 在空结果集上会抛 NullReferenceException，这里统一用列表读取。
        var versions = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(item => item.Id == documentId)
            .Select(item => item.ContentVersion)
            .Take(1)
            .ToListAsync(cancellationToken);
        var version = versions.Count == 0 ? 0 : versions[0];
        if (version <= 0) return [];

        var rows = await database.Queryable<KnowledgeChunkSchemaEntity>()
            .Where(item => item.DocumentId == documentId && item.DocumentVersion == version)
            .OrderBy(item => item.ChunkIndex, OrderByType.Asc)
            .Select(item => new IndexSourceChunkRow
            {
                ChunkId = item.Id,
                DocumentId = item.DocumentId,
                DocumentVersion = item.DocumentVersion,
                ChunkIndex = item.ChunkIndex,
                Content = item.Content,
                ContentHash = item.ContentHash
            })
            .ToListAsync(cancellationToken);
        return rows.Select(row => new IndexSourceChunk(row.ChunkId, row.DocumentId, row.DocumentVersion,
            row.ChunkIndex, row.Content, row.ContentHash)).ToList();
    }

    public async Task<int> CountPublishedChunksAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var versions = await database.Queryable<KnowledgeDocumentSchemaEntity>()
            .Where(item => item.Id == documentId)
            .Select(item => item.ContentVersion)
            .Take(1)
            .ToListAsync(cancellationToken);
        var version = versions.Count == 0 ? 0 : versions[0];
        if (version <= 0) return 0;

        return await database.Queryable<KnowledgeChunkSchemaEntity>()
            .Where(item => item.DocumentId == documentId && item.DocumentVersion == version)
            .CountAsync(cancellationToken);
    }

    private static IndexSourceDocument ToIndexSourceDocument(IndexSourceDocumentRow row) =>
        new(row.DocumentId, row.KnowledgeBaseId, row.FileName, row.Extension, row.ContentVersion, row.ContentHash, row.Status);
}
