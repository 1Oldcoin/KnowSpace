namespace MyFirstMafAgent.Api.Application.Backup;

/// <summary>
/// 备份与恢复的用例入口。实现放在 Infrastructure（要调用 pg_dump / pg_restore 与文件系统），
/// 端点只依赖本接口，避免把外部进程细节带进 Endpoints。
/// </summary>
public interface IBackupService
{
    /// <summary>探测当前部署是否支持在应用内备份。</summary>
    /// <returns>能力与原因。</returns>
    BackupStatus GetStatus();

    /// <summary>
    /// 生成备份包并写入 <paramref name="destination"/>（不缓冲整包，边生成边写）。
    /// </summary>
    /// <param name="destination">目标流；HTTP 场景下就是响应体。</param>
    /// <param name="cancellationToken">取消标记；取消时临时文件会被清理。</param>
    /// <returns>清单与实际写入字节数。</returns>
    /// <exception cref="BackupException">当前部署不可备份，或 pg_dump 执行失败。</exception>
    Task<BackupCreateResult> CreateAsync(Stream destination, CancellationToken cancellationToken);

    /// <summary>只读取清单与目录结构，不落盘解压。</summary>
    /// <param name="package">备份包流。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>检查结果。</returns>
    /// <exception cref="BackupException">包结构不合法或格式版本不认识。</exception>
    Task<BackupInspection> InspectAsync(Stream package, CancellationToken cancellationToken);

    /// <summary>
    /// 校验备份包并暂存到数据目录，等待下次启动时应用。
    ///
    /// <para>
    /// 刻意不在运行中直接 pg_restore：恢复会重写所有业务表，正在跑的索引 Worker、
    /// 后台任务与连接池都会读到半恢复状态。暂存 + 重启是唯一能保证一致性的做法。
    /// </para>
    /// </summary>
    /// <param name="package">备份包流。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>暂存位置与清单。</returns>
    /// <exception cref="BackupException">包不合法，或已有待应用的恢复包。</exception>
    Task<BackupRestoreStage> StageRestoreAsync(Stream package, CancellationToken cancellationToken);

    /// <summary>丢弃已暂存的恢复包。</summary>
    /// <returns>是否真的删掉了东西。</returns>
    bool CancelPendingRestore();
}
