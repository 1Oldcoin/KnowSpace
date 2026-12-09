using System.Text.Json;
using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Application.Backup;
using MyFirstMafAgent.Api.Infrastructure.PortablePostgres;
using MyFirstMafAgent.Api.Options;
using Npgsql;

namespace MyFirstMafAgent.Api.Infrastructure.Backup;

/// <summary>
/// 在**建立连接池之前**应用暂存的恢复包。只能由启动流程调用，且只在
/// <c>{数据根}/restore/pending</c> 存在时动作。
///
/// <para>
/// 顺序很重要：pg_restore 会重建所有业务表，必须发生在 SqlSugar 连接池与后台 Worker 起来之前，
/// 否则恢复过程中会有人读到半恢复的数据。同理，恢复只允许落到空实例——非空实例上
/// 覆盖写等于用一份旧数据静默覆盖用户现在的数据，那是最不该自动发生的事。
/// </para>
/// </summary>
public static class BackupRestoreBootstrapper
{
    /// <summary>pg_restore 单次执行上限。</summary>
    private static readonly TimeSpan RestoreTimeout = TimeSpan.FromMinutes(60);

    /// <summary>
    /// 如果存在待应用的恢复包就执行恢复；否则立即返回。
    /// </summary>
    /// <param name="configuration">主机配置（读取连接串与便携库 bin 目录）。</param>
    /// <param name="contentRoot">内容根目录。</param>
    /// <param name="log">启动日志回调。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>恢复是否被应用。</returns>
    public static async Task<bool> ApplyIfPendingAsync(
        IConfiguration configuration,
        string contentRoot,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var uploadsRoot = Path.GetFullPath(
            configuration["Storage:RootPath"] ?? StorageOptions.DefaultRootPath, contentRoot);
        var workspace = Path.GetDirectoryName(uploadsRoot) ?? uploadsRoot;
        var restoreRoot = Path.Combine(workspace, "restore");
        var pending = Path.Combine(restoreRoot, "pending");

        if (!Directory.Exists(pending)) return false;

        var manifestPath = Path.Combine(pending, BackupFormat.ManifestEntry);
        if (!File.Exists(manifestPath))
        {
            MoveAside(pending, restoreRoot, "invalid", log);
            return false;
        }

        var binDirectory = PlatformRuntime.ResolvePostgresBinDirectory(
            contentRoot, configuration[$"{PortablePostgresOptions.SectionName}:BinDirectory"]);
        var pgRestore = binDirectory is null
            ? null
            : Path.Combine(binDirectory, PlatformRuntime.WithSuffix("pg_restore"));
        if (pgRestore is null || !File.Exists(pgRestore))
        {
            log?.Invoke($"[restore] 找不到 pg_restore，恢复包保持待应用状态：{pending}");
            return false;
        }

        var connectionString = configuration.GetConnectionString("KnowledgeBase");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            log?.Invoke("[restore] 未配置 ConnectionStrings:KnowledgeBase，跳过恢复。");
            return false;
        }

        BackupManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BackupManifest>(
                await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false),
                BackupFormat.JsonOptions);
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            log?.Invoke($"[restore] 清单无法解析，已跳过：{exception.Message}");
            MoveAside(pending, restoreRoot, "invalid", log);
            return false;
        }

        if (manifest is null || !string.Equals(manifest.Format, BackupFormat.FormatId, StringComparison.Ordinal))
        {
            log?.Invoke("[restore] 清单格式不认识，已跳过。");
            MoveAside(pending, restoreRoot, "invalid", log);
            return false;
        }

        if (manifest.PostgreSqlMajorVersion > 0)
        {
            var currentMajor = await ReadServerMajorVersionAsync(connectionString, cancellationToken).ConfigureAwait(false);
            if (currentMajor > 0 && currentMajor != manifest.PostgreSqlMajorVersion)
            {
                log?.Invoke(
                    $"[restore] 备份来自 PostgreSQL {manifest.PostgreSqlMajorVersion}，当前是 {currentMajor}。"
                    + " 跨大版本恢复需要先升级工具链，已跳过（恢复包保留）。");
                return false;
            }
        }

        if (!await IsEmptyInstanceAsync(connectionString, uploadsRoot, cancellationToken).ConfigureAwait(false))
        {
            log?.Invoke(
                "[restore] 当前实例已有数据，按设计拒绝覆盖。"
                + " 如需恢复请使用空实例（全新安装或空数据目录），恢复包保留在：" + pending);
            return false;
        }

        var dumpPath = Path.Combine(pending, BackupFormat.DatabaseEntry);
        if (!File.Exists(dumpPath))
        {
            log?.Invoke("[restore] 恢复包缺少 database.dump，已跳过。");
            MoveAside(pending, restoreRoot, "invalid", log);
            return false;
        }

        var logFile = Path.Combine(pending, "pg_restore.log");
        var result = await PgProcessRunner.RunAsync(
            pgRestore,
            [
                "--no-owner",
                "--no-privileges",
                "--exit-on-error",
                "--dbname=" + ToLibpqConnectionString(connectionString),
                dumpPath
            ],
            logFile,
            RestoreTimeout,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            log?.Invoke(
                $"[restore] pg_restore 失败（退出码 {result.ExitCode}）：{FirstLine(result.Output)}"
                + " 恢复包与日志保留在 " + pending);
            return false;
        }

        var uploadsRestored = await RestoreUploadsAsync(pending, uploadsRoot, log, cancellationToken)
            .ConfigureAwait(false);

        MoveAside(pending, restoreRoot, "applied", log);
        log?.Invoke(
            $"[restore] 恢复完成：数据库已还原，上传文件 {uploadsRestored} 个"
            + $"（备份创建于 {manifest.CreatedAt:yyyy-MM-dd HH:mm:ss}Z，应用版本 {manifest.AppVersion}）。");
        return true;
    }

    /// <summary>实例是否为空：public schema 下没有用户表，且上传目录没有文件。</summary>
    private static async Task<bool> IsEmptyInstanceAsync(
        string connectionString, string uploadsRoot, CancellationToken cancellationToken)
    {
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_catalog.pg_tables WHERE schemaname = 'public'", connection);
            var count = Convert.ToInt64(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
            if (count > 0) return false;
        }

        if (!Directory.Exists(uploadsRoot)) return true;
        return !Directory.EnumerateFiles(uploadsRoot, "*", SearchOption.AllDirectories)
            .Any(path => !path.Contains($"{Path.DirectorySeparatorChar}.staging{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal));
    }

    /// <summary>把包里的 uploads/ 复制到上传根目录，返回复制数量。</summary>
    private static async Task<int> RestoreUploadsAsync(
        string pending, string uploadsRoot, Action<string>? log, CancellationToken cancellationToken)
    {
        var source = Path.Combine(pending, BackupFormat.UploadsPrefix.TrimEnd('/'));
        if (!Directory.Exists(source)) return 0;

        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var target = Path.GetFullPath(Path.Combine(uploadsRoot, relative));
            if (!BackupPathSafety.IsUnder(target, uploadsRoot))
            {
                log?.Invoke($"[restore] 跳过越界文件：{file}");
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await input.CopyToAsync(output, 81920, cancellationToken).ConfigureAwait(false);
            copied++;
        }

        return copied;
    }

    /// <summary>读取服务器主版本号；失败返回 0（不做版本限制）。</summary>
    private static async Task<int> ReadServerMajorVersionAsync(string connectionString, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SHOW server_version_num", connection);
            var value = (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString();
            return int.TryParse(value, out var versionNum) ? versionNum / 10000 : 0;
        }
        catch (NpgsqlException)
        {
            return 0;
        }
    }

    /// <summary>把目录改名归档，避免下次启动重复尝试同一份坏/已完成的数据。</summary>
    private static void MoveAside(string pending, string restoreRoot, string suffix, Action<string>? log)
    {
        try
        {
            var target = Path.Combine(restoreRoot, $"{suffix}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}");
            Directory.Move(pending, target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"[restore] 归档恢复包失败（{exception.Message}），下次启动会重试。");
        }
    }

    /// <summary>
    /// 转成 libpq 关键字串：应用连接串含 Npgsql 专有参数，直接交给 pg_restore 会被拒绝。
    /// </summary>
    private static string ToLibpqConnectionString(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var parts = new List<string>
        {
            $"host='{Escape(builder.Host ?? "127.0.0.1")}'",
            $"port={builder.Port}",
            $"dbname='{Escape(builder.Database ?? "postgres")}'"
        };
        if (!string.IsNullOrEmpty(builder.Username)) parts.Add($"user='{Escape(builder.Username)}'");
        if (!string.IsNullOrEmpty(builder.Password)) parts.Add($"password='{Escape(builder.Password)}'");
        parts.Add("sslmode=" + (builder.SslMode == SslMode.Disable ? "disable" : "prefer"));
        return string.Join(' ', parts);

        static string Escape(string value) => value.Replace("'", "\\'", StringComparison.Ordinal);
    }

    /// <summary>取输出首行用于日志。</summary>
    private static string FirstLine(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return "（无输出）";
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(line) ? "（无输出）" : line;
    }
}
