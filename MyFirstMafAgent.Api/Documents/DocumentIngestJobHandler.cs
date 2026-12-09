using System.Text.Json;
using System.Text.Json.Nodes;
using MyFirstMafAgent.Api.Application.Jobs;
using MyFirstMafAgent.Api.Domain.Jobs;
using MyFirstMafAgent.Api.Persistence;

namespace MyFirstMafAgent.Api.Documents;

/// <summary>
/// 资料解析任务：把 <c>document.ingest</c> 任务接到既有的摄取用例上。
///
/// <para>
/// 四条不变量：
/// </para>
/// <list type="bullet">
///   <item><description>
///     <b>先抢占再解析</b>：用 <c>Queued → Processing</c> 的条件更新抢占资料。
///     抢不到说明别人已经在做（或已完成），本次直接结束——重复投递是安全的。
///   </description></item>
///   <item><description>
///     <b>进度由解析方回调</b>：解析过程自己上报进度，处理器<b>不</b>在解析期间查库。
///     两者跑在同一个执行上下文里，会共用同一条 SqlSugar 连接，正好撞上
///     <c>PublishChunksAsync</c> 的发布事务（见 <see cref="DocumentProgressReporter"/>）。
///   </description></item>
///   <item><description>
///     <b>失败要可重试</b>：解析失败时把资料放回 <c>Queued</c> 再抛
///     <see cref="JobExecutionException"/>，重试才有东西可抢；否则第二次一定"状态不对"而立即失败。
///   </description></item>
///   <item><description>
///     <b>异常退出也不能把资料留在 <c>Processing</c></b>：一旦留在处理中，后续每次重试都只会读到
///     “处理中，无需重复解析”并当成功结束，任务显示失败而资料永远卡住。
///   </description></item>
/// </list>
/// </summary>
public sealed class DocumentIngestJobHandler(
    KnowledgeBaseStore store,
    KnowledgeIngestionService ingestion,
    ILogger<DocumentIngestJobHandler> logger) : IJobHandler
{
    private const string FailedStatus = "Failed";

    private const string ReadyStatus = "Ready";

    public string Type => JobTypes.DocumentIngest;

    public async Task<string?> ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        if (!TryReadDocumentId(context.Job.Payload, out var documentId))
            throw JobExecutionException.NotRetryable("任务参数缺少有效的 documentId。");

        var queued = await store.TryClaimDocumentAsync(documentId, cancellationToken);
        if (queued is null)
        {
            // 幂等出口：已被别人处理、已完成、或者已被删除，都不该算失败。
            var existing = await store.GetDocumentAsync(documentId, cancellationToken);
            if (existing is null)
                throw JobExecutionException.NotRetryable($"资料不存在：{documentId:D}");

            // 资料停在 Failed，说明是用户在任务中心点了"重跑"。
            // 只把任务重新排队而不动资料的话，重跑会立刻读到 Failed 然后"成功但什么都没做"，
            // 所以这里顺手把资料也放回队列，让"重跑任务"和"重新解析资料"是同一件事。
            if (string.Equals(existing.Status, FailedStatus, StringComparison.Ordinal))
            {
                await store.ResetDocumentToQueuedAsync(documentId, cancellationToken);
                queued = await store.TryClaimDocumentAsync(documentId, cancellationToken);
            }

            if (queued is null)
            {
                logger.LogInformation(
                    "Document {DocumentId} is {Status}; skipping ingestion for job {JobId}",
                    documentId, existing.Status, context.Job.Id);

                return $"资料状态为 {existing.Status}，无需重复解析。";
            }
        }

        try
        {
            await context.ReportProgressAsync(1, "开始解析", cancellationToken);

            // 进度由解析方回调上报。
            // 不要在这里轮询资料表：轮询与解析跑在同一个 SqlSugar 执行上下文里，会用同一条
            // Npgsql 连接，正好和 PublishChunksAsync 的写入事务撞在一起。
            await ingestion.ProcessAsync(
                queued,
                cancellationToken,
                (progress, stage, token) => context.ReportProgressAsync(progress, stage, token));

            var after = await store.GetDocumentAsync(documentId, cancellationToken);
            if (after is null)
                return "资料在解析过程中被删除。";

            // 解析没有推进到 Ready（既可能是解析失败，也可能是连失败状态都没能写回），
            // 一律按失败上报；否则任务会“成功”，而资料永远停在 Processing。
            if (!string.Equals(after.Status, ReadyStatus, StringComparison.Ordinal))
                throw new JobExecutionException(after.Error ?? $"资料解析未完成（当前状态：{after.Status}）。");

            return JsonSerializer.Serialize(new
            {
                documentId,
                status = after.Status,
                chunkCount = after.ChunkCount
            });
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // 不是用户取消（典型是下游超时）：当作可重试失败，但资料同样不能停在 Processing。
            await ReleaseAsync(documentId, ShouldRequeue(context.Job, exception), "解析被中断（超时或下游取消）。");
            throw;   // 内部超时之类，照常交给调度器判定
        }
        catch (OperationCanceledException)
        {
            // 被取消：解析已经不做了，资料不能永远停在"处理中"。
            // 标成 Failed 而不是 Queued，是因为补投器看到 Queued 会自动重新排任务，
            // 那等于把用户的取消当没发生。
            await ReleaseAsync(documentId, requeue: false, "任务已被取消。");
            throw;
        }
        catch (Exception exception)
        {
            // 进度上报、数据库故障、解析链路里的未预期异常都会走到这里。
            // 必须先把资料从 Processing 里放出来，否则后续重试只会读到
            // “资料状态为 Processing，无需重复解析”，任务失败而资料永远卡住。
            await ReleaseAsync(documentId, ShouldRequeue(context.Job, exception), DescribeFailure(exception));
            throw;
        }
    }

    /// <summary>
    /// 这次失败后调度器是否还会再跑一次；决定资料是退回队列还是落 <c>Failed</c>。
    ///
    /// <para>
    /// 必须与调度器的判定一致（同一套 <see cref="JobRetryPolicy"/>）：如果任务已经不会重试，
    /// 还把资料退回 <c>Queued</c>，补投器会立刻重新武装这个已结束的任务，变成无限重试。
    /// </para>
    /// </summary>
    /// <param name="job">当前任务快照（<c>Attempts</c> 已包含本次尝试）。</param>
    /// <param name="exception">逃出处理器的异常。</param>
    internal static bool ShouldRequeue(JobRecord job, Exception exception) =>
        JobRetryPolicy.ShouldRetry(
            job.Attempts,
            job.MaxAttempts,
            exception is JobExecutionException { Fatal: true });

    /// <summary>
    /// 任务异常退出时释放资料：还能重试就放回 <c>Queued</c>，次数用尽/不可重试就落 <c>Failed</c>。
    ///
    /// <para>
    /// 只在资料仍是 <c>Processing</c>/<c>Failed</c> 时生效。解析可能已经成功（异常发生在成功后的读取），
    /// 此时把它退回队列会让补投器再解析一遍同一篇资料。释放本身失败也不能掩盖原始异常。
    /// </para>
    /// </summary>
    private async Task ReleaseAsync(Guid documentId, bool requeue, string reason)
    {
        try
        {
            await store.ReleaseDocumentAfterJobFailureAsync(documentId, requeue, reason, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Failed to release document {DocumentId} after an ingestion job error", documentId);
        }
    }

    /// <summary>失败原因：可读的业务失败直接用消息，未预期异常附上类型名，方便定位是哪一层出的问题。</summary>
    private static string DescribeFailure(Exception exception) =>
        exception is JobExecutionException jobException
            ? jobException.Message
            : $"{exception.GetType().Name}: {exception.Message}";

    private static bool TryReadDocumentId(string? payload, out Guid documentId)
    {
        documentId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(payload)) return false;

        try
        {
            var node = JsonNode.Parse(payload);
            var value = node?["documentId"]?.GetValue<string>();
            return Guid.TryParse(value, out documentId) && documentId != Guid.Empty;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>
/// 资料解析任务的「补投器」：从 <c>kb_documents.status = Queued</c> 推导出任务。
///
/// <para>
/// 这样做而不是在"上传接口里顺手入队"，是为了让任务只可能有一个来源：
/// 上传时入队漏了、进程崩了、插件直接写库了，都靠下一轮补投自动补齐；
/// 重复补投被幂等键（<c>document.ingest:{documentId}</c>）挡住，不会重复解析。
/// </para>
/// </summary>
public sealed class DocumentIngestJobFeeder(
    KnowledgeBaseStore store,
    IJobQueue queue,
    Microsoft.Extensions.Options.IOptions<JobOptions> options,
    ILogger<DocumentIngestJobFeeder> logger) : IJobFeeder
{
    /// <summary>每轮最多补投多少条：避免积压很多时一次性把队列塞满。</summary>
    private const int BatchSize = 50;

    public async Task<int> FeedAsync(CancellationToken cancellationToken)
    {
        // 排队上限：异常循环（或用户一次性倒入几千篇）不该把库和内存一起拖垮。
        var counts = await queue.CountAsync(cancellationToken);
        if (counts.Queued >= options.Value.MaxQueuedJobs) return 0;

        var pending = await store.ListQueuedDocumentIdsAsync(BatchSize, cancellationToken);
        if (pending.Count == 0) return 0;

        var created = 0;
        foreach (var entry in pending)
        {
            var payload = JsonSerializer.Serialize(new { documentId = entry.DocumentId });

            var job = await queue.EnqueueAsync(
                new EnqueueJobCommand(
                    JobTypes.DocumentIngest,
                    payload,
                    JobPriorities.High,
                    entry.KnowledgeBaseId,
                    entry.DocumentId,
                    IdempotencyKey: $"{JobTypes.DocumentIngest}:{entry.DocumentId:D}"),
                cancellationToken);

            if (!job.IsTerminal)
            {
                // Attempts == 0 说明是本次新建的；已在排队/运行的任务不重复计数。
                if (job.Attempts == 0 && job.Status == JobStatuses.Queued) created++;
                continue;
            }

            // 幂等键命中了已结束的旧任务。这里有两种完全相反的用户意图，必须区分：
            //
            // 1) 任务结束<b>之后</b>资料又被重新排队（用户点了“重新解析”、或上传了新版本）
            //    —— 说明用户想要它再跑一次，把旧任务重新武装。
            // 2) 资料在任务结束<b>之前</b>就是排队状态（典型：用户取消了任务）
            //    —— 说明用户不想让它跑，此时若自动重新武装，取消就等于没取消。
            if (entry.UpdatedAt > (job.CompletedAt ?? DateTimeOffset.MinValue))
            {
                if (await queue.RetryAsync(job.Id, cancellationToken) is not null) created++;
            }
            else if (job.Status == JobStatuses.Cancelled)
            {
                await store.SetDocumentStatusAsync(
                    entry.DocumentId, "Failed", "任务已被取消。", cancellationToken);
            }
            else
            {
                // 兜底：任务已结束但资料仍排队（例如旧版本升级上来的数据），让它再跑一次。
                if (await queue.RetryAsync(job.Id, cancellationToken) is not null) created++;
            }
        }

        if (created > 0)
            logger.LogInformation("Enqueued {Count} document ingestion job(s)", created);

        return created;
    }
}
