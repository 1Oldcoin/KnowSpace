using System.Globalization;
using MyFirstMafAgent.Api.Domain.Knowledge;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 知识图谱的只读查询：资料（含摘要与切片数）、笔记（含引用）、专题、活动索引，以及每份资料的向量重心。
///
/// <para>
/// <b>为什么在 SQL 里算重心</b>：把每份资料的全部切片向量都拉到 C# 再平均，
/// 250 份 × 20 片 × 512 维 ≈ 10 MB 的无谓传输；<c>avg(embedding)</c> 让数据库直接给一行结果。
/// 如果某个部署上的 pgvector 不支持向量聚合，这里会抛异常——所以调用方必须能容忍"没有相似边"，
/// 而不是让整个图谱接口失败。
/// </para>
/// <para>
/// 时间一律取 epoch 毫秒：本项目在 Npgsql 的 <c>timestamptz</c> / <c>date</c> 映射上踩过多次，
/// 不赌驱动推断。
/// </para>
/// </summary>
/// <param name="database">SqlSugar 作用域。</param>
public sealed class SqlSugarKnowledgeGraphStore(SqlSugarScope database) : IKnowledgeGraphQuery
{
    /// <summary>知识库是否存在。</summary>
    private const string KnowledgeBaseSql = "SELECT COUNT(*)::int FROM kb_knowledge_bases WHERE id = @kb";

    /// <summary>本库 Ready 资料总数与笔记总数（截断提示用）。</summary>
    private const string TotalsSql = """
        SELECT (SELECT COUNT(*)::int FROM kb_documents WHERE knowledge_base_id = @kb AND status = 'Ready') AS "Documents",
               (SELECT COUNT(*)::int FROM kb_notes WHERE knowledge_base_id = @kb) AS "Notes"
        """;

    /// <summary>最近更新的 Ready 资料。</summary>
    private const string DocumentSql = """
        SELECT id AS "Id", file_name AS "FileName", topic_id AS "TopicId", summary AS "Summary",
               (EXTRACT(EPOCH FROM updated_at) * 1000)::bigint AS "UpdatedAtMs"
        FROM kb_documents
        WHERE knowledge_base_id = @kb AND status = 'Ready'
        ORDER BY updated_at DESC
        LIMIT @limit
        """;

    /// <summary>最近更新的笔记。</summary>
    private const string NoteSql = """
        SELECT id AS "Id", title AS "Title", category AS "Category", topic_id AS "TopicId",
               source_document_ids AS "SourceDocumentIds",
               (EXTRACT(EPOCH FROM updated_at) * 1000)::bigint AS "UpdatedAtMs"
        FROM kb_notes
        WHERE knowledge_base_id = @kb
        ORDER BY updated_at DESC
        LIMIT @limit
        """;

    /// <summary>专题清单。</summary>
    private const string TopicSql = """
        SELECT id AS "Id", name AS "Name" FROM kb_topics WHERE knowledge_base_id = @kb
        """;

    /// <summary>当前活动索引；没有返回 0 行。</summary>
    private const string ActiveIndexSql = """
        SELECT index_id AS "IndexId" FROM kb_active_indexes
        WHERE knowledge_base_id = @kb AND index_id IS NOT NULL
        """;

    /// <summary>
    /// 每份资料的向量重心与切片数，只统计"当前内容版本"的向量。
    ///
    /// <para>
    /// 版本条件不能省：索引里可能还留着上一版内容的向量（增量重放还没追平），
    /// 把两版混在一起平均会让"相似"偏离真实内容。
    /// </para>
    /// </summary>
    private const string CentroidSql = """
        SELECT v.document_id AS "DocumentId",
               avg(v.embedding)::text AS "Centroid",
               COUNT(*)::int AS "ChunkCount"
        FROM kb_index_vectors AS v
        JOIN kb_documents AS d ON d.id = v.document_id
        WHERE v.index_id = @indexId
          AND d.knowledge_base_id = @kb
          AND d.content_version = v.document_version
          AND v.embedding IS NOT NULL
        GROUP BY v.document_id
        """;

    /// <inheritdoc/>
    public async Task<KnowledgeGraphRawData> LoadAsync(
        Guid knowledgeBaseId,
        int maxDocuments,
        int maxNotes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var knowledgeBaseParameter = new SugarParameter("@kb", knowledgeBaseId);
        var exists = await database.Ado.SqlQueryAsync<int>(KnowledgeBaseSql, knowledgeBaseParameter).ConfigureAwait(false);
        if (exists.Count == 0 || exists[0] == 0) return KnowledgeGraphRawData.Missing;

        var totals = await database.Ado.SqlQueryAsync<TotalsRow>(TotalsSql, knowledgeBaseParameter).ConfigureAwait(false);
        var topicRows = await database.Ado.SqlQueryAsync<TopicRow>(TopicSql, knowledgeBaseParameter).ConfigureAwait(false);

        var documentParameters = new[]
        {
            new SugarParameter("@kb", knowledgeBaseId),
            new SugarParameter("@limit", Math.Clamp(maxDocuments, 1, 1000))
        };
        var documentRows = await database.Ado
            .SqlQueryAsync<DocumentRow>(DocumentSql, documentParameters).ConfigureAwait(false);

        var noteParameters = new[]
        {
            new SugarParameter("@kb", knowledgeBaseId),
            new SugarParameter("@limit", Math.Clamp(maxNotes, 0, 2000))
        };
        var noteRows = await database.Ado
            .SqlQueryAsync<NoteRow>(NoteSql, noteParameters).ConfigureAwait(false);

        var activeIndexRows = await database.Ado
            .SqlQueryAsync<ActiveIndexRow>(ActiveIndexSql, knowledgeBaseParameter).ConfigureAwait(false);
        var activeIndexId = activeIndexRows.Count == 0 ? (Guid?)null : activeIndexRows[0].IndexId;

        var centroids = await LoadCentroidsAsync(knowledgeBaseId, activeIndexId, cancellationToken).ConfigureAwait(false);

        var documents = new List<GraphDocument>(documentRows.Count);
        foreach (var row in documentRows)
        {
            centroids.TryGetValue(row.Id, out var centroid);
            documents.Add(new GraphDocument(
                row.Id,
                row.FileName ?? string.Empty,
                row.TopicId,
                row.Summary,
                centroid?.ChunkCount ?? 0,
                ToTime(row.UpdatedAtMs),
                centroid?.Vector));
        }

        var notes = new List<GraphNote>(noteRows.Count);
        foreach (var row in noteRows)
        {
            notes.Add(new GraphNote(
                row.Id,
                row.Title ?? string.Empty,
                row.Category ?? string.Empty,
                row.TopicId,
                ParseDocumentIds(row.SourceDocumentIds),
                ToTime(row.UpdatedAtMs)));
        }

        var topics = topicRows
            .Select(row => new TopicRef(row.Id, row.Name ?? string.Empty))
            .ToList();

        var totalDocuments = totals.Count == 0 ? documents.Count : totals[0].Documents;
        var totalNotes = totals.Count == 0 ? notes.Count : totals[0].Notes;

        return new KnowledgeGraphRawData(true, documents, notes, topics, totalDocuments, totalNotes, activeIndexId);
    }

    /// <summary>
    /// 读取向量重心。
    ///
    /// <para>
    /// 任何失败（pgvector 版本不支持向量聚合、索引正在重建、维度不一致）都只让"相似边"消失，
    /// 不影响节点与引用边：图谱的主要价值在结构与引用，相似边是加分项。
    /// </para>
    /// </summary>
    /// <param name="knowledgeBaseId">知识库 ID。</param>
    /// <param name="activeIndexId">活动索引；为空时直接返回空字典。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>资料 ID → 重心。</returns>
    private async Task<Dictionary<Guid, Centroid>> LoadCentroidsAsync(
        Guid knowledgeBaseId,
        Guid? activeIndexId,
        CancellationToken cancellationToken)
    {
        if (activeIndexId is not { } indexId) return [];

        try
        {
            var rows = await database.Ado.SqlQueryAsync<CentroidRow>(
                CentroidSql,
                new SugarParameter("@indexId", indexId),
                new SugarParameter("@kb", knowledgeBaseId)).ConfigureAwait(false);

            var result = new Dictionary<Guid, Centroid>(rows.Count);
            foreach (var row in rows)
            {
                if (ParseVector(row.Centroid) is not { Length: > 0 } vector) continue;
                result[row.DocumentId] = new Centroid(GraphVectors.Normalize(vector), row.ChunkCount);
            }

            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // 宁可没有相似边，也不要让整个图谱 500。
            return [];
        }
    }

    /// <summary>把 pgvector 的文本形式 <c>[0.1,0.2,…]</c> 解析成数组；格式不符返回 null。</summary>
    /// <param name="text">向量文本。</param>
    /// <returns>向量；无法解析返回 null。</returns>
    private static float[]? ParseVector(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var trimmed = text.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '[' || trimmed[^1] != ']') return null;

        var parts = trimmed[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var values = new float[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            if (!float.TryParse(parts[index], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return null;
            values[index] = value;
        }

        return values;
    }

    /// <summary>解析 <c>kb_notes.source_document_ids</c>（空格分隔的 <c>guid:N</c>）。</summary>
    /// <param name="text">原始文本。</param>
    /// <returns>资料 ID 列表；无法解析的片段被跳过。</returns>
    private static IReadOnlyList<Guid> ParseDocumentIds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var ids = new List<Guid>();
        foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = token.IndexOf(':');
            var raw = colon < 0 ? token : token[..colon];
            if (Guid.TryParse(raw, out var id)) ids.Add(id);
        }

        return ids;
    }

    /// <summary>epoch 毫秒 → 时间；非法值回落到当前时间，避免一条脏数据打乱排序。</summary>
    /// <param name="milliseconds">epoch 毫秒。</param>
    /// <returns>时间。</returns>
    private static DateTimeOffset ToTime(long milliseconds) =>
        milliseconds <= 0 ? DateTimeOffset.MinValue : DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);

    /// <summary>一份资料的向量重心。</summary>
    /// <param name="Vector">已归一化的重心。</param>
    /// <param name="ChunkCount">切片数。</param>
    private sealed record Centroid(float[] Vector, int ChunkCount);

    /// <summary>总数行。</summary>
    private sealed class TotalsRow
    {
        /// <summary>Ready 资料数。</summary>
        public int Documents { get; set; }

        /// <summary>笔记数。</summary>
        public int Notes { get; set; }
    }

    /// <summary>资料行。</summary>
    private sealed class DocumentRow
    {
        /// <summary>资料 ID。</summary>
        public Guid Id { get; set; }

        /// <summary>文件名。</summary>
        public string? FileName { get; set; }

        /// <summary>所属专题。</summary>
        public Guid? TopicId { get; set; }

        /// <summary>摘要。</summary>
        public string? Summary { get; set; }

        /// <summary>更新时间，epoch 毫秒。</summary>
        public long UpdatedAtMs { get; set; }
    }

    /// <summary>笔记行。</summary>
    private sealed class NoteRow
    {
        /// <summary>笔记 ID。</summary>
        public Guid Id { get; set; }

        /// <summary>标题。</summary>
        public string? Title { get; set; }

        /// <summary>分类。</summary>
        public string? Category { get; set; }

        /// <summary>所属专题。</summary>
        public Guid? TopicId { get; set; }

        /// <summary>引用资料 ID 文本。</summary>
        public string? SourceDocumentIds { get; set; }

        /// <summary>更新时间，epoch 毫秒。</summary>
        public long UpdatedAtMs { get; set; }
    }

    /// <summary>专题行。</summary>
    private sealed class TopicRow
    {
        /// <summary>专题 ID。</summary>
        public Guid Id { get; set; }

        /// <summary>名称。</summary>
        public string? Name { get; set; }
    }

    /// <summary>活动索引行。</summary>
    private sealed class ActiveIndexRow
    {
        /// <summary>索引 ID。</summary>
        public Guid IndexId { get; set; }
    }

    /// <summary>重心行。</summary>
    private sealed class CentroidRow
    {
        /// <summary>资料 ID。</summary>
        public Guid DocumentId { get; set; }

        /// <summary>重心向量文本。</summary>
        public string? Centroid { get; set; }

        /// <summary>切片数。</summary>
        public int ChunkCount { get; set; }
    }
}
