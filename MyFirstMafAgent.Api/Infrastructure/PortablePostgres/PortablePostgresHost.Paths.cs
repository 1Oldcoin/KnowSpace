using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Infrastructure.PortablePostgres;

/// <summary>
/// 便携根目录/数据目录/可执行文件目录的解析与校验，以及路径、端口、文本这些通用小工具。
///
/// <para>
/// 这一组方法全部是静态的、不依赖实例状态，因此可以被启动流程、卸载钩子和诊断脚本同样复用。
/// 校验失败时要给出「改成什么」而不只是「不合法」，这是这些报错文案普遍偏长的原因。
/// </para>
/// </summary>
public sealed partial class PortablePostgresHost
{
    private static PortablePostgresOptions? ReadOptionsFromAppSettings(string contentRoot)
    {
        var path = Path.Combine(contentRoot, "appsettings.json");
        if (!File.Exists(path)) return new PortablePostgresOptions();

        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        if (!document.RootElement.TryGetProperty(PortablePostgresOptions.SectionName, out var section))
            return new PortablePostgresOptions();

        return section.Deserialize<PortablePostgresOptions>(new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new PortablePostgresOptions();
    }

    /// <summary>
    /// PostgreSQL 拒绝在提权进程里运行（<c>initdb</c> / <c>postgres</c> 检测到管理员令牌会直接退出：
    /// <c>Execution of PostgreSQL by a user with administrative permissions is not permitted</c>）。
    /// 安装器/快捷方式若带“以管理员身份运行”，数据库就永远起不来，所以在这里提前拦下并说清原因。
    /// </summary>
    private static void EnsureNotElevated()
    {
        if (OperatingSystem.IsWindows())
        {
            bool elevated;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException)
            {
                return;
            }

            if (!elevated) return;

            throw new InvalidOperationException(
                "当前进程以管理员权限运行，便携 PostgreSQL 无法启动（initdb/postgres 会拒绝提权令牌："
                + "Execution of PostgreSQL by a user with administrative permissions is not permitted）。"
                + "请以普通用户身份启动本程序；如果确实需要提权，请改用外部 PostgreSQL 并配置 ConnectionStrings:KnowledgeBase。");
        }

        // Linux/macOS：postgres 同样拒绝以 root 运行（"cannot be run as root"）。
        // 容器里如果忘了 USER 指令就会撞到这条，报错信息必须直接指向修法。
        if (!Environment.IsPrivilegedProcess) return;

        throw new InvalidOperationException(
            "当前进程以 root 运行，便携 PostgreSQL 无法启动（initdb/postgres 明确拒绝 root）。"
            + "请在容器里用非 root 用户运行（Dockerfile 已内置 USER app），"
            + "或用 --user 指定非 root 账号；也可以关掉便携库改用外部 PostgreSQL："
            + "PortablePostgres__Enabled=false + ConnectionStrings__KnowledgeBase。");
    }

    /// <summary>
    /// 返回一个可写的便携根目录。纯 ASCII 路径优先（PostgreSQL 官方建议数据目录无中文、无空格），
    /// 顺序见 <see cref="AppPaths.PortableDataRootCandidates"/>：用户数据目录 → 临时目录 →
    /// 公共程序数据 → 用户主目录 → **程序目录下的 App_Data（便携兜底）**。
    ///
    /// <para>
    /// 配置了 <see cref="PortablePostgresOptions.RootDirectory"/> 时只认配置值，不再回落，
    /// 否则用户明明指定了目录、程序却悄悄跑到别处，数据会「凭空消失」。
    /// </para>
    /// </summary>
    private static string? ResolvePortableRoot(
        string contentRoot,
        PortablePostgresOptions options,
        List<string> failures)
    {
        if (!string.IsNullOrWhiteSpace(options.RootDirectory))
        {
            var configured = PlatformRuntime.ToAbsolute(contentRoot, options.RootDirectory);

            // 数据目录必须是纯 ASCII（Windows 版 PostgreSQL 的硬限制，见 EnsureAsciiDataPath）。
            EnsureAsciiDataPath(configured, "PortablePostgres:RootDirectory");

            var configuredError = TryCreateWritableDirectory(configured);
            if (configuredError is not null)
            {
                throw new InvalidOperationException(
                    $"PortablePostgres:RootDirectory 指向的目录不可写：{configured}（{configuredError}）。"
                    + AppPaths.BuildLocationAdvice() + "。");
            }

            return configured;
        }

        foreach (var candidate in AppPaths.PortableDataRootCandidates(contentRoot))
        {
            if (!AppPaths.IsAsciiPath(candidate))
            {
                failures.Add($"{candidate}（路径含非 ASCII 字符，见下方说明）");
                continue;
            }

            var error = TryCreateWritableDirectory(candidate);
            if (error is null) return candidate;

            failures.Add($"{candidate}（{error}）");
        }

        return null;
    }

    /// <summary>
    /// Windows 版 PostgreSQL 把路径按本地代码页转换，**非 ASCII 的数据目录根本初始化不了**：
    /// 实测 <c>initdb -D "C:\Word\中文目录\pgdata"</c> 会先把路径打成乱码
    /// （<c>C:/Word/ͨ���ļ�����/...</c>），然后在 post-bootstrap 阶段报
    /// <c>FATAL: invalid byte sequence for encoding "UTF8": 0xd3 0xc3</c> 并回滚。
    ///
    /// <para>
    /// 注意这条限制只针对**数据目录**：便携 PostgreSQL 的程序本体放在中文目录下是可以跑的
    /// （进程创建走 UTF-16，不经过代码页转换）。Linux / macOS 上 UTF-8 路径正常，不做限制。
    /// </para>
    /// </summary>
    private static void EnsureAsciiDataPath(string directory, string source)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (AppPaths.IsAsciiPath(directory)) return;

        throw new InvalidOperationException(
            $"{source} 必须是纯 ASCII 路径，当前为 {directory}。"
            + "Windows 版 PostgreSQL 按本地代码页转换路径，非 ASCII 数据目录会在 initdb 阶段报 "
            + "invalid byte sequence for encoding \"UTF8\"（实测）。"
            + "请改成纯英文路径（例如 D:\\Apps\\MyFirstMafAgentData），或改用外部 PostgreSQL：ConnectionStrings:KnowledgeBase。");
    }

    /// <summary>所有候选目录都不可用时的报错文案：先讲约束，再逐条列出实测失败原因。</summary>
    private static string BuildNoWritableRootMessage(IReadOnlyList<string> failures)
    {
        var details = string.Join(
            Environment.NewLine,
            failures.Select(static failure => "  - " + failure));

        return
            "找不到可写且路径为纯英文的目录来运行便携 PostgreSQL。"
            + AppPaths.BuildLocationAdvice() + "。"
            + Environment.NewLine + "已尝试的目录：" + Environment.NewLine + details
            + Environment.NewLine + "为什么要求纯英文：Windows 版 PostgreSQL 按本地代码页转换路径，"
            + "中文数据目录在 initdb 阶段就会报 invalid byte sequence for encoding \"UTF8\" 并回滚（实测）。"
            + Environment.NewLine + "排查建议："
            + Environment.NewLine + "  1) 把便携数据库的数据目录放到纯英文路径，例如 D:\\Apps\\MyFirstMafAgentData"
            + "（程序目录可以含中文，数据目录不行）；"
            + Environment.NewLine + "  2) 目录本身可写但程序仍被拒绝时，通常是安全软件（火绒/360 的文件防护、勒索防护）"
            + "或 Windows「受控文件夹访问」拦下了未签名 exe：把 Zhijian.Api.exe（或整个应用目录）加入白名单后重试；"
            + Environment.NewLine + "  3) 也可以显式指定一个纯英文可写目录：PortablePostgres:RootDirectory；"
            + Environment.NewLine + "  4) 或者改用外部 PostgreSQL：配置 ConnectionStrings:KnowledgeBase（容器/已有实例都推荐这种方式）。";
    }

    private static string? ResolvePostgresBinDirectory(
        string contentRoot, PortablePostgresOptions options, Action<string>? log)
        => PlatformRuntime.ResolvePostgresBinDirectory(contentRoot, options.BinDirectory, log);

    /// <summary>
    /// 缺少便携 PostgreSQL 时的报错文案：写清当前平台、全部候选目录、包里应该有什么、
    /// 以及「改用外部数据库」的替代方案——而不是一句“找不到文件”。
    /// </summary>
    private static string BuildMissingDistributionMessage(string contentRoot, PortablePostgresOptions options)
    {
        var candidates = PlatformRuntime.PostgresBinCandidates()
            .Select(relative => "  - " + PlatformRuntime.ToAbsolute(contentRoot, relative) + Path.DirectorySeparatorChar + PlatformRuntime.PostgresExecutableName);

        var configured = string.IsNullOrWhiteSpace(options.BinDirectory)
            ? "（未配置，按当前平台自动定位）"
            : $"（配置值：{options.BinDirectory}）";

        return
            $"找不到便携 PostgreSQL：当前平台 {PlatformRuntime.Describe()}（RID {PlatformRuntime.RuntimeIdentifier}）。"
            + "已尝试：" + Environment.NewLine + string.Join(Environment.NewLine, candidates) + Environment.NewLine
            + "便携 PostgreSQL 必须是**整棵目录树**（含 bin / lib / share，相对位置不能拆，"
            + "只拷 bin 里的 exe 会报 0xC0000135 找不到 DLL）。"
            + Environment.NewLine + $"请把对应平台的 pgsql 目录放到 {PlatformRuntime.PortablePostgresFolder}/{PlatformRuntime.RuntimeIdentifier}/ 下"
            + $"（可用 scripts\\Download-ExternalTools.ps1 -Target pgsql 装配）{configured}；"
            + "也可以用 ConnectionStrings__KnowledgeBase 指向已有 PostgreSQL（容器部署推荐这种方式）。";
    }

    private static string ResolveDataDirectory(
        PortablePostgresOptions options,
        string contentRoot,
        string portableRoot)
    {
        var directory = string.IsNullOrWhiteSpace(options.DataDirectory)
            ? Path.Combine(portableRoot, AppPaths.PostgresDataFolderName)
            : PlatformRuntime.ToAbsolute(contentRoot, options.DataDirectory);

        EnsureAsciiDataPath(directory, "PortablePostgres:DataDirectory");

        return directory;
    }

    /// <summary>
    /// 给 <c>initdb</c> / <c>pg_ctl</c> / <c>postgres</c> 补上可执行位（Unix）。
    ///
    /// <para>
    /// 这三个二进制必须都带 +x：<c>pg_ctl</c> 自己会去 exec <c>postgres</c>，只给 <c>pg_ctl</c> 补没用。
    /// 容器里从 apt 装的 PostgreSQL 本来就有；这里兜住的是「跨平台复制」「从 zip 解出来」
    /// 以及 bare-metal 上手工部署 tar 包这几种会丢权限位的路径。Windows 上是空操作。
    /// </para>
    /// </summary>
    private static void EnsureExecutableBinaries(string binDirectory)
    {
        if (OperatingSystem.IsWindows()) return;

        foreach (var name in new[] { InitDbCommand, PgCtlCommand, PlatformRuntime.PostgresCommand })
            PlatformRuntime.EnsureExecutable(Path.Combine(binDirectory, PlatformRuntime.WithSuffix(name)));
    }

    /// <summary>
    /// Linux 上把 Unix socket 目录固定到便携根目录下（<c>{便携根}/pgsockets</c>）。
    ///
    /// <para>
    /// Debian/Ubuntu 发行的 PostgreSQL 集群模板会把 <c>unix_socket_directories</c> 设成
    /// <c>/var/run/postgresql</c>（属主 postgres、非该用户不可写）。我们是用 <c>initdb</c> 自建集群，
    /// 拿到的是二进制里的编译默认值；一旦它指向 `/var/run/postgresql`，非 root 进程启动就会
    /// 卡在「could not create lock file」/「could not bind Unix socket」，而错误信息完全不提权限。
    /// 与其赌目标发行版的编译参数，不如显式写进 <c>postgresql.conf</c>：路径可能含空格，
    /// 走配置文件比拼 <c>-o</c> 命令行可靠（conf 里单引号即可，不需要再逃一层 shell）。
    /// </para>
    ///
    /// <para>
    /// 连接全部走 TCP <c>127.0.0.1</c>，socket 目录只影响 <c>psql</c> 之类的本地客户端便利性，
    /// 所以放在数据目录旁边就够了。Windows 没有 Unix socket，直接跳过。
    /// </para>
    /// </summary>
    private static void EnsureUnixSocketDirectory(
        string dataDirectory, string portableRoot, Action<string>? log)
    {
        if (OperatingSystem.IsWindows()) return;

        var socketDirectory = Path.Combine(portableRoot, "pgsockets");
        Directory.CreateDirectory(socketDirectory);

        var confPath = Path.Combine(dataDirectory, "postgresql.conf");
        if (!File.Exists(confPath)) return;

        const string marker = "# MyFirstMafAgent: unix socket directory below";
        var conf = File.ReadAllText(confPath);

        // 已经指向同一个目录就不再重复追加（容器每次启动都会走这段）。
        if (conf.Contains("unix_socket_directories = '" + socketDirectory + "'", StringComparison.Ordinal))
            return;

        // 只需去掉既有的有效赋值：initdb 写的是注释行，保持原样即可，追加会覆盖它。
        var addition = Environment.NewLine + marker + Environment.NewLine
            + "unix_socket_directories = '" + socketDirectory.Replace("'", "''", StringComparison.Ordinal) + "'"
            + Environment.NewLine;

        File.AppendAllText(confPath, addition, new UTF8Encoding(false));
        log?.Invoke($"PostgreSQL Unix socket 目录：{socketDirectory}");
    }

    /// <summary>
    /// 关闭 PostgreSQL 的 LLVM JIT。
    ///
    /// <para>
    /// 运行时镜像裁掉了 <c>libllvm19</c>、<c>llvmjit.so</c> 与 bitcode，但 <c>jit = on</c> 时
    /// PostgreSQL 只会在首次遇到高代价查询时才尝试加载 provider，并报文件缺失。这里在每次启动前
    /// 把 <c>jit = off</c> 追加进 <c>postgresql.conf</c>；已有的旧数据目录也会被补上。
    /// </para>
    /// </summary>
    internal static void EnsureJitDisabled(string dataDirectory, Action<string>? log)
    {
        var confPath = Path.Combine(dataDirectory, "postgresql.conf");
        if (!File.Exists(confPath)) return;

        var conf = File.ReadAllText(confPath);
        if (conf.Contains("jit = off", StringComparison.Ordinal)) return;

        const string marker = "# MyFirstMafAgent: disable LLVM JIT below";
        var addition = Environment.NewLine + marker + Environment.NewLine
            + "jit = off" + Environment.NewLine;

        File.AppendAllText(confPath, addition, new UTF8Encoding(false));
        log?.Invoke("PostgreSQL JIT 已禁用（jit = off）。");
    }

    /// <summary>
    /// 确保 <c>bin</c> 目录位于一个 PostgreSQL 能正常工作的路径上。
    ///
    /// <para>
    /// Windows 版 PostgreSQL 的 <c>initdb</c> 在 post-bootstrap 阶段会把自己所在的路径按**本地代码页**
    /// 拼进子进程命令行，再由 <c>postgres.exe</c> 按 UTF8 解析。安装目录含中文时这串字节直接非法：
    /// 实测 <c>initdb</c> 报 <c>FATAL: invalid byte sequence for encoding "UTF8": 0xd3 0xc3</c>
    /// 并回滚整个集群（0xd3 0xc3 正是“用”的 GBK 编码）。把整棵树放到纯 ASCII 目录后同样的命令一次通过。
    /// </para>
    ///
    /// <para>
    /// 所以：路径含非 ASCII 时先把整棵 pgsql 树镜像到纯英文的便携根目录再运行。
    /// 附带好处：<c>postgres.exe</c> 不再锁住安装目录，覆盖安装/升级不会被“文件被占用”挡住
    /// （旧实现把单个 pg0 复制到 LOCALAPPDATA 也是这个原因）。
    /// </para>
    /// </summary>
    private static async Task<string> EnsureRunnableBinDirectoryAsync(
        string binDirectory, string portableRoot, Action<string>? log, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || AppPaths.IsAsciiPath(binDirectory)) return binDirectory;

        var sourceRoot = Path.GetDirectoryName(binDirectory.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(sourceRoot))
            throw new InvalidOperationException($"无法从 {binDirectory} 推导便携 PostgreSQL 根目录。");

        var targetRoot = Path.Combine(portableRoot, "pgsql");
        if (!AppPaths.IsAsciiPath(targetRoot))
        {
            throw new InvalidOperationException(
                $"安装路径含非 ASCII 字符（{binDirectory}），而便携 PostgreSQL 在 Windows 上无法从这样的路径启动"
                + "（initdb 会报 invalid byte sequence for encoding \"UTF8\"）。"
                + $"同时便携根目录 {targetRoot} 也不是纯英文，无法用于镜像。"
                + "请把 PortablePostgres:RootDirectory 配置成纯英文可写目录（例如 D:\\Apps\\MyFirstMafAgentData）。");
        }

        if (!IsMirrorUpToDate(sourceRoot, targetRoot))
        {
            log?.Invoke($"安装路径含非 ASCII 字符，正在把便携 PostgreSQL 镜像到纯英文目录 {targetRoot}（首次约 65 MB）...");
            await MirrorDirectoryAsync(sourceRoot, targetRoot, cancellationToken);
            log?.Invoke("便携 PostgreSQL 镜像完成。");
        }

        return Path.Combine(targetRoot, "bin");
    }

    /// <summary>用包内 <c>VERSION.txt</c> 当指纹：版本变了才重新镜像，日常启动零拷贝。</summary>
    private static bool IsMirrorUpToDate(string sourceRoot, string targetRoot)
    {
        if (!File.Exists(Path.Combine(targetRoot, "bin", PlatformRuntime.PostgresExecutableName))) return false;

        var sourceVersion = TryReadText(Path.Combine(sourceRoot, "VERSION.txt"), 512);
        if (sourceVersion is null) return true; // 没有版本戳就认为已镜像，避免每次启动都拷 65 MB。

        return string.Equals(sourceVersion, TryReadText(Path.Combine(targetRoot, "VERSION.txt"), 512), StringComparison.Ordinal);
    }

    private static async Task MirrorDirectoryAsync(
        string sourceRoot, string targetRoot, CancellationToken cancellationToken)
    {
        foreach (var source in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relative = Path.GetRelativePath(sourceRoot, source);
            var target = Path.Combine(targetRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            var sourceInfo = new FileInfo(source);
            if (File.Exists(target))
            {
                var targetInfo = new FileInfo(target);
                if (targetInfo.Length == sourceInfo.Length
                    && targetInfo.LastWriteTimeUtc == sourceInfo.LastWriteTimeUtc)
                {
                    continue;
                }
            }

            // 安全软件正在扫描时 File.Copy 可能瞬间抛 UnauthorizedAccessException，重试通常能过。
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Copy(source, target, overwrite: true);
                    break;
                }
                catch (Exception exception) when (attempt < 3
                    && exception is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(300 * attempt, cancellationToken);
                }
            }
        }
    }

    private static string? TryFindExistingDataDirectory(PortablePostgresOptions options, string contentRoot)
    {
        if (!string.IsNullOrWhiteSpace(options.DataDirectory))
        {
            var configured = PlatformRuntime.ToAbsolute(contentRoot, options.DataDirectory);
            return File.Exists(Path.Combine(configured, PgVersionFileName)) ? configured : null;
        }

        if (!string.IsNullOrWhiteSpace(options.RootDirectory))
        {
            var path = Path.Combine(
                PlatformRuntime.ToAbsolute(contentRoot, options.RootDirectory), AppPaths.PostgresDataFolderName);
            return File.Exists(Path.Combine(path, PgVersionFileName)) ? path : null;
        }

        foreach (var root in AppPaths.PortableDataRootCandidates(contentRoot))
        {
            var path = Path.Combine(root, AppPaths.PostgresDataFolderName);
            if (File.Exists(Path.Combine(path, PgVersionFileName))) return path;
        }

        return null;
    }

    /// <summary>
    /// 旧版本（pg0，内置 PostgreSQL 18）留下的数据目录无法被 17.9 读取。
    /// 不静默忽略：用户会以为“数据丢了”，必须说清是版本不兼容、原数据仍在原处。
    /// </summary>
    private static void WarnAboutLegacyCluster(string portableRoot, string dataDirectory, Action<string>? log)
    {
        if (File.Exists(Path.Combine(dataDirectory, PgVersionFileName))) return;

        foreach (var legacy in new[]
                 {
                     Path.Combine(portableRoot, "pgsql", "myfirstmafagent"),
                     Path.Combine(portableRoot, "pgsql")
                 })
        {
            if (!File.Exists(Path.Combine(legacy, PgVersionFileName))) continue;

            var version = TryReadText(Path.Combine(legacy, PgVersionFileName), 32) ?? "?";
            log?.Invoke($"警告：检测到旧版便携数据库的数据目录 {legacy}（PostgreSQL {version}），"
                + $"它是上一代内置数据库（PostgreSQL 18）的集群，当前随包版本是 {ExpectedMajorVersion}，跨大版本无法直接复用。"
                + "该目录不会被删除或修改；如需迁移，请用旧版本自带的 pg_dump 导出后导入新库。");
            return;
        }
    }

    private static int FindAvailablePort(int preferred)
    {
        for (var offset = 0; offset < 32; offset++)
        {
            var candidate = preferred + offset;
            if (candidate > 65535) break;
            if (IsPortFree(candidate)) return candidate;
        }

        throw new InvalidOperationException($"从 {preferred} 起找不到可用的 PostgreSQL 端口。");
    }

    private static bool IsPortFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static string QuoteIdentifier(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    private static string TrimOutput(string output)
    {
        var trimmed = output.Trim();
        return trimmed.Length > 4000 ? trimmed[^4000..] : trimmed;
    }

    private static string? TryReadText(string path, int maxLength)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var buffer = new char[maxLength];
            var read = reader.Read(buffer, 0, buffer.Length);
            return new string(buffer, 0, read);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响主流程。
        }
    }

    /// <summary>判断路径是否位于指定目录之下。</summary>
    private static bool IsUnder(string path, string directory)
    {
        var parent = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        var candidate = Path.GetFullPath(path);
        return candidate.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>创建目录并写入探针文件，返回 null 表示成功，否则返回失败原因。</summary>
    private static string? TryCreateWritableDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return null;
        }
        catch (Exception exception)
        {
            return AppPaths.DescribeWriteFailure(exception);
        }
    }
}
