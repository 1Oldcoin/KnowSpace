using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Application.Plugins;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Plugins;

/// <summary>
/// 插件生命周期管理器：发现 → 校验 → 授权 → 启动 → 健康检查 → 停用/升级/回滚/卸载。
///
/// <para>
/// 状态分两层：进程与健康是<b>运行时</b>（易失，重启后重新发现）；
/// 启用、配置、授权与审计是<b>用户意图</b>（落库，见 <see cref="IPluginRegistry"/>）。
/// 启动判定顺序固定为：启用 → 完整性 → 配置完整性 → 权限，任一不满足都不会拉起进程。
/// </para>
///
/// <para>
/// 原先单文件超过 1300 行，现按职责拆成 <c>partial</c> 分部：
/// <list type="bullet">
///   <item>本文件：共享状态（字段/构造/缓存）与关闭流程；</item>
///   <item><c>.Discovery.cs</c>：扫描、重扫、四道闸门、状态快照、宿主创建；</item>
///   <item><c>.Invocation.cs</c>：健康检查、能力调用、崩溃退避重启；</item>
///   <item><c>.Operations.cs</c>：启停、配置/授权/范围、安装/排空/回滚/卸载/重启；</item>
///   <item><c>.Configuration.cs</c>：配置校验与安装记录读写。</item>
/// </list>
/// 分部共享同一份私有字段，改字段语义时要同时看这几个文件。
/// </para>
/// </summary>
public sealed partial class PluginManager : IAsyncDisposable, IPluginRuntime
{
    private readonly PluginOptions _options;
    private readonly PluginManifestLoader _loader;
    private readonly PluginPaths _paths;
    private readonly PluginInstaller _installer;
    private readonly PluginIntegrityVerifier _verifier;
    private readonly PluginAuditWriter _audit;
    private readonly IPluginRegistry _registry;
    private readonly IPluginItemMap _itemMap;
    private readonly IPluginSyncStateStore _syncStates;
    private readonly IKnowledgeBaseDirectory _knowledgeBaseDirectory;
    private readonly PluginInvocationLimiter _limiter;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<PluginManager> _logger;

    private readonly ConcurrentDictionary<string, PluginProcessHost> _hosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginManifestLoadResult> _loads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginRegistration> _registrations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginIntegrityReport> _integrity = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _restartAttempts = new(StringComparer.Ordinal);

    /// <summary>生命周期操作串行化：安装、切换版本、启停不能交叉执行。</summary>
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private int _initialized;
    private int _disposed;

    public PluginManager(
        IOptions<PluginOptions> options,
        PluginManifestLoader loader,
        PluginPaths paths,
        PluginInstaller installer,
        PluginIntegrityVerifier verifier,
        PluginAuditWriter audit,
        IPluginRegistry registry,
        IPluginItemMap itemMap,
        IPluginSyncStateStore syncStates,
        IKnowledgeBaseDirectory knowledgeBaseDirectory,
        PluginInvocationLimiter limiter,
        ILoggerFactory loggerFactory,
        ILogger<PluginManager> logger)
    {
        _options = options.Value;
        _loader = loader;
        _paths = paths;
        _installer = installer;
        _verifier = verifier;
        _audit = audit;
        _registry = registry;
        _itemMap = itemMap;
        _syncStates = syncStates;
        _knowledgeBaseDirectory = knowledgeBaseDirectory;
        _limiter = limiter;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    public string RootPath => _paths.Root;

    public bool IsEnabled => _options.Enabled;

    // ───────────────────────────── 关闭 ─────────────────────────────

    /// <summary>停止所有插件进程（进程退出前调用），单个失败不影响其余插件。</summary>
    public async Task StopAllAsync()
    {
        foreach (var host in _hosts.Values)
        {
            try { await host.StopAsync().ConfigureAwait(false); }
            catch (Exception exception) { _logger.LogWarning(exception, "Failed to stop plugin {PluginId}", host.Id); }
        }
    }

    /// <summary>释放全部宿主与生命周期闸门；重复调用无副作用。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        foreach (var host in _hosts.Values)
        {
            try { await host.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { /* 关闭阶段异常忽略 */ }
        }

        _hosts.Clear();
        _lifecycleGate.Dispose();
    }
}
