using MyFirstMafAgent.Api.Application.Backup;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Endpoints;

/// <summary>
/// 备份与恢复：
/// <list type="bullet">
///   <item><c>GET /api/backup/status</c>：当前部署能否备份、是否有待应用的恢复包；</item>
///   <item><c>GET /api/backup/export</c>：直接下载 zip（边生成边写响应体，不落中间整包）；</item>
///   <item><c>POST /api/backup/inspect</c>：上传后先看清单，不落盘；</item>
///   <item><c>POST /api/backup/restore</c>：校验并暂存，重启后生效；</item>
///   <item><c>POST /api/backup/restore/cancel</c>：取消待应用的恢复包。</item>
/// </list>
/// </summary>
public static class BackupEndpoints
{
    /// <summary>备份包上限：转储与上传文件都算在内。</summary>
    private const long MaxBackupUploadBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>注册备份相关端点。</summary>
    /// <param name="endpoints">路由构建器。</param>
    public static void MapBackupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/backup").WithTags("备份与恢复");

        group.MapGet("/status", (IBackupService backup) =>
        {
            var status = backup.GetStatus();
            return Results.Ok(new
            {
                available = status.Available,
                reason = status.Reason,
                pendingRestore = status.PendingRestoreDirectory is not null,
                uploadsRoot = status.UploadsRoot
            });
        });

        group.MapGet("/export", async (HttpContext context, IBackupService backup, CancellationToken cancellationToken) =>
        {
            // 先探能力再写响应头：否则不可用时已经发出 200，只能靠截断的 zip 表达失败。
            var status = backup.GetStatus();
            if (!status.Available)
                return Results.Problem(status.Reason, statusCode: StatusCodes.Status503ServiceUnavailable);

            var fileName = $"{BackupFormat.FileNamePrefix}{DateTimeOffset.Now:yyyyMMdd-HHmmss}.zip";
            context.Response.ContentType = "application/zip";
            context.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";

            // zip 中心目录由 ZipArchive 在 Dispose 时同步写入，Kestrel 默认拒绝同步写响应体
            // （否则直接抛 InvalidOperationException 并截断下载）。这里只对本次导出放开，
            // 与知识库包导出一致；正文拷贝仍由服务内的异步循环完成。
            context.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true;

            try
            {
                await backup.CreateAsync(context.Response.Body, cancellationToken);
            }
            catch (BackupException exception)
            {
                // 响应体已经开始写，无法再改状态码；把原因留在日志与中止的连接里。
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(BackupEndpoints))
                    .LogError(exception, "Backup export failed after the response started");
                context.Abort();
            }

            return Results.Empty;
        });

        group.MapPost("/inspect", async (
            IFormFile file,
            IBackupService backup,
            CancellationToken cancellationToken) =>
        {
            if (file.Length == 0) return Results.BadRequest(new { error = "请选择一个备份文件。" });
            if (file.Length > MaxBackupUploadBytes)
                return Results.BadRequest(new { error = "备份包超过 16 GB 上限。" });

            try
            {
                await using var stream = file.OpenReadStream();
                var inspection = await backup.InspectAsync(stream, cancellationToken);
                return Results.Ok(new
                {
                    inspection.Manifest.Format,
                    inspection.Manifest.AppVersion,
                    inspection.Manifest.PostgreSqlMajorVersion,
                    inspection.Manifest.CreatedAt,
                    inspection.Manifest.DatabaseDumpBytes,
                    inspection.Manifest.UploadFileCount,
                    inspection.Manifest.UploadBytes,
                    inspection.HasDatabaseDump
                });
            }
            catch (BackupException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).DisableAntiforgery();

        group.MapPost("/restore", async (
            IFormFile file,
            IBackupService backup,
            CancellationToken cancellationToken) =>
        {
            if (file.Length == 0) return Results.BadRequest(new { error = "请选择一个备份文件。" });
            if (file.Length > MaxBackupUploadBytes)
                return Results.BadRequest(new { error = "备份包超过 16 GB 上限。" });

            try
            {
                await using var stream = file.OpenReadStream();
                var staged = await backup.StageRestoreAsync(stream, cancellationToken);
                // 恢复在下一次启动时应用：运行中覆盖业务表会让索引 Worker 与任务调度读到半状态。
                return Results.Accepted(value: new
                {
                    staged = true,
                    restartRequired = true,
                    staged.Manifest.CreatedAt,
                    staged.Manifest.UploadFileCount
                });
            }
            catch (BackupException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).DisableAntiforgery();

        group.MapPost("/restore/cancel", (IBackupService backup) =>
            backup.CancelPendingRestore()
                ? Results.Ok(new { cancelled = true })
                : Results.NotFound(new { error = "没有待应用的恢复包。" }));
    }
}
