using System.Text.Json;

namespace MyFirstMafAgent.Api.Application.Backup;

/// <summary>
/// 备份包的格式约定：zip 容器 + 清单 + PostgreSQL 自定义格式转储 + 上传目录。
///
/// <para>
/// 用 zip 而不是单文件 tar 的原因：解压工具人人都有，用户不装本产品也能在灾难时把资料捞出来。
/// 清单单独一个 entry（而不是塞进代码里靠文件名推断），是为了让「版本不匹配」这种情况能明确报错。
/// </para>
/// </summary>
public static class BackupFormat
{
    /// <summary>格式标识，带版本号；将来改结构时递增。</summary>
    public const string FormatId = "zhijian-backup/1";

    /// <summary>清单文件名。</summary>
    public const string ManifestEntry = "manifest.json";

    /// <summary>数据库转储文件名（<c>pg_dump -Fc</c> 产物）。</summary>
    public const string DatabaseEntry = "database.dump";

    /// <summary>上传文件在包内的路径前缀。</summary>
    public const string UploadsPrefix = "uploads/";

    /// <summary>建议的下载文件名前缀。</summary>
    public const string FileNamePrefix = "Zhijian-backup-";

    /// <summary>清单的 JSON 序列化选项；字段名用 camelCase，缩进便于人眼核对。</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
}

/// <summary>
/// 备份清单。<see cref="DatabaseDumpSha256"/> 让「包被截断/损坏」在恢复前就能被发现，
/// 而不是 pg_restore 跑到一半才报错、留下半恢复的库。
/// </summary>
public sealed class BackupManifest
{
    /// <summary>格式标识，必须等于 <see cref="BackupFormat.FormatId"/>。</summary>
    public string Format { get; set; } = BackupFormat.FormatId;

    /// <summary>生成备份时的应用版本，仅用于诊断。</summary>
    public string AppVersion { get; set; } = "unknown";

    /// <summary>生成备份时的 PostgreSQL 主版本号。跨大版本恢复需要先升级工具链。</summary>
    public int PostgreSqlMajorVersion { get; set; }

    /// <summary>生成时间（UTC）。</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>数据库转储的 SHA-256（小写十六进制）。</summary>
    public string DatabaseDumpSha256 { get; set; } = string.Empty;

    /// <summary>数据库转储字节数。</summary>
    public long DatabaseDumpBytes { get; set; }

    /// <summary>包内上传文件数量。</summary>
    public int UploadFileCount { get; set; }

    /// <summary>包内上传文件总字节数。</summary>
    public long UploadBytes { get; set; }
}

/// <summary>备份能力探测结果：前端据此决定「备份」按钮是否可点，并给出原因。</summary>
/// <param name="Available">当前部署是否支持在应用内备份。</param>
/// <param name="Reason">不可用的原因（中文，可直接展示）。</param>
/// <param name="PendingRestoreDirectory">已暂存、等待重启后应用的恢复包目录；为空表示没有待应用项。</param>
/// <param name="UploadsRoot">上传文件的绝对根目录，诊断用。</param>
public sealed record BackupStatus(
    bool Available,
    string? Reason,
    string? PendingRestoreDirectory,
    string UploadsRoot);

/// <summary>备份生成结果。</summary>
/// <param name="Manifest">写进包里的清单。</param>
/// <param name="BytesWritten">写入目标流的字节数。</param>
public sealed record BackupCreateResult(BackupManifest Manifest, long BytesWritten);

/// <summary>备份包检查结果（不解压到磁盘，只读清单与目录结构）。</summary>
/// <param name="Manifest">读取到的清单。</param>
/// <param name="HasDatabaseDump">包内是否存在数据库转储。</param>
/// <param name="UploadFileCount">包内上传文件条目数。</param>
public sealed record BackupInspection(BackupManifest Manifest, bool HasDatabaseDump, int UploadFileCount);

/// <summary>恢复包暂存结果。</summary>
/// <param name="Manifest">已校验的清单。</param>
/// <param name="StagedDirectory">暂存目录绝对路径。</param>
public sealed record BackupRestoreStage(BackupManifest Manifest, string StagedDirectory);

/// <summary>备份相关操作不可用或不合法时抛出；消息可直接展示给用户。</summary>
public sealed class BackupException : Exception
{
    /// <summary>创建异常。</summary>
    /// <param name="message">面向用户的中文说明。</param>
    public BackupException(string message) : base(message) { }

    /// <summary>创建带内部异常的异常。</summary>
    /// <param name="message">面向用户的中文说明。</param>
    /// <param name="inner">内部异常。</param>
    public BackupException(string message, Exception inner) : base(message, inner) { }
}
