using MyFirstMafAgent.Api.Domain.Knowledge;
using SqlSugar;

namespace MyFirstMafAgent.Api.Persistence;

/// <summary>
/// 旧结构（Documents/Chats/Companions）中「知识库 + 资料」的 SqlSugar 存储。
///
/// <para>
/// 这个类同时承担两种角色：知识库/资料的<b>读写入口</b>（端点与应用服务用），
/// 以及索引 Worker 的<b>只读数据源</b>（<see cref="IDocumentIndexSource"/>）。
/// 原先单文件超过 1200 行，现按数据聚合拆成 <c>partial</c> 分部：
/// <list type="bullet">
///   <item>本文件：客户端与业务常量、契约记录（record）与投影行（row）；</item>
///   <item><c>.Schema.cs</c>：建表、补列、默认库、历史数据回填；</item>
///   <item><c>.KnowledgeBases.cs</c>：知识库增删查；</item>
///   <item><c>.Documents.cs</c>：资料生命周期、状态机抢占、分块发布；</item>
///   <item><c>.Uploads.cs</c>：断点续传会话；</item>
///   <item><c>.IndexSource.cs</c>：索引 Worker 的只读投影。</item>
/// </list>
/// 分部共享同一份 <c>database</c> 与状态常量，改状态名时要全部分部一起看。
/// </para>
/// </summary>
public sealed partial class KnowledgeBaseStore : IDocumentIndexSource, IKnowledgeBaseMaintenanceStore
{
    /// <summary>共享的 SqlSugar 客户端；由组合根以单例注入，生命周期与进程一致。</summary>
    private readonly SqlSugarScope database;

    /// <summary>创建存储。</summary>
    /// <param name="database">共享的 SqlSugar 客户端。</param>
    public KnowledgeBaseStore(SqlSugarScope database) => this.database = database;

    // 取值来自 Domain/Knowledge/KnowledgeBaseDefaults：应用层判断「是不是默认库」时不能反向依赖持久化层。
    public static readonly Guid DefaultKnowledgeBaseId = KnowledgeBaseDefaults.DefaultKnowledgeBaseId;
    public const string DefaultKnowledgeBaseName = KnowledgeBaseDefaults.DefaultName;

    private const string QueuedStatus = "Queued";
    private const string ProcessingStatus = "Processing";
    private const string ReadyStatus = "Ready";
    private const string FailedStatus = "Failed";
    private const string QueuedStage = "排队中";
    private const string WaitingStage = "等待解析";
    private const string StartingStage = "开始解析";
    private const string UploadingStatus = "Uploading";
    private const string CompletedStatus = "Completed";
}

/// <summary>排除 embedding 列的轻量投影行，用于历史资料回填。</summary>
internal sealed class LegacyChunkRow
{
    public LegacyChunkRow() { }

    public long Id { get; set; }
    public int ChunkIndex { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? ContentHash { get; set; }
}

internal sealed class IndexSourceDocumentRow
{
    public IndexSourceDocumentRow() { }

    public Guid DocumentId { get; set; }
    public Guid KnowledgeBaseId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public int ContentVersion { get; set; }
    public string? ContentHash { get; set; }
    public string Status { get; set; } = string.Empty;
}

internal sealed class IndexSourceChunkRow
{
    public IndexSourceChunkRow() { }

    public long ChunkId { get; set; }
    public Guid DocumentId { get; set; }
    public int DocumentVersion { get; set; }
    public int ChunkIndex { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? ContentHash { get; set; }
}

/// <summary>待补分词的切片行（只投影 id 与 content，避开向量列）。</summary>
internal sealed class LexicalBackfillRow
{
    public LexicalBackfillRow() { }

    public long Id { get; set; }
    public string Content { get; set; } = string.Empty;
}

internal sealed class DocumentListRow
{
    public DocumentListRow() { }

    public Guid Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? TopicId { get; set; }
    public int ChunkCount { get; set; }
    public string? Summary { get; set; }
    public int Progress { get; set; }
    public string? ProcessingStage { get; set; }
}

public sealed record KnowledgeDocument(Guid Id, Guid KnowledgeBaseId, string FileName, string Extension, string ContentType, long SizeBytes, string StoragePath, string Status);

/// <param name="IsDefault">
/// 是否是默认知识库。界面据此隐藏「删除」入口——只靠接口返回 409 提示太晚，
/// 用户点下去才发现不能删是糟糕的交互。
/// </param>
public sealed record KnowledgeBaseInfo(Guid Id, string Name, DateTimeOffset CreatedAt, bool IsDefault = false);
public sealed record KnowledgeChunk(int Index, string Content, float[] Embedding);
public sealed record UploadSession(Guid Id, Guid KnowledgeBaseId, string FileName, string Extension, string ContentType,
    long SizeBytes, long UploadedBytes, string StagingPath, string Status, Guid? DocumentId);
public sealed record QueuedDocument(Guid Id, Guid KnowledgeBaseId, string FileName, string Extension, string ContentType,
    long SizeBytes, string StoragePath);

/// <summary>排队资料的补投信息：<c>UpdatedAt</c> 用来判断它是不是“任务结束之后又被重新排队”的。</summary>
public sealed record QueuedDocumentEntry(Guid DocumentId, Guid KnowledgeBaseId, DateTimeOffset UpdatedAt);
public sealed record DocumentListItem(Guid Id, string FileName, string Extension, string ContentType, long SizeBytes,
    string Status, string? Error, DateTimeOffset CreatedAt, long ChunkCount, string? Summary, int Progress, string? ProcessingStage,
    Guid? TopicId = null);
