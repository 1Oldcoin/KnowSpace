using System.Text;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Models;

namespace MyFirstMafAgent.Api.Application.Knowledge;

/// <summary>一次抽取的结果。</summary>
/// <param name="DocumentId">资料 ID。</param>
/// <param name="Created">新建实体数。</param>
/// <param name="Linked">命中已有实体数。</param>
/// <param name="SkippedBlocked">被用户屏蔽而跳过的候选数。</param>
/// <param name="SkippedLimit">超出上限而丢弃的候选数。</param>
/// <param name="Chunks">参与抽取的切片数。</param>
public sealed record EntityExtractionOutcome(
    Guid DocumentId,
    int Created,
    int Linked,
    int SkippedBlocked,
    int SkippedLimit,
    int Chunks)
{
    /// <summary>本次一共落到实体上的条目数。</summary>
    public int Total => Created + Linked;
}

/// <summary>
/// 概念实体抽取（N5）：把一份资料的切片交给模型，抽出名词，落成实体与提及。
///
/// <para>
/// <b>模型只负责"这段文字里提到了哪些概念"</b>：出现次数、重要度、实体之间的关系
/// 全部由计数得出。这样"图上说这两个概念经常一起出现"永远可以回溯到具体哪几份资料。
/// </para>
///
/// <para>
/// <b>模型不可用时明确失败</b>（<see cref="InvalidOperationException"/>），而不是返回空结果——
/// 返回空结果会让用户以为"这篇文章里没有概念"，而真相是"根本没跑"。
/// </para>
/// </summary>
public sealed class EntityExtractionService(
    OpenAiCompatibleModelClient modelClient,
    IEntityRepository repository,
    IDocumentIndexSource documents,
    ILogger<EntityExtractionService>? logger = null)
{
    /// <summary>系统提示词。要点：只输出 JSON、只抽名词、别抽泛词、给证据片段。</summary>
    private const string SystemPrompt = """
        你是知识库的概念抽取器。用户会给你一篇资料的一段正文，你要抽出其中值得建索引的概念名。

        规则：
        1. 只输出一个 JSON 数组，不要输出解释文字，不要输出 Markdown 代码围栏。
        2. 只抽**名词性概念**：技术、工具、库、框架、协议、算法、学科、方法论、产品、组织、人物、明确术语。
        3. 不要抽：
           - 泛词与虚词（"问题""方法""内容""部分""情况""使用""需要""进行"）；
           - 代词、时间词、数量词；
           - 整句、整段、超过 20 个字的描述；
           - 文档自身的结构词（"目录""前言""参考文献""附录"）。
        4. 同一个概念只输出一次。有多种写法的，把其他写法放进 aliases。
        5. 名字用资料里的原始写法（保留大小写），不要翻译、不要扩展缩写。
        6. snippet 给一句包含该概念的原文片段（不超过 60 字），用于人工核对。
        7. 一段文字里通常 3~12 个概念。宁少勿滥：抽错了用户要手动删，抽少了只是少一条线。
        8. 如果这段文字确实没有可抽取的概念（纯数字表格、纯代码、目录），就输出 []。

        JSON 数组元素结构：
        {
          "name": "pgvector",
          "kind": "technology",
          "aliases": ["PG Vector"],
          "snippet": "使用 pgvector 的 HNSW 索引做向量检索"
        }

        kind 只能是：concept / technology / person / organization / other
        """;

    /// <summary>
    /// 抽取一份资料的概念实体，并用结果替换它原有的提及。
    /// </summary>
    /// <param name="documentId">资料 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>抽取结果。</returns>
    /// <exception cref="InvalidOperationException">资料没有可抽取的内容，或模型不可用。</exception>
    public async Task<EntityExtractionOutcome> ExtractAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var published = await documents.GetPublishedDocumentAsync(documentId, cancellationToken)
            ?? throw new InvalidOperationException("资料不存在或还没有解析完成。");

        var chunks = await documents.GetPublishedChunksAsync(documentId, cancellationToken);
        if (chunks.Count == 0)
            throw new InvalidOperationException("这份资料还没有可用的切片，无法抽取概念。");

        // 分批喂：一次 6 个切片。切片太多会把上下文挤满，模型反而开始漏抽。
        var perChunkCandidates = new List<ChunkCandidates>(chunks.Count);
        foreach (var batch in Batch(chunks, EntityLimits.MaxChunksPerCall))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var prompt = BuildPrompt(published.FileName, batch);
            var raw = await modelClient.CompleteChatAsync(SystemPrompt, prompt, cancellationToken);
            var candidates = EntityExtractionParser.Parse(raw);

            if (candidates.Count == 0)
            {
                // 单批抽不到很正常（目录、代码块），不当失败；但记一条便于排查。
                logger?.LogDebug(
                    "Entity extraction returned no candidates for document {DocumentId} chunk batch starting at {ChunkIndex}",
                    documentId,
                    batch[0].ChunkIndex);
            }

            foreach (var chunk in batch)
            {
                // 模型是整批回答的，无法精确到"哪个候选来自哪个切片"，
                // 所以把这一批的候选都算在批内每个切片上——聚合时按切片去重，不会重复计数。
                perChunkCandidates.Add(new ChunkCandidates(chunk.ChunkIndex, candidates));
            }
        }

        var existing = await repository.ListAsync(published.KnowledgeBaseId, includeInactive: true, cancellationToken);
        var directory = new EntityDirectory(existing);
        var aggregation = EntityMentionAggregator.Aggregate(perChunkCandidates, directory);

        var write = await repository.ReplaceDocumentMentionsAsync(
            published.KnowledgeBaseId,
            documentId,
            aggregation.Hits,
            cancellationToken);

        await repository.MarkExtractedAsync(documentId, published.ContentVersion, write.Created + write.Linked, cancellationToken);

        logger?.LogInformation(
            "Entity extraction for {DocumentId} ({FileName}): {Created} new, {Linked} linked, {Blocked} blocked, {Chunks} chunk(s)",
            documentId,
            published.FileName,
            write.Created,
            write.Linked,
            aggregation.SkippedBlocked,
            chunks.Count);

        return new EntityExtractionOutcome(
            documentId,
            write.Created,
            write.Linked,
            aggregation.SkippedBlocked,
            aggregation.SkippedLimit,
            chunks.Count);
    }

    /// <summary>把切片按批切开。</summary>
    /// <param name="chunks">切片。</param>
    /// <param name="size">每批数量。</param>
    /// <returns>批次。</returns>
    private static IEnumerable<IReadOnlyList<IndexSourceChunk>> Batch(
        IReadOnlyList<IndexSourceChunk> chunks,
        int size)
    {
        for (var index = 0; index < chunks.Count; index += size)
        {
            yield return chunks.Skip(index).Take(size).ToList();
        }
    }

    /// <summary>构造一批切片的提示词。带文件名是给模型一点上下文（技术文档 vs 笔记）。</summary>
    /// <param name="fileName">文件名。</param>
    /// <param name="batch">本批切片。</param>
    /// <returns>用户提示词。</returns>
    private static string BuildPrompt(string fileName, IReadOnlyList<IndexSourceChunk> batch)
    {
        var builder = new StringBuilder(2048);
        builder.AppendLine($"资料文件名：{fileName}");
        builder.AppendLine();

        foreach (var chunk in batch)
        {
            builder.AppendLine($"--- 片段 {chunk.ChunkIndex + 1} ---");
            // 单个切片可能很长，截断到 4000 字符：再长的切片模型也只会抽前面的概念。
            var content = chunk.Content.Length <= 4000 ? chunk.Content : chunk.Content[..4000] + "…";
            builder.AppendLine(content);
            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }
}
