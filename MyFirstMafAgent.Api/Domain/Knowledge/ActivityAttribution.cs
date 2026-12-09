using System.Text.Json;

namespace MyFirstMafAgent.Api.Domain.Knowledge;

/// <summary>
/// 把原始记录归属到专题的规则。
///
/// <para>
/// 放在领域层而不是持久化层：这两条规则（笔记的引用兜底、提问按答案引用投票）是业务判断，
/// 一旦写进 store 就只能靠"连上真库跑一遍"验证，而它们恰恰是最容易出错、也最难在生产上察觉的部分。
/// </para>
/// <para>
/// 归属永远是<b>尽力而为</b>：拿不准就返回 <c>null</c>，由报告如实计入「未归类」。
/// 强行猜一个专题会让「近 30 天在学什么」变成编造。
/// </para>
/// </summary>
public static class ActivityAttribution
{
    /// <summary>
    /// 笔记没归专题时，用它的引用资料兜底判断归属。
    /// </summary>
    /// <param name="sourceDocumentIds">空格分隔的 <c>guid:N</c> 文本（见 <c>kb_notes.source_document_ids</c>）。</param>
    /// <param name="documentTopics">资料 → 专题映射。</param>
    /// <returns>第一个能解析出专题的引用资料所属专题；无法判断返回 <c>null</c>。</returns>
    /// <remarks>
    /// 只取第一个：一篇笔记可能同时引用多个专题的资料，把它同时算进两边会让每个专题的得分都被虚高，
    /// 而"多归属"在统计上无法表达（占比之和会超过 100%）。
    /// </remarks>
    public static Guid? ResolveSourceTopic(
        string? sourceDocumentIds,
        IReadOnlyDictionary<Guid, Guid?> documentTopics)
    {
        if (string.IsNullOrWhiteSpace(sourceDocumentIds)) return null;

        foreach (var token in sourceDocumentIds.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = token.IndexOf(':');
            var raw = colon < 0 ? token : token[..colon];
            if (!Guid.TryParse(raw, out var documentId)) continue;
            if (documentTopics.TryGetValue(documentId, out var topicId) && topicId is { } value) return value;
        }

        return null;
    }

    /// <summary>
    /// 按答案引用反查提问的专题：取被引用资料里出现次数最多的专题。
    /// </summary>
    /// <param name="citations">引用 JSON 文本（<c>KnowledgeChatCitation</c> 数组）。</param>
    /// <param name="documentTopics">资料 → 专题映射。</param>
    /// <returns>出现次数最多的专题；无法判断返回 <c>null</c>。</returns>
    /// <remarks>
    /// 引用是历史数据，可能为空、格式不合法或指向已删除的资料，一切异常都按「未归类」处理：
    /// 一条脏数据不应该让整个统计接口 500。
    /// </remarks>
    public static Guid? ResolveCitationTopic(
        string? citations,
        IReadOnlyDictionary<Guid, Guid?> documentTopics)
    {
        if (string.IsNullOrWhiteSpace(citations)) return null;

        List<Guid> documentIds;
        try
        {
            using var document = JsonDocument.Parse(citations);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;

            documentIds = [];
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("documentId", out var property)) continue;
                if (property.ValueKind != JsonValueKind.String) continue;
                if (Guid.TryParse(property.GetString(), out var id)) documentIds.Add(id);
            }
        }
        catch (JsonException)
        {
            return null;
        }

        var votes = new Dictionary<Guid, int>();
        foreach (var documentId in documentIds)
        {
            if (!documentTopics.TryGetValue(documentId, out var topicId) || topicId is not { } value) continue;
            votes[value] = votes.TryGetValue(value, out var count) ? count + 1 : 1;
        }

        if (votes.Count == 0) return null;
        // 平票时取 ID 较小的那个：同一份数据每次跑出同样的结论，才谈得上"可解释"。
        return votes
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .Select(pair => (Guid?)pair.Key)
            .First();
    }
}
