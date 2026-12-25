using Microsoft.Extensions.Configuration;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Infrastructure.PortablePostgres;

/// <summary>
/// 便携式 PostgreSQL 生命周期管理（全部在 .NET API 里做完）：
/// 首次运行 <c>initdb</c> 建集群 → <c>pg_ctl start</c> 拉起 → 等待就绪 → 确保目标数据库存在
/// → 启用 pgvector → 为 API 提供连接串；应用退出时 <c>pg_ctl stop</c>。
///
/// <para>
/// 桌面壳（Electron）不参与这一步：它只负责启动 <c>Zhijian.Api.exe</c>、等
/// <c>/api/health</c> 返回 200、然后加载页面。数据库起不来时 API 起不来，健康检查也就永远不通过，
/// 壳只需要把 API 的日志展示给用户。
/// </para>
///
/// <para>
/// 目录约定：
/// <list type="bullet">
///   <item>程序：<c>ExternalTools/pgSQL/{rid}/bin</c>（整棵 pgsql 树，含 <c>lib</c> / <c>share</c>）。</item>
///   <item>数据：<c>{便携根目录}\pgdata</c>，首次启动时 initdb。</item>
///   <item>日志：<c>{便携根目录}\pglogs\postgres.log</c>（**不能**放进数据目录，见
///         <see cref="AppPaths.PostgresLogFolderName"/>）。</item>
/// </list>
/// </para>
///
/// <para>
/// 原先单文件超过 1200 行，现按职责拆成 <c>partial</c> 分部：
/// <list type="bullet">
///   <item>本文件：状态字段、构造与属性，<see cref="StartAsync"/> 主流程、停止与释放；</item>
///   <item><c>.Paths.cs</c>：路径解析、可写性/ASCII 校验、镜像、端口探测与通用小工具；</item>
///   <item><c>.Lifecycle.cs</c>：initdb、pg_ctl start/stop、就绪等待、建库与 pgvector、连接串；</item>
///   <item><c>.Processes.cs</c>：<c>postmaster.pid</c> 解读、残留实例等待与强制清理。</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class PortablePostgresHost : IAsyncDisposable
{
    /// <summary>随包便携 PostgreSQL 的主版本；数据目录的主版本必须与之一致才能复用。</summary>
    internal const string ExpectedMajorVersion = "17";

    private const string PgCtlCommand = "pg_ctl";
    private const string InitDbCommand = "initdb";
    private const string PgVersionFileName = "PG_VERSION";
    private const string PidFileName = "postmaster.pid";
    private const string ServerLogFileName = "postgres.log";
    private const string StartOutputFileName = "pgctl-start.out";
    private const string StopOutputFileName = "pgctl-stop.out";
    private const string InitDbOutputFileName = "pgctl-initdb.out";

    private readonly string _binDirectory;
    private readonly string _dataDirectory;
    private readonly string _logDirectory;
    private readonly PortablePostgresOptions _options;
    private readonly Action<string>? _log;
    private readonly bool _startedByUs;
    private bool _stopped;

    private PortablePostgresHost(
        string binDirectory,
        string dataDirectory,
        string logDirectory,
        int port,
        string database,
        PortablePostgresOptions options,
        bool startedByUs,
        Action<string>? log)
    {
        _binDirectory = binDirectory;
        _dataDirectory = dataDirectory;
        _logDirectory = logDirectory;
        _options = options;
        _startedByUs = startedByUs;
        _log = log;
        Port = port;
        Database = database;
        ConnectionString = BuildConnectionString(port, database, options);
    }

    public string ConnectionString { get; }

    public int Port { get; }

    public string Database { get; }

    /// <summary>PostgreSQL 数据目录（集群目录）。</summary>
    public string DataDirectory => _dataDirectory;

    /// <summary>服务器日志（<c>pg_ctl -l</c> 的输出）。</summary>
    public string ServerLogPath => Path.Combine(_logDirectory, ServerLogFileName);

    /// <summary>是否由本次进程启动（否则是复用上一次残留的实例，退出时不该停）。</summary>
    public bool StartedByUs => _startedByUs;

    /// <summary>
    /// 根据配置决定是否需要启动便携数据库。已存在外部连接串时直接返回 null。
    /// </summary>
    /// <param name="configuration">应用配置，用于读取 <c>PortablePostgres</c> 节与连接串。</param>
    /// <param name="contentRoot">应用内容根目录（解析相对路径的基准）。</param>
    /// <param name="log">可选的诊断输出。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task<PortablePostgresHost?> StartAsync(
        IConfiguration configuration,
        string contentRoot,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var options = configuration.GetSection(PortablePostgresOptions.SectionName)
            .Get<PortablePostgresOptions>() ?? new PortablePostgresOptions();

        if (!options.Enabled)
        {
            log?.Invoke("便携 PostgreSQL 已禁用。");
            return null;
        }

        var configuredConnectionString = configuration.GetConnectionString("KnowledgeBase");
        if (!string.IsNullOrWhiteSpace(configuredConnectionString) && options.RespectExternalConnectionString)
        {
            // 带上脱敏后的连接串：光说“检测到外部连接串”时，用户没法把它和紧接着的
            // 连接失败对应起来（尤其当连接串来自 user secrets，appsettings 里什么都看不到）。
            log?.Invoke("检测到外部数据库连接串，跳过便携 PostgreSQL："
                + Persistence.ConnectionPreflight.Mask(configuredConnectionString));
            return null;
        }

        EnsureNotElevated();

        var rootFailures = new List<string>();
        var portableRoot = ResolvePortableRoot(contentRoot, options, rootFailures)
            ?? throw new InvalidOperationException(BuildNoWritableRootMessage(rootFailures));

        // 「程序目录兜底」只在**自动挑选**时才是问题：说明用户目录整片不可写（安全软件/受控文件夹访问），
        // 数据因此跟着程序走，覆盖安装/删除程序目录会连带数据。显式配了 RootDirectory 不算兜底
        // （容器里 RootDirectory=/app/App_Data 正好在 contentRoot 之下，那是有意的挂卷位置）。
        if (string.IsNullOrWhiteSpace(options.RootDirectory) && IsUnder(portableRoot, contentRoot))
        {
            log?.Invoke($"警告：用户数据目录不可写，便携数据库改用程序目录下的 {portableRoot}。"
                + "该位置随程序目录一起被覆盖安装/删除，长期使用请把应用放进纯英文的自定义目录并配置 PortablePostgres:RootDirectory。");
        }

        var binDirectory = ResolvePostgresBinDirectory(contentRoot, options, log)
            ?? throw new FileNotFoundException(BuildMissingDistributionMessage(contentRoot, options), options.BinDirectory);

        var dataDirectory = ResolveDataDirectory(options, contentRoot, portableRoot);
        var logDirectory = Path.Combine(portableRoot, AppPaths.PostgresLogFolderName);

        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(logDirectory);

        binDirectory = await EnsureRunnableBinDirectoryAsync(binDirectory, portableRoot, log, cancellationToken);
        EnsureExecutableBinaries(binDirectory);

        WarnAboutLegacyCluster(portableRoot, dataDirectory, log);

        // 上一次进程异常退出时数据库可能仍在运行：优先复用，避免端口冲突和数据目录争用。
        var runningPort = TryReadRunningInstancePort(dataDirectory);
        if (runningPort is { } port)
        {
            if (await CanConnectAsync(port, "postgres", options, cancellationToken))
            {
                log?.Invoke($"检测到已在运行的 PostgreSQL（端口 {port}，数据目录 {dataDirectory}），直接复用。");
                var reused = new PortablePostgresHost(
                    binDirectory, dataDirectory, logDirectory, port, options.Database, options, startedByUs: false, log);
                await reused.EnsureDatabaseAndVectorAsync(cancellationToken);
                return reused;
            }

            // pid 文件里的进程还活着，但连不上——典型场景是「上一次关机被宿主强杀，
            // pg_ctl stop 执行到一半」。此时数据目录的 postmaster.pid 仍然有效，
            // 若继续往下走会在**同一个数据目录**上再起一个实例：pg_ctl 会因为
            // postmaster.pid 已存在而失败，异常一路冒到 Program.cs 变成未处理异常
            // （退出码 0xE0434352），而 Electron 的 stdio 是 ignore，堆栈完全看不到。
            // 表现就是「关闭后再打开，应用起不来 / 连不上」。
            // 正确做法是等旧实例退干净，再决定是否要强制清理。
            log?.Invoke($"检测到残留的 PostgreSQL（端口 {port}）但尚未接受连接，等待它退出…");
            if (await WaitForStaleInstanceToExitAsync(dataDirectory, cancellationToken, log))
            {
                log?.Invoke("残留实例已退出，继续启动。");
            }
            else
            {
                log?.Invoke("残留实例在等待时间内未退出，强制结束进程树后继续。");
                KillPostmasterByPidFile(dataDirectory, log);
                // 给操作系统一点时间回收端口与文件句柄。
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }

        await EnsureClusterInitializedAsync(binDirectory, dataDirectory, logDirectory, options, log, cancellationToken);

        // 集群建好之后才能确定 postgresql.conf 在（首次启动时它刚被 initdb 写出来）。
        EnsureUnixSocketDirectory(dataDirectory, portableRoot, log);
        EnsureJitDisabled(dataDirectory, log);

        var freePort = FindAvailablePort(options.Port);
        var host = new PortablePostgresHost(
            binDirectory, dataDirectory, logDirectory, freePort, options.Database, options, startedByUs: true, log);

        try
        {
            await host.StartServerAsync(cancellationToken);
            await host.EnsureDatabaseAndVectorAsync(cancellationToken);
            return host;
        }
        catch
        {
            await host.StopAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// <c>pg_ctl stop -m fast</c>：等待事务回滚、刷盘后干净退出。
    /// 不用 <c>immediate</c>（等价于断电，下次启动要做崩溃恢复）。
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stopped) return;
        _stopped = true;

        if (!_startedByUs || !_options.StopOnExit)
        {
            _log?.Invoke("便携 PostgreSQL 由其他进程启动（或已配置 StopOnExit=false），保留运行。");
            return;
        }

        _log?.Invoke("正在停止便携 PostgreSQL...");

        var pgCtl = Path.Combine(_binDirectory, PlatformRuntime.WithSuffix(PgCtlCommand));
        try
        {
            var result = await PgProcessRunner.RunAsync(
                pgCtl,
                ["stop", "-D", _dataDirectory, "-m", "fast", "-w", "-t", "60"],
                Path.Combine(_logDirectory, StopOutputFileName),
                TimeSpan.FromSeconds(75),
                cancellationToken);

            if (result.Succeeded)
            {
                _log?.Invoke("便携 PostgreSQL 已停止。");
                return;
            }

            _log?.Invoke($"pg_ctl stop 返回 {result.ExitCode}：{TrimOutput(result.Output)}");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log?.Invoke($"停止便携 PostgreSQL 失败：{exception.Message}");
        }

        KillPostmaster();
    }

    /// <summary>兜底：pg_ctl 停不掉（例如 pid 文件丢失）时直接结束 postmaster 进程树。</summary>
    private void KillPostmaster() => KillPostmasterByPidFile(_dataDirectory, _log);

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
    }
}
