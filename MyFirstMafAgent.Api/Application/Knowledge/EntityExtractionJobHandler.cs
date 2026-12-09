using System.Text.Json;
using MyFirstMafAgent.Api.Application.Jobs;
using MyFirstMafAgent.Api.Domain.Jobs;
using MyFirstMafAgent.Api.Domain.Knowledge;

namespace MyFirstMafAgent.Api.Application.Knowledge;

/// <summary>
/// 概念实体抽取任务（<c>entity.extract</c>）。
///
/// <para>
/// 一个任务处理一份资料：调模型是慢操作（几秒到几十秒），把所有资料塞进一个任务
/// 会让任务中心的进度条长时间停在 50% 而且取消不干净。
/// </para>
///
/// <para>
/// 幂等键由调用方拼成 <c>entity.extract:{documentId}:{contentVersion}</c>，
/// 所以"资料重新解析后需要重新抽取"与"重复点击不要重复抽取"这两件事都由键自然实现。
/// </para>
/// </summary>
public sealed class EntityExtractionJobHandler(
    EntityExtractionService extraction,
    ILogger<EntityExtractionJobHandler> logger) : IJobHandler
{
    public string Type => JobTypes.EntityExtract;

    public async Task<string?> ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        if (!TryReadDocumentId(context.Job.Payload, out var documentId))
            throw JobExecutionException.NotRetryable("任务参数缺少有效的 documentId。");

        await context.ReportProgressAsync(5, "准备切片", cancellationToken);

        EntityExtractionOutcome outcome;
        try
        {
            outcome = await extraction.ExtractAsync(documentId, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            // 资料没解析完 / 模型没配置：重试也没用，交给用户处理。
            throw JobExecutionException.NotRetryable(exception.Message);
        }

        await context.ReportProgressAsync(100, "完成", cancellationToken);

        logger.LogInformation(
            "Entity extraction job {JobId} finished for {DocumentId}: {Created} new, {Linked} linked",
            context.Job.Id,
            documentId,
            outcome.Created,
            outcome.Linked);

        return JsonSerializer.Serialize(new
        {
            documentId,
            created = outcome.Created,
            linked = outcome.Linked,
            skippedBlocked = outcome.SkippedBlocked,
            skippedLimit = outcome.SkippedLimit,
            chunks = outcome.Chunks,
        });
    }

    /// <summary>从任务参数里读资料 ID。</summary>
    /// <param name="payload">任务参数 JSON。</param>
    /// <param name="documentId">解析出的资料 ID。</param>
    /// <returns>是否读到合法 ID。</returns>
    private static bool TryReadDocumentId(string? payload, out Guid documentId)
    {
        documentId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(payload)) return false;

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (!document.RootElement.TryGetProperty("documentId", out var element)) return false;
            if (element.ValueKind != JsonValueKind.String) return false;
            if (!Guid.TryParse(element.GetString(), out var parsed) || parsed == Guid.Empty) return false;

            documentId = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
