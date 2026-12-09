using System.Diagnostics;
using System.Net.Sockets;
using MyFirstMafAgent.Api.Options;
using Npgsql;

namespace MyFirstMafAgent.Api.Infrastructure.PortablePostgres;

/// <summary>
/// 对**外部** postgres 进程的探测与清理：能不能连、<c>postmaster.pid</c> 指向哪个实例、
/// 残留实例还要等多久、以及最后手段的强杀。
///
/// <para>
/// 全部围绕「上一次进程没干净退出」这一种情形。桌面宿主被强杀、断电、安装器中断都会留下
/// <c>postmaster.pid</c>，而 PostgreSQL 对它的态度是宁可不启动也不冒险——
/// 所以这里必须能判断 pid 到底还活着没有，否则应用会永久卡在「数据库起不来」。
/// </para>
/// </summary>
public sealed partial class PortablePostgresHost
{
    private static async Task<bool> CanConnectAsync(
        int port, string database, PortablePostgresOptions options, CancellationToken cancellationToken)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(BuildConnectionString(port, database, options))
            {
                Timeout = 3,
                Pooling = false,
                MaxPoolSize = 1
            };
            await using var connection = new NpgsqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            await command.ExecuteScalarAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is NpgsqlException or SocketException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// 从 <c>postmaster.pid</c> 里读出正在运行的实例端口。
    /// 文件格式（每行一项）：PID / 数据目录 / 启动时间 / 端口 / socket 目录 / 监听地址 / shared memory。
    /// 只有 PID 对应进程确实还活着、并且真的是 postgres 才算数（否则是上次强杀留下的残留文件）。
    /// </summary>
    private static int? TryReadRunningInstancePort(string dataDirectory)
    {
        var pidFile = Path.Combine(dataDirectory, PidFileName);
        if (!File.Exists(pidFile)) return null;

        string[] lines;
        try
        {
            lines = File.ReadAllLines(pidFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (lines.Length < 4) return null;
        if (!int.TryParse(lines[0].Trim(), out var pid)) return null;
        if (!int.TryParse(lines[3].Trim(), out var port)) return null;

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return null;
            if (!process.ProcessName.Contains("postgres", StringComparison.OrdinalIgnoreCase)) return null;
            return port;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// 等一个「还活着但已经连不上」的旧实例真正退出。
    ///
    /// <para>
    /// 存在的理由：关机时 <c>pg_ctl stop -m fast</c> 最长等 60 秒做 checkpoint，
    /// 而桌面宿主只等 20 秒就强杀 API，于是 <c>pg_ctl</c> 被中断、PostgreSQL 处于
    /// 「进程还在、端口还在、但不接受新连接」的中间态。这时如果直接启动新实例，
    /// <c>pg_ctl start</c> 会因为数据目录里的 <c>postmaster.pid</c> 拒绝启动，
    /// 上层看到的就是一条没有堆栈的启动崩溃。
    /// </para>
    ///
    /// <para>返回 true 表示已确认退出（或 pid 文件已消失），可以安全继续启动。</para>
    /// </summary>
    private static async Task<bool> WaitForStaleInstanceToExitAsync(
        string dataDirectory,
        CancellationToken cancellationToken,
        Action<string>? log,
        TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(45);
        var deadline = DateTime.UtcNow + limit;

        while (DateTime.UtcNow < deadline)
        {
            if (cancellationToken.IsCancellationRequested) return false;
            if (!IsPidFileProcessAlive(dataDirectory)) return true;
            await Task.Delay(500, cancellationToken);
        }

        return !IsPidFileProcessAlive(dataDirectory);
    }

    /// <summary>pid 文件里的进程是否仍然活着且确实是 postgres。</summary>
    private static bool IsPidFileProcessAlive(string dataDirectory)
    {
        var pidFile = Path.Combine(dataDirectory, PidFileName);
        if (!File.Exists(pidFile)) return false;

        try
        {
            var firstLine = File.ReadAllLines(pidFile).FirstOrDefault()?.Trim();
            if (!int.TryParse(firstLine, out var pid)) return false;

            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            return process.ProcessName.Contains("postgres", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or IOException
                or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// 按数据目录里的 <c>postmaster.pid</c> 结束进程树。
    ///
    /// <para>
    /// 只对**本数据目录**的 pid 文件动手，所以不可能误杀机器上其它 PostgreSQL 实例。
    /// </para>
    /// </summary>
    private static void KillPostmasterByPidFile(string dataDirectory, Action<string>? log)
    {
        var pidFile = Path.Combine(dataDirectory, PidFileName);
        if (!File.Exists(pidFile)) return;

        try
        {
            if (!int.TryParse(File.ReadAllLines(pidFile).FirstOrDefault()?.Trim(), out var pid)) return;
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return;

            process.Kill(entireProcessTree: true);
            log?.Invoke($"已强制结束 PostgreSQL 进程（PID {pid}）。");
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or IOException
                or UnauthorizedAccessException or NotSupportedException)
        {
            log?.Invoke($"强制结束 PostgreSQL 进程失败：{exception.Message}");
        }
    }
}
