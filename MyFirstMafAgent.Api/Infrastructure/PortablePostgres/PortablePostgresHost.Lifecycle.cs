using System.Net.Sockets;
using System.Text;
using MyFirstMafAgent.Api.Options;
using Npgsql;

namespace MyFirstMafAgent.Api.Infrastructure.PortablePostgres;

/// <summary>
/// 集群初始化、服务器启停、就绪等待、目标数据库与 pgvector 的准备，以及连接串构造。
///
/// <para>
/// 这里的每个失败分支都要给出「能照着做」的修法：便携库的调用方是桌面壳，
/// 用户看不到日志窗口，一条 <c>pg_ctl returned 1</c> 等于什么都没说。
/// </para>
/// </summary>
public sealed partial class PortablePostgresHost
{
    /// <summary>
    /// 卸载/更新前同步停止便携数据库。安装器删除程序目录时，若 <c>postgres.exe</c> 仍在运行，
    /// 会因为文件被占用而残留（Windows 上表现为“拒绝访问”，目录删不干净）。
    /// 此方法不依赖 API 主机，供 NSIS 卸载钩子通过 <c>--stop-portable-postgres</c> 直接调用。
    /// </summary>
    public static void TryStopForUninstall(string contentRoot)
    {
        try
        {
            var options = ReadOptionsFromAppSettings(contentRoot);
            if (options is null || !options.Enabled) return;

            var binDirectory = PlatformRuntime.ResolvePostgresBinDirectory(contentRoot, options.BinDirectory);
            if (binDirectory is null)
            {
                Console.WriteLine($"[installer] 找不到便携 PostgreSQL（{PlatformRuntime.PortablePostgresFolder}），跳过停止。");
                return;
            }

            var dataDirectory = TryFindExistingDataDirectory(options, contentRoot);
            if (dataDirectory is null)
            {
                Console.WriteLine("[installer] 没有找到便携 PostgreSQL 数据目录（可能从未启动过），跳过停止。");
                return;
            }

            var pgCtl = Path.Combine(binDirectory, PlatformRuntime.WithSuffix(PgCtlCommand));
            if (!File.Exists(pgCtl))
            {
                Console.WriteLine($"[installer] 缺少 {pgCtl}，跳过停止。");
                return;
            }

            // 输出文件放在数据目录旁的 pglogs：%TEMP% 可能被安全软件或重定向策略拦掉。
            var logDirectory = Path.Combine(Path.GetDirectoryName(dataDirectory)!, AppPaths.PostgresLogFolderName);
            var outputFile = Path.Combine(logDirectory, "pgctl-uninstall.out");
            try
            {
                Directory.CreateDirectory(logDirectory);

                var result = PgProcessRunner.RunAsync(
                    pgCtl,
                    ["stop", "-D", dataDirectory, "-m", "fast", "-w", "-t", "60"],
                    outputFile,
                    TimeSpan.FromSeconds(90),
                    CancellationToken.None).GetAwaiter().GetResult();

                Console.WriteLine(result.Succeeded
                    ? $"[installer] 便携 PostgreSQL 已停止（数据目录 {dataDirectory}）。"
                    : $"[installer] pg_ctl stop 返回 {result.ExitCode}: {result.Output.Trim()}");
            }
            finally
            {
                TryDeleteFile(outputFile);
            }
        }
        catch (Exception exception)
        {
            // 卸载钩子绝不能让卸载失败；但原因必须留在安装器日志里，否则现场无从排查。
            Console.WriteLine($"[installer] 停止便携 PostgreSQL 失败：{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static async Task EnsureClusterInitializedAsync(
        string binDirectory,
        string dataDirectory,
        string logDirectory,
        PortablePostgresOptions options,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var versionFile = Path.Combine(dataDirectory, PgVersionFileName);
        if (File.Exists(versionFile))
        {
            var version = (TryReadText(versionFile, 32) ?? string.Empty).Trim();
            if (!string.Equals(version, ExpectedMajorVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"数据目录 {dataDirectory} 是 PostgreSQL {version} 的集群，而随包便携数据库是 {ExpectedMajorVersion}。"
                    + "跨大版本不能直接复用（PostgreSQL 没有向下兼容的数据目录格式）。"
                    + "请改用旧版本迁移（pg_dump 导出 → 新库导入），或把 PortablePostgres:DataDirectory 指到一个空目录。");
            }

            return;
        }

        var initDb = Path.Combine(binDirectory, PlatformRuntime.WithSuffix(InitDbCommand));
        if (!File.Exists(initDb))
        {
            throw new FileNotFoundException(
                $"便携 PostgreSQL 缺少 {InitDbCommand}（{initDb}），无法创建数据库集群。"
                + "请确认 ExternalTools/pgSQL/<rid> 是完整的 bin / lib / share 目录树。",
                initDb);
        }

        if (Directory.EnumerateFileSystemEntries(dataDirectory).Any())
        {
            throw new InvalidOperationException(
                $"数据目录 {dataDirectory} 非空但没有 PG_VERSION，不像是完整的 PostgreSQL 集群。"
                + "这可能是一次失败的初始化留下的残留；确认里面没有需要的数据后，清空该目录再启动。");
        }

        log?.Invoke($"首次运行：正在初始化便携 PostgreSQL 集群（{dataDirectory}），通常需要 3~10 秒...");

        // initdb 带 --auth=scram-sha-256 时会交互式要求输入超级用户密码；宿主进程没有 stdin，
        // 直接跑会永久挂住，所以必须用 --pwfile 传密码，用完立刻删除。
        // 文件放在日志目录（已确认可写）而不是 %TEMP%：临时目录可能被安全软件或重定向策略拦掉。
        var passwordFile = Path.Combine(logDirectory, $"pg-initdb-{Guid.NewGuid():N}.pw");
        try
        {
            await File.WriteAllTextAsync(passwordFile, options.Password, new UTF8Encoding(false), cancellationToken);

            var result = await PgProcessRunner.RunAsync(
                initDb,
                [
                    "-D", dataDirectory,
                    "-U", options.Username,
                    "--auth=scram-sha-256",
                    "--encoding=UTF8",
                    // 便携场景最怕客户端 locale 不一致：--locale=C 保证排序规则跨机器一致，
                    // 否则 CREATE DATABASE ... TEMPLATE 可能报 collation 不兼容。中文内容照样存（UTF8）。
                    "--locale=C",
                    "--pwfile=" + passwordFile
                ],
                Path.Combine(logDirectory, InitDbOutputFileName),
                TimeSpan.FromSeconds(Math.Max(60, options.StartupTimeoutSeconds)),
                cancellationToken);

            if (!result.Succeeded)
            {
                throw new InvalidOperationException(
                    $"初始化便携 PostgreSQL 集群失败（initdb 退出码 {result.ExitCode}，数据目录 {dataDirectory}）。"
                    + Environment.NewLine + TrimOutput(result.Output)
                    + Environment.NewLine + "常见原因：目标目录不可写（安全软件/受控文件夹访问）、路径含特殊字符、"
                    + "或以管理员权限运行。");
            }

            log?.Invoke("便携 PostgreSQL 集群初始化完成。");
        }
        finally
        {
            TryDeleteFile(passwordFile);
        }
    }

    private async Task StartServerAsync(CancellationToken cancellationToken)
    {
        var pgCtl = Path.Combine(_binDirectory, PlatformRuntime.WithSuffix(PgCtlCommand));
        if (!File.Exists(pgCtl))
            throw new FileNotFoundException($"便携 PostgreSQL 缺少 {PgCtlCommand}（{pgCtl}）。", pgCtl);

        _log?.Invoke($"启动便携 PostgreSQL：端口 {Port}，数据目录 {_dataDirectory}");
        _log?.Invoke($"PostgreSQL 日志：{ServerLogPath}");

        // -w 等就绪、-t 是等待上限；端口、监听地址与 JIT 开关用 -o 传给 postgres，
        // 这样不依赖 postgresql.conf 里 initdb 写下的 port=5432（用户机上常被占用）。
        // jit=off 是硬要求：容器镜像裁掉了 libllvm/llvmjit.so，开启时高代价查询会加载 provider 失败。
        var result = await PgProcessRunner.RunAsync(
            pgCtl,
            [
                "start",
                "-D", _dataDirectory,
                "-l", ServerLogPath,
                "-w",
                "-t", Math.Max(30, _options.StartupTimeoutSeconds).ToString(),
                "-o", $"-p {Port} -c listen_addresses=127.0.0.1 -c jit=off"
            ],
            Path.Combine(_logDirectory, StartOutputFileName),
            TimeSpan.FromSeconds(Math.Max(30, _options.StartupTimeoutSeconds) + 30),
            cancellationToken);

        if (!result.Succeeded)
            throw new InvalidOperationException(BuildStartFailureMessage(result));

        await WaitUntilReadyAsync(cancellationToken);
    }

    private string BuildStartFailureMessage(PgProcessRunner.Result result)
    {
        var tail = PgProcessRunner.ReadTail(ServerLogPath);
        var ctlOutput = TrimOutput(result.Output);

        var builder = new StringBuilder();
        builder.Append(result.TimedOut
            ? $"启动便携 PostgreSQL 超时（{_options.StartupTimeoutSeconds} 秒，端口 {Port}）。"
            : $"启动便携 PostgreSQL 失败（pg_ctl 退出码 {result.ExitCode}，端口 {Port}）。");

        if (ctlOutput.Length > 0)
            builder.Append(Environment.NewLine).Append("pg_ctl 输出：").Append(Environment.NewLine).Append(ctlOutput);

        if (tail.Length > 0)
            builder.Append(Environment.NewLine).Append("服务器日志末尾：").Append(Environment.NewLine).Append(tail);

        builder.Append(Environment.NewLine)
            .Append("常见原因：")
            .Append(Environment.NewLine)
            .Append("  1) 端口被占用。PostgreSQL 用 SO_EXCLUSIVEADDRUSE 绑端口，此时日志里写的是 "
                + "\"could not bind IPv4 address \\\"127.0.0.1\\\": Permission denied\" 而**不是** address already in use，"
                + "先 netstat -ano | findstr :").Append(Port).Append(" 看看谁占着；")
            .Append(Environment.NewLine)
            .Append("  2) 以管理员权限运行（PostgreSQL 拒绝提权进程）；")
            .Append(Environment.NewLine)
            .Append("  3) 数据目录不可写，或被安全软件的勒索防护锁住；")
            .Append(Environment.NewLine)
            .Append("  4) pgsql 目录树不完整（bin / lib / share 必须齐全）。")
            .Append(Environment.NewLine)
            .Append($"日志目录：{_logDirectory}");

        return builder.ToString();
    }

    /// <summary>
    /// 就绪探测的退避：<c>pg_ctl -w</c> 已经把「服务器能接受连接」等到了，这里通常一次就通；
    /// 用 500ms 固定间隔时，失败一次就要白等半秒，所以从 80ms 起步、逐步拉长到 250ms 封顶。
    /// </summary>
    private static TimeSpan NextProbeDelay(int attempts) =>
        TimeSpan.FromMilliseconds(Math.Min(250, 40 + attempts * 40));

    /// <summary>
    /// <c>pg_ctl -w</c> 已经等到“就绪”，这里再用真实连接确认一次：
    /// 只有能跑通一条 SQL，才算数据库真的可用。
    /// </summary>
    private async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(10, _options.StartupTimeoutSeconds));
        Exception? lastError = null;
        var attempts = 0;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempts++;

            try
            {
                await using var connection = new NpgsqlConnection(BuildProbeConnectionString("postgres"));
                await connection.OpenAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                await command.ExecuteScalarAsync(cancellationToken);
                _log?.Invoke($"便携 PostgreSQL 已就绪：127.0.0.1:{Port}");
                return;
            }
            catch (Exception exception) when (exception is NpgsqlException or SocketException or TimeoutException)
            {
                lastError = exception;

                // 进程已经没了就不用再等到超时：直接把服务器日志的最后几行抛出来。
                if (attempts > 3 && TryReadRunningInstancePort(_dataDirectory) is null)
                {
                    var logTail = PgProcessRunner.ReadTail(ServerLogPath);
                    throw new InvalidOperationException(
                        $"便携 PostgreSQL 启动后立即退出（端口 {Port}）。"
                        + (logTail.Length > 0
                            ? Environment.NewLine + "服务器日志末尾：" + Environment.NewLine + logTail
                            : string.Empty)
                        + Environment.NewLine + $"日志目录：{_logDirectory}",
                        lastError);
                }

                await Task.Delay(NextProbeDelay(attempts), cancellationToken);
            }
        }

        throw new TimeoutException(
            $"等待便携 PostgreSQL 就绪超时（{_options.StartupTimeoutSeconds} 秒，端口 {Port}）。"
            + (PgProcessRunner.ReadTail(ServerLogPath) is { Length: > 0 } tail
                ? Environment.NewLine + "服务器日志末尾：" + Environment.NewLine + tail
                : string.Empty),
            lastError);
    }

    private async Task EnsureDatabaseAndVectorAsync(CancellationToken cancellationToken)
    {
        await using (var admin = new NpgsqlConnection(BuildConnectionString(Port, "postgres", _options)))
        {
            await admin.OpenAsync(cancellationToken);
            await using var exists = admin.CreateCommand();
            exists.CommandText = "SELECT 1 FROM pg_database WHERE datname = @name";
            exists.Parameters.AddWithValue("name", Database);
            var found = await exists.ExecuteScalarAsync(cancellationToken);
            if (found is null)
            {
                try
                {
                    await using var create = admin.CreateCommand();
                    create.CommandText = $"CREATE DATABASE {QuoteIdentifier(Database)}";
                    await create.ExecuteNonQueryAsync(cancellationToken);
                    _log?.Invoke($"已创建数据库 {Database}。");
                }
                catch (PostgresException exception) when (exception.SqlState is "42P04" or "23505")
                {
                    // 另一个进程（例如同时启动的控制台版）已经创建了同名数据库，忽略。
                    _log?.Invoke($"数据库 {Database} 已由其他进程创建。");
                }
            }
        }

        try
        {
            await EnableVectorExtensionAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == "0A000")
        {
            throw new InvalidOperationException(
                $"启用 pgvector 失败：数据库报告扩展不可用（{exception.MessageText}）。"
                + "随包便携 PostgreSQL 应该自带 pgvector（lib/vector.dll 与 share/extension/vector.control）。"
                + $"请检查 {_binDirectory} 的上一级目录里 lib 与 share 是否完整。", exception);
        }
    }

    private async Task EnableVectorExtensionAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(BuildConnectionString(Port, Database, _options));
        await connection.OpenAsync(cancellationToken);

        // 先做一次便宜的探询再决定要不要执行 DDL：
        // CREATE EXTENSION IF NOT EXISTS 虽然幂等，但它要拿锁、读 control 文件，实测每次约 300ms；
        // 而 pg_extension 的查询是毫秒级。扩展装好之后每次启动都该走这条快路。
        await using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT 1 FROM pg_extension WHERE extname = 'vector'";
            if (await probe.ExecuteScalarAsync(cancellationToken) is not null) return;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE EXTENSION IF NOT EXISTS vector;";

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            // 缺少 pgvector 时原生报错只有一句 «extension "vector" is not available»，
            // 完全看不出「是包没装」还是「装了但版本目录不对」。容器/bare-metal 上这条最容易踩，
            // 所以翻译成能照着做的两条命令。
            throw new InvalidOperationException(
                $"数据库 {Database} 启用 pgvector 失败（{exception.SqlState}）：{exception.MessageText}"
                + Environment.NewLine + "本进程使用的 PostgreSQL 二进制目录：" + _binDirectory
                + Environment.NewLine + "修法一（推荐，Debian/Ubuntu）：apt-get install -y postgresql-17-pgvector"
                + Environment.NewLine + "修法二：确认该 bin 目录同级的 lib/ 下有 vector.so、"
                + "share/extension/ 下有 vector.control（Windows 为 vector.dll）。"
                + Environment.NewLine + "知识库检索强依赖向量索引，缺它无法启动。",
                exception);
        }

        _log?.Invoke($"pgvector 已启用（数据库 {Database}）。");
    }

    private static string BuildConnectionString(int port, string database, PortablePostgresOptions options) =>
        new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = port,
            Database = database,
            Username = options.Username,
            Password = options.Password,
            ApplicationName = "MyFirstMafAgent.Api",
            Pooling = true,
            // 上限只是封顶，不是目标。真正的收敛靠下面两个空闲回收参数：
            // 没有它们时连接「只增不减」，挂机几小时就会把池子灌满，
            // 每个新 ExecutionContext 都会让 SqlSugar 在 AsyncLocal 里新建一条物理连接。
            MaxPoolSize = Math.Max(1, options.MaxPoolSize),
            ConnectionIdleLifetime = Math.Max(0, options.ConnectionIdleLifetimeSeconds),
            ConnectionPruningInterval = Math.Max(1, options.ConnectionPruningIntervalSeconds),
            // 连接**获取**超时（不是命令超时）：本地便携库建连是毫秒级，
            // 15 秒的唯一效果是让「连接池已满」拖 15 秒才报错（界面就转圈 15 秒）。
            Timeout = 5,
            CommandTimeout = 120,
            // 便携库只在 127.0.0.1 上明文跑，协商 SSL 纯属多一个往返。
            SslMode = SslMode.Disable,
            IncludeErrorDetail = true
        }.ConnectionString;

    private string BuildProbeConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(BuildConnectionString(Port, database, _options))
        {
            Timeout = 3,
            Pooling = false,
            MaxPoolSize = 1
        }.ConnectionString;
}
