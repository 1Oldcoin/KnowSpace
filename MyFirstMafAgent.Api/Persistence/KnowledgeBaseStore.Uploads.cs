using MyFirstMafAgent.Api.Infrastructure.Persistence;
using SqlSugar;

namespace MyFirstMafAgent.Api.Persistence;

/// <summary>
/// 断点续传上传会话：创建、读进度、更新已收字节、完成后创建资料。
///
/// <para>
/// 进度更新用「<c>UploadedBytes &lt;= 新值</c>」做单调护栏：并发分片乱序到达时，
/// 后面的小值不能把进度回退。条件不满足就抛异常，让调用方（端点）返回 409 而不是静默丢片。
/// </para>
/// </summary>
public sealed partial class KnowledgeBaseStore
{
    public async Task CreateUploadSessionAsync(UploadSession session, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await database.Insertable(new KnowledgeUploadSessionSchemaEntity
        {
            Id = session.Id,
            KnowledgeBaseId = session.KnowledgeBaseId,
            FileName = session.FileName,
            Extension = session.Extension,
            ContentType = session.ContentType,
            SizeBytes = session.SizeBytes,
            UploadedBytes = session.UploadedBytes,
            StagingPath = session.StagingPath,
            Status = session.Status,
            DocumentId = session.DocumentId,
            CreatedAt = now,
            UpdatedAt = now
        }).ExecuteCommandAsync(cancellationToken);
    }

    public async Task<UploadSession?> GetUploadSessionAsync(Guid id, CancellationToken cancellationToken)
    {
        var session = await database.Queryable<KnowledgeUploadSessionSchemaEntity>()
            .Where(entity => entity.Id == id)
            .FirstAsync(cancellationToken);
        return session is null ? null : ToUploadSession(session);
    }

    public async Task UpdateUploadSessionProgressAsync(Guid id, long uploadedBytes, CancellationToken cancellationToken)
    {
        var updated = await database.Updateable<KnowledgeUploadSessionSchemaEntity>()
            .SetColumns(session => new KnowledgeUploadSessionSchemaEntity
            {
                UploadedBytes = uploadedBytes,
                UpdatedAt = SqlFunc.GetDate()
            })
            .Where(session => session.Id == id && session.Status == UploadingStatus && session.UploadedBytes <= uploadedBytes)
            .ExecuteCommandAsync(cancellationToken);
        if (updated == 0)
            throw new InvalidOperationException("The upload session changed while receiving a chunk.");
    }

    public async Task CompleteUploadSessionAsync(Guid sessionId, KnowledgeDocument document, CancellationToken cancellationToken) =>
        await DatabaseTransaction.UseTransactionAsync(database, async () =>
        {
            if (!await database.Queryable<KnowledgeDocumentSchemaEntity>()
                    .AnyAsync(entity => entity.Id == document.Id, cancellationToken))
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

            var updated = await database.Updateable<KnowledgeUploadSessionSchemaEntity>()
                .SetColumns(session => new KnowledgeUploadSessionSchemaEntity
                {
                    Status = CompletedStatus,
                    DocumentId = document.Id,
                    UpdatedAt = SqlFunc.GetDate()
                })
                .Where(session => session.Id == sessionId
                    && (session.Status == UploadingStatus || session.DocumentId == document.Id))
                .ExecuteCommandAsync(cancellationToken);
            if (updated == 0)
                throw new InvalidOperationException("The upload session could not be marked as completed.");

            return true;
        });

    private static UploadSession ToUploadSession(KnowledgeUploadSessionSchemaEntity entity) =>
        new(entity.Id, entity.KnowledgeBaseId, entity.FileName, entity.Extension, entity.ContentType, entity.SizeBytes,
            entity.UploadedBytes, entity.StagingPath, entity.Status, entity.DocumentId);
}
