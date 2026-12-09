using MyFirstMafAgent.Api.Application.Jobs;
using MyFirstMafAgent.Api.Domain.Jobs;
using MyFirstMafAgent.Api.Documents;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 资料解析任务「失败后资料去哪」的回归测试。
///
/// <para>
/// 背景（真实故障）：处理器抛出的异常一旦绕过解析链路的失败写回，资料就停在
/// <c>Processing</c>；后续每次重试都读到“处理中，无需重复解析”并当成功结束，
/// 任务显示失败而资料再也不会被处理。
/// 现在所有异常出口都会调用 <c>ReleaseDocumentAfterJobFailureAsync</c>，
/// 退回队列还是落 <c>Failed</c> 取决于这里测的判定。
/// </para>
///
/// <para>
/// 判定必须与调度器一致：任务已经不会重试时仍把资料退回 <c>Queued</c>，
/// 补投器会立刻重新武装已结束的任务，变成无限重试。
/// </para>
/// </summary>
public sealed class DocumentIngestJobHandlerTests
{
    [Theory]
    [InlineData(1, 3, true)]
    [InlineData(2, 3, true)]
    [InlineData(3, 3, false)]
    public void Requeue_while_the_scheduler_would_retry(int attempts, int maxAttempts, bool expected)
    {
        var job = Job(attempts, maxAttempts);

        Assert.Equal(expected, DocumentIngestJobHandler.ShouldRequeue(job, new InvalidOperationException("boom")));
    }

    [Fact]
    public void Non_retryable_failures_leave_the_document_failed()
    {
        // 例如“任务参数缺少 documentId”“资料不存在”：重试没有意义，
        // 资料若被退回队列，补投器会把已经判死的任务重新拉起来。
        var job = Job(attempts: 1, maxAttempts: 3);

        var fatal = JobExecutionException.NotRetryable("资料不存在");

        Assert.False(DocumentIngestJobHandler.ShouldRequeue(job, fatal));
    }

    [Fact]
    public void Findings_that_are_not_job_failures_do_not_silently_become_retryable_forever()
    {
        // 未知异常按可重试处理（与调度器一致），但次数用尽后必须停止。
        var exception = new ArgumentOutOfRangeException("index");

        Assert.True(DocumentIngestJobHandler.ShouldRequeue(Job(attempts: 1, maxAttempts: 2), exception));
        Assert.False(DocumentIngestJobHandler.ShouldRequeue(Job(attempts: 2, maxAttempts: 2), exception));
    }

    private static JobRecord Job(int attempts, int maxAttempts) => new(
        Id: "job_test",
        Type: JobTypes.DocumentIngest,
        Status: JobStatuses.Running,
        Priority: JobPriorities.High,
        Attempts: attempts,
        MaxAttempts: maxAttempts,
        Payload: "{\"documentId\":\"214f24c1-a61c-4cc4-8720-48c7c827911d\"}",
        Result: null,
        Progress: 0,
        ProgressMessage: null,
        LastError: null,
        WorkerId: "w_test",
        IdempotencyKey: "document.ingest:214f24c1-a61c-4cc4-8720-48c7c827911d",
        KnowledgeBaseId: null,
        SubjectId: null,
        CancelRequested: false,
        CreatedAt: DateTimeOffset.UtcNow,
        UpdatedAt: DateTimeOffset.UtcNow,
        NextRunAt: DateTimeOffset.UtcNow,
        StartedAt: null,
        CompletedAt: null,
        LeaseUntil: null);
}
