using System.Runtime.CompilerServices;
using MyFirstMafAgent.Api.Agents;
using MyFirstMafAgent.Api.Agents.Tooling;
using MyFirstMafAgent.Api.Application.Knowledge;
using MyFirstMafAgent.Api.Application.Settings;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Domain.Settings;
using MyFirstMafAgent.Api.Models;
using MyFirstMafAgent.Api.Persistence;

namespace MyFirstMafAgent.Api.Chats;

/// <summary>
/// 流式问答的一段增量或终态信息。
///
/// <para>
/// 只做「文本增量 + 收尾元数据」两种事件：引用与检索诊断必须在正文之后一次性给出，
/// 因为它们要等检索完成、且前端要先有完整答案才能把引用挂到段落上。
/// </para>
/// </summary>
/// <param name="Text">增量文本；终态事件为完整答案。</param>
/// <param name="IsFinal">是否为最后一帧。</param>
public sealed record ChatStreamEvent(string Text, bool IsFinal);

/// <summary>
/// 流式问答：检索 → 逐块生成 → 收尾。
///
/// <para>
/// <b>工具模式不流式</b>：function calling 必须先拿到完整的工具调用请求，执行工具、
/// 回填结果，再发起下一次模型调用；中间过程没有可展示的正文。此时退化为「整段返回后一次性吐出」，
/// 行为与原来的非流式接口一致，不会出现「有工具时反而更慢却什么也看不到」的错觉。
/// </para>
/// </summary>
public sealed class KnowledgeChatStreamingService(
    KnowledgeChatStore store,
    KnowledgeSearchService search,
    ToolCallingAgent agent,
    AgentPreferenceProvider preferences,
    ChatStreamingClient streamingClient)
{
    /// <summary>
    /// 生成流式回答。调用方负责先校验会话归属。
    /// </summary>
    /// <param name="knowledgeBaseId">知识库。</param>
    /// <param name="sessionId">会话。</param>
    /// <param name="message">用户本轮问题（已 Trim）。</param>
    /// <param name="enableToolCalling">本次覆盖的工具开关；null 沿用设置页。</param>
    /// <param name="enableWebSearch">本次覆盖的联网开关；null 沿用设置页。</param>
    /// <param name="enableFileAccess">本次覆盖的文件访问开关；null 沿用设置页。</param>
    /// <param name="cancellationToken">取消标记（用户点「停止生成」）。</param>
    /// <returns>增量文本序列。</returns>
    public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
        Guid knowledgeBaseId,
        Guid sessionId,
        string message,
        bool? enableToolCalling,
        bool? enableWebSearch,
        bool? enableFileAccess,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var userPreferences = (await preferences.GetAsync(cancellationToken))
            .WithOverrides(enableToolCalling, enableWebSearch, enableFileAccess);
        var instructions = ToolCallingAgent.BuildInstructions(userPreferences);
        var history = await store.ListRecentSessionMessagesAsync(sessionId, knowledgeBaseId, 30, cancellationToken);
        var retrieval = await search.SearchWithDiagnosticsAsync(message, knowledgeBaseId, 5, cancellationToken);
        var referenceNote = KnowledgeChatService.BuildReferenceNote(retrieval);
        var systemPrompt = ToolCallingAgent.BuildSystemPrompt(retrieval.Chunks, instructions, referenceNote);

        var tools = await agent.GetToolsAsync(knowledgeBaseId, userPreferences, cancellationToken);
        if (tools.Count > 0)
        {
            // 有工具可用：走完整工具循环，拿最终文本一次性返回。
            var answer = await agent.AskAsync(
                message, knowledgeBaseId, retrieval.Chunks, history, cancellationToken, userPreferences, referenceNote);
            yield return new ChatStreamEvent(answer.Text, IsFinal: true);
            await PersistAsync(sessionId, knowledgeBaseId, message, answer.Text, retrieval, answer, cancellationToken);
            yield break;
        }

        var settings = agent.SelectedModel;
        var buffer = new System.Text.StringBuilder();
        var streaming = streamingClient.StreamAsync(
            settings, instructions, BuildPlainPrompt(systemPrompt, message), cancellationToken);

        await foreach (var chunk in streaming.WithCancellation(cancellationToken))
        {
            buffer.Append(chunk);
            yield return new ChatStreamEvent(chunk, IsFinal: false);
        }

        var text = buffer.Length > 0 ? buffer.ToString() : "模型没有返回文本内容。";
        yield return new ChatStreamEvent(text, IsFinal: true);
        await PersistAsync(sessionId, knowledgeBaseId, message, text, retrieval, null, cancellationToken);

        // 取消时不落库：用户按了「停止生成」，把半句话写进历史只会让下一次打开困惑。
    }

    /// <summary>与非流式问答共用同一条落库路径，保证历史里的引用与诊断字段完整。</summary>
    private async Task PersistAsync(
        Guid sessionId,
        Guid knowledgeBaseId,
        string message,
        string answer,
        KnowledgeRetrievalResult retrieval,
        AgentAnswer? toolAnswer,
        CancellationToken cancellationToken)
    {
        var citations = KnowledgeChatJson.FromChunks(retrieval.Chunks);
        var retrievalInfo = new KnowledgeChatRetrieval(
            retrieval.IndexId,
            retrieval.EmbeddingSpecName,
            retrieval.Warning,
            retrieval.IndexId is null,
            retrieval.Strategy,
            retrieval.Abstained,
            retrieval.TopScore);
        var answerMeta = new KnowledgeChatAnswerMeta(retrievalInfo, toolAnswer?.ToolCalls, toolAnswer?.Sources);
        await store.AddSessionExchangeAsync(
            sessionId, knowledgeBaseId, message, answer, citations, answerMeta, cancellationToken);
    }

    /// <summary>与非流式接口完全一致的提示词拼装，避免两条链路给出不同答案。</summary>
    private static string BuildPlainPrompt(string systemPrompt, string message) =>
        $"{systemPrompt}\n\n用户本轮问题：\n{message}";
}
