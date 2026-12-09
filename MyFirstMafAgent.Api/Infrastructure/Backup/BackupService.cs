using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Application.Backup;
using MyFirstMafAgent.Api.Infrastructure.PortablePostgres;
using MyFirstMafAgent.Api.Options;
using Npgsql;

namespace MyFirstMafAgent.Api.Infrastructure.Backup;

/// <summary>
/// 备份 = <c>pg_dump -Fc</c> + 上传目录，打进一个 zip；恢复 = 校验清单 → 暂存 → 下次启动 pg_restore。
///
/// <para>
/// 不做「运行中直接恢复」：恢复会重写全部业务表，而此刻索引 Worker、任务调度器和连接池
/// 都在读同一批表。暂存到 <c>{数据根}/restore/pending</c>、重启时在建立连接池之前应用，
/// 是唯一不会留下半恢复状态的做法。
/// </para>
/// </summary>
public sealed class BackupService(
    IConfiguration configuration,
    IHostEnvironment environment,
    IOptions<StorageOptions> storageOptions,
    ILogger<BackupService> logger) : IBackupService
{
    /// <summary>pg_dump 单次执行上限；大库在慢盘上可能确实需要更久。</summary>
    private static readonly TimeSpan DumpTimeout = TimeSpan.FromMinutes(30);

    /// <summary>暂存恢复包时单个 entry 解压后的上限，防止压缩炸弹。</summary>
    private const long MaxRestoreEntryBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>上传文件根目录（绝对路径）。</summary>
    private string UploadsRoot => Path.GetFullPath(storageOptions.Value.RootPath, environment.ContentRootPath);

    /// <summary>数据根（上传目录的上一级）；备份临时目录与恢复暂存目录都放这里。</summary>
    private string WorkspaceRoot
    {
        get
        {
            var uploads = UploadsRoot;
            return Path.GetDirectoryName(uploads) ?? uploads;
        }
    }

    /// <summary>暂存恢复包的目录：下次启动时由 <see cref="BackupRestoreBootstrapper"/> 消费。</summary>
    private string PendingRestoreDirectory => Path.Combine(WorkspaceRoot, "restore", "pending");

    /// <inheritdoc/>
    public BackupStatus GetStatus()
    {
        var pending = Directory.Exists(PendingRestoreDirectory) &&
            File.Exists(Path.Combine(PendingRestoreDirectory, BackupFormat.ManifestEntry))
                ? PendingRestoreDirectory
                : null;

        var binDirectory = ResolveBinDirectory();
        if (binDirectory is null)
            return new BackupStatus(false, BackupUnavailableReason, pending, UploadsRoot);

        var pgDump = ResolveTool(binDirectory, "pg_dump");
        if (pgDump is null)
            return new BackupStatus(false, BackupUnavailableReason, pending, UploadsRoot);

        return new BackupStatus(true, null, pending, UploadsRoot);
    }

    /// <summary>能力不可用时的统一说明：外部数据库部署没有随包的 pg_dump。</summary>
    private string BackupUnavailableReason =>
        "当前部署找不到 pg_dump。桌面版（便携 PostgreSQL）自带；"
        + "服务端/容器部署请用部署环境自带的 pg_dump 直接备份数据库，或把 PortablePostgres:BinDirectory 指向含 pg_dump 的目录。";

    /// <inheritdoc/>
    public async Task<BackupCreateResult> CreateAsync(Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);

        var binDirectory = ResolveBinDirectory();
        var pgDump = binDirectory is null ? null : ResolveTool(binDirectory, "pg_dump");
        if (pgDump is null) throw new BackupException(BackupUnavailableReason);

        var connectionString = ResolveConnectionString();
        var workspace = Path.Combine(WorkspaceRoot, ".backup");
        Directory.CreateDirectory(workspace);
        var workDirectory = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);

        try
        {
            var dumpPath = Path.Combine(workDirectory, BackupFormat.DatabaseEntry);
            var outputFile = Path.Combine(workDirectory, "pg_dump.log");

            var result = await PgProcessRunner.RunAsync(
                pgDump,
                [
                    "--format=custom",
                    "--no-owner",
                    "--no-privileges",
                    "--file=" + dumpPath,
                    "--dbname=" + ToLibpqConnectionString(connectionString)
                ],
                outputFile,
                DumpTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!result.Succeeded)
                throw new BackupException(
                    $"pg_dump 执行失败（退出码 {result.ExitCode}）：{FirstLine(result.Output)}");

            if (!File.Exists(dumpPath))
                throw new BackupException("pg_dump 没有生成转储文件；请检查日志与磁盘空间。");

            var dumpBytes = new FileInfo(dumpPath).Length;
            var dumpHash = await ComputeSha256Async(dumpPath, cancellationToken).ConfigureAwait(false);
            var uploads = EnumerateUploads();

            var manifest = new BackupManifest
            {
                AppVersion = ResolveAppVersion(),
                PostgreSqlMajorVersion = await ReadServerMajorVersionAsync(connectionString, cancellationToken)
                    .ConfigureAwait(false),
                CreatedAt = DateTimeOffset.UtcNow,
                DatabaseDumpSha256 = dumpHash,
                DatabaseDumpBytes = dumpBytes,
                UploadFileCount = uploads.Count,
                UploadBytes = uploads.Sum(item => item.Bytes)
            };

            await using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
            await WriteJsonEntryAsync(archive, BackupFormat.ManifestEntry, manifest, cancellationToken)
                .ConfigureAwait(false);

            // 转储本身已是压缩格式，再 deflate 一遍既慢又没收益。
            var databaseEntry = archive.CreateEntry(BackupFormat.DatabaseEntry, CompressionLevel.NoCompression);
            await using (var entryStream = databaseEntry.Open())
            await using (var dumpStream = File.OpenRead(dumpPath))
            {
                await dumpStream.CopyToAsync(entryStream, 81920, cancellationToken).ConfigureAwait(false);
            }

            foreach (var upload in uploads)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = archive.CreateEntry(BackupFormat.UploadsPrefix + upload.RelativePath, CompressionLevel.Optimal);
                await using var entryStream = entry.Open();
                await using var fileStream = new FileStream(
                    upload.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
                await fileStream.CopyToAsync(entryStream, 81920, cancellationToken).ConfigureAwait(false);
            }

            var total = dumpBytes + manifest.UploadBytes;
            logger.LogInformation(
                "Backup created: dump={DumpBytes}B uploads={UploadCount}/{UploadBytes}B total≈{TotalBytes}B",
                dumpBytes, manifest.UploadFileCount, manifest.UploadBytes, total);

            return new BackupCreateResult(manifest, total);
        }
        finally
        {
            TryDeleteDirectory(workDirectory);
        }
    }

    /// <inheritdoc/>
    public async Task<BackupInspection> InspectAsync(Stream package, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);

        using var archive = await OpenArchiveAsync(package, cancellationToken).ConfigureAwait(false);
        var manifest = await ReadManifestAsync(archive, cancellationToken).ConfigureAwait(false);
        var hasDump = archive.GetEntry(BackupFormat.DatabaseEntry) is not null;
        var uploads = archive.Entries.Count(entry =>
            entry.FullName.StartsWith(BackupFormat.UploadsPrefix, StringComparison.Ordinal) &&
            !entry.FullName.EndsWith('/'));

        return new BackupInspection(manifest, hasDump, uploads);
    }

    /// <inheritdoc/>
    public async Task<BackupRestoreStage> StageRestoreAsync(Stream package, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);

        if (Directory.Exists(PendingRestoreDirectory))
            throw new BackupException("已经有一个待应用的恢复包。请先取消它，或重启应用让它生效。");

        using var archive = await OpenArchiveAsync(package, cancellationToken).ConfigureAwait(false);
        var manifest = await ReadManifestAsync(archive, cancellationToken).ConfigureAwait(false);
        if (archive.GetEntry(BackupFormat.DatabaseEntry) is null)
            throw new BackupException("备份包里没有数据库转储（database.dump），无法恢复。");

        var staging = PendingRestoreDirectory + ".tmp";
        TryDeleteDirectory(staging);
        Directory.CreateDirectory(staging);

        try
        {
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name)) continue; // 目录条目

                var relative = BackupPathSafety.NormalizeEntryPath(entry.FullName);
                if (relative is null)
                    throw new BackupException($"备份包包含非法路径：{entry.FullName}");

                var target = Path.GetFullPath(Path.Combine(staging, relative));
                if (!BackupPathSafety.IsUnder(target, staging))
                    throw new BackupException($"备份包试图写到暂存目录之外：{entry.FullName}");

                if (entry.Length > MaxRestoreEntryBytes)
                    throw new BackupException($"备份包条目过大（{entry.FullName}），已拒绝解压。");

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var entryStream = entry.Open();
                await using var targetStream = new FileStream(
                    target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await entryStream.CopyToAsync(targetStream, 81920, cancellationToken).ConfigureAwait(false);
            }

            var dumpPath = Path.Combine(staging, BackupFormat.DatabaseEntry);
            var actualHash = await ComputeSha256Async(dumpPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualHash, manifest.DatabaseDumpSha256, StringComparison.OrdinalIgnoreCase))
                throw new BackupException("数据库转储的 SHA-256 与清单不一致，备份包可能已损坏。");

            Directory.Move(staging, PendingRestoreDirectory);
        }
        catch
        {
            TryDeleteDirectory(staging);
            throw;
        }

        logger.LogWarning(
            "Restore package staged at {Directory}; it will be applied on next start (appVersion={AppVersion})",
            PendingRestoreDirectory, manifest.AppVersion);

        return new BackupRestoreStage(manifest, PendingRestoreDirectory);
    }

    /// <inheritdoc/>
    public bool CancelPendingRestore()
    {
        if (!Directory.Exists(PendingRestoreDirectory)) return false;
        TryDeleteDirectory(PendingRestoreDirectory);
        logger.LogWarning("Pending restore package discarded by user request: {Directory}", PendingRestoreDirectory);
        return true;
    }

    /// <summary>解析便携 PostgreSQL 的 bin 目录；外部数据库部署返回 null。</summary>
    private string? ResolveBinDirectory()
    {
        var configured = configuration[$"{PortablePostgresOptions.SectionName}:BinDirectory"];
        return PlatformRuntime.ResolvePostgresBinDirectory(environment.ContentRootPath, configured);
    }

    /// <summary>在 bin 目录里定位指定工具（Windows 补 .exe）。</summary>
    private static string? ResolveTool(string binDirectory, string name)
    {
        var path = Path.Combine(binDirectory, PlatformRuntime.WithSuffix(name));
        return File.Exists(path) ? path : null;
    }

    /// <summary>读取业务连接串；缺失说明启动流程被绕过。</summary>
    private string ResolveConnectionString()
    {
        var connectionString = configuration.GetConnectionString("KnowledgeBase");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new BackupException("未配置 ConnectionStrings:KnowledgeBase，无法备份数据库。");
        return connectionString;
    }

    /// <summary>
    /// 转成 libpq 认的关键字形式。
    /// <para>
    /// 应用连接串里带着 Npgsql 专有参数（ConnectionIdleLifetime 等），直接交给 pg_dump 会
    /// 报 <c>invalid connection option</c>；这里只保留 libpq 认识的几项。
    /// </para>
    /// </summary>
    /// <param name="connectionString">Npgsql 连接串。</param>
    /// <returns>libpq 关键字值串。</returns>
    private static string ToLibpqConnectionString(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var parts = new List<string>
        {
            $"host={Quote(builder.Host ?? "127.0.0.1")}",
            $"port={builder.Port}",
            $"dbname={Quote(builder.Database ?? "postgres")}"
        };

        if (!string.IsNullOrEmpty(builder.Username)) parts.Add($"user={Quote(builder.Username)}");
        if (!string.IsNullOrEmpty(builder.Password)) parts.Add($"password={Quote(builder.Password)}");

        // 便携库只听回环、不启 SSL；显式声明可避免 libpq 走 prefer 时多一轮协商。
        parts.Add("sslmode=" + (builder.SslMode == SslMode.Disable ? "disable" : "prefer"));

        return string.Join(' ', parts);

        static string Quote(string value) => "'" + value.Replace("'", "\\'", StringComparison.Ordinal) + "'";
    }

    /// <summary>读取服务器主版本号；失败只记日志，不让清单里缺这个字段阻断备份。</summary>
    private async Task<int> ReadServerMajorVersionAsync(string connectionString, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SHOW server_version_num", connection);
            var value = (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString();
            if (int.TryParse(value, out var versionNum))
                return versionNum / 10000; // 170006 -> 17
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Failed to read PostgreSQL server version for the backup manifest");
        }

        return 0;
    }

    /// <summary>枚举上传目录下所有文件，附带相对路径（统一用 / 分隔）。</summary>
    private List<UploadFile> EnumerateUploads()
    {
        var root = UploadsRoot;
        if (!Directory.Exists(root)) return [];

        var result = new List<UploadFile>();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            result.Add(new UploadFile(path, relative, new FileInfo(path).Length));
        }

        return result;
    }

    /// <summary>写一个 JSON entry。</summary>
    private static async Task WriteJsonEntryAsync<T>(
        ZipArchive archive, string entryName, T value, CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, BackupFormat.JsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>把上传流复制到内存再解析：ZipArchive 需要可 Seek，而 HTTP 请求体不支持。</summary>
    private static async Task<ZipArchive> OpenArchiveAsync(Stream package, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        try
        {
            await package.CopyToAsync(buffer, 81920, cancellationToken).ConfigureAwait(false);
            buffer.Position = 0;
            return new ZipArchive(buffer, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (InvalidDataException exception)
        {
            buffer.Dispose();
            throw new BackupException("备份包不是有效的 zip 文件。", exception);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>读取并校验清单（格式标识 + 摘要字段齐全）。</summary>
    private static async Task<BackupManifest> ReadManifestAsync(ZipArchive archive, CancellationToken cancellationToken)
    {
        var entry = archive.GetEntry(BackupFormat.ManifestEntry)
            ?? throw new BackupException($"备份包里没有 {BackupFormat.ManifestEntry}，无法识别格式。");

        BackupManifest? manifest;
        try
        {
            await using var stream = entry.Open();
            manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(
                stream, BackupFormat.JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new BackupException("备份包清单不是合法 JSON。", exception);
        }

        if (manifest is null)
            throw new BackupException("备份包清单为空。");
        if (!string.Equals(manifest.Format, BackupFormat.FormatId, StringComparison.Ordinal))
            throw new BackupException($"不认识的备份格式：{manifest.Format}（本版本支持 {BackupFormat.FormatId}）。");
        if (string.IsNullOrWhiteSpace(manifest.DatabaseDumpSha256))
            throw new BackupException("备份包清单缺少数据库转储摘要，已拒绝恢复。");

        return manifest;
    }

    /// <summary>目标路径是否位于根目录内（防止路径穿越）。</summary>
    private static bool IsUnder(string target, string root) => BackupPathSafety.IsUnder(target, root);

    /// <summary>计算文件 SHA-256（小写十六进制）。</summary>
    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>应用版本，仅用于诊断。</summary>
    private static string ResolveAppVersion()
    {
        var assembly = typeof(BackupService).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
    }

    /// <summary>取输出首行，避免把整段 pg_dump 日志塞进 HTTP 响应。</summary>
    private static string FirstLine(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return "（无输出）";
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(line) ? "（无输出）" : line;
    }

    /// <summary>删除目录；失败只记日志，不影响主流程结果。</summary>
    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "Failed to delete temporary backup directory {Path}", path);
        }
    }

    /// <summary>上传目录里的一个文件。</summary>
    /// <param name="FullPath">绝对路径。</param>
    /// <param name="RelativePath">相对上传根目录、以 / 分隔的路径。</param>
    /// <param name="Bytes">字节数。</param>
    private sealed record UploadFile(string FullPath, string RelativePath, long Bytes);
}
