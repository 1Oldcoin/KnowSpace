using System.Collections.Concurrent;
using MyFirstMafAgent.Api.Application.Plugins;
using MyFirstMafAgent.Plugins.Sdk;

namespace MyFirstMafAgent.Api.Plugins;

/// <summary>
/// 插件发现与启动闸门：扫描目录、重扫、注册态解析、四道闸门、状态快照、宿主创建。
///
/// <para>
/// 这里的每个方法都只回答问题「这个插件现在该是什么状态」，
/// 不做安装/卸载等会改动磁盘的动作（那些在 <c>.Operations.cs</c>）。
/// </para>
/// </summary>
public sealed partial class PluginManager
{
    /// <summary>扫描插件目录并启动已启用且通过全部闸门的插件。任何单个插件失败都不阻止核心启动。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;

        if (!_options.Enabled)
        {
            _logger.LogInformation("Plugin runtime is disabled by configuration");
            return;
        }

        Directory.CreateDirectory(_paths.Root);
        await LoadRegistrationsAsync(cancellationToken).ConfigureAwait(false);

        var loads = _loader.Scan(_paths.Root);
        foreach (var load in loads)
            _loads[load.Id] = load;

        // 插件数量刻意不设上限：扫描不截断、列表不分页、注册表不设配额。
        // 唯一收敛的是“同时 spawn 多少进程”，否则上百个插件会同时创建上百个子进程 + 上百次握手。
        var concurrency = Math.Clamp(_options.StartupConcurrency, 1, 64);
        _logger.LogInformation(
            "Discovered {Count} plugin(s) under {RootPath}; starting them with concurrency {Concurrency} (no plugin count limit)",
            loads.Count, _paths.Root, concurrency);

        await Parallel.ForEachAsync(
            loads,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            async (load, token) =>
            {
                if (!load.IsUsable)
                {
                    GetOrCreateHost(load).MarkNotStarted(
                        PluginState.Failed,
                        string.Join("; ", load.Validation.Errors));
                    return;
                }

                await StartSafelyAsync(load, PluginActors.System, silent: true, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
    }

    /// <summary>
    /// 重新扫描插件目录：新放进来的目录会被发现并启动，已删除的目录会被清理。
    ///
    /// <para>
    /// 为什么需要它：插件数量没有上限、也不需要签名，最自然的用法就是“把文件夹拷进去 → 它就该出现”。
    /// 进程重扫而不是“重启 API”对使用者是两回事：重启会中断正在跑的解析任务与对话。
    /// </para>
    /// </summary>
    public async Task<PluginRescanResult> RescanAsync(string actor, CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadRegistrationsAsync(cancellationToken).ConfigureAwait(false);

            var loads = _loader.Scan(_paths.Root);
            var discovered = new List<string>(loads.Count);
            var started = new List<string>();
            var failed = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var load in loads)
            {
                seen.Add(load.Id);
                discovered.Add(load.Id);

                var isNew = !_loads.TryGetValue(load.Id, out var previous)
                    || !string.Equals(previous.Directory, load.Directory, StringComparison.OrdinalIgnoreCase);

                _loads[load.Id] = load;

                if (!isNew && GetOrCreateHost(load).State is PluginState.Running or PluginState.Degraded or PluginState.Starting)
                {
                    // 已经在跑且目录没变：不动它，避免把在途调用打断。
                    continue;
                }

                if (!load.IsUsable)
                {
                    GetOrCreateHost(load).MarkNotStarted(PluginState.Failed, string.Join("; ", load.Validation.Errors));
                    failed.Add(load.Id);
                    continue;
                }

                var state = await StartSafelyAsync(load, actor, silent: true, cancellationToken).ConfigureAwait(false);
                if (state is PluginState.Running or PluginState.Degraded) started.Add(load.Id);
                else failed.Add(load.Id);
            }

            // 目录已经被删掉的插件：停进程并从内存里移除，否则列表会一直挂着一个幽灵条目。
            var removed = new List<string>();
            foreach (var pluginId in _loads.Keys.ToArray())
            {
                if (seen.Contains(pluginId)) continue;

                if (_hosts.TryRemove(pluginId, out var host))
                    await host.DisposeAsync().ConfigureAwait(false);

                _loads.TryRemove(pluginId, out _);
                _integrity.TryRemove(pluginId, out _);
                _limiter.Forget(pluginId);
                removed.Add(pluginId);
            }

            _logger.LogInformation(
                "Plugin rescan by {Actor}: discovered {Discovered}, started {Started}, failed {Failed}, removed {Removed}",
                actor, discovered.Count, started.Count, failed.Count, removed.Count);

            return new PluginRescanResult(discovered, started, failed, removed);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task LoadRegistrationsAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var registration in await _registry.GetAllAsync(cancellationToken).ConfigureAwait(false))
                _registrations[registration.PluginId] = registration;
        }
        catch (Exception exception)
        {
            // 数据库不可用时插件仍按 manifest 发现，只是读不到用户意图：
            // 此时按配置默认值处理（EnabledPluginIds 白名单 + 不自动授权）。
            _logger.LogError(exception, "Failed to load plugin registrations; falling back to configuration defaults");
        }
    }

    /// <summary>
    /// 启动单个插件，并按顺序执行四道闸门。返回最终状态；
    /// 失败原因同时写入 <see cref="PluginProcessHost.LastError"/> 与审计。
    /// </summary>
    private async Task<PluginState> StartSafelyAsync(
        PluginManifestLoadResult load,
        string actor,
        bool silent,
        CancellationToken cancellationToken)
    {
        var host = GetOrCreateHost(load);
        var manifest = load.Manifest!;

        try
        {
            var registration = await ResolveRegistrationAsync(load, cancellationToken).ConfigureAwait(false);

            // 闸门 1：用户是否启用（持久化状态 + 配置白名单，两者都要满足）。
            if (!registration.Enabled)
            {
                host.MarkNotStarted(PluginState.Disabled, "插件已停用");
                return PluginState.Disabled;
            }

            if (!IsAllowedByConfiguration(registration.PluginId))
            {
                host.MarkNotStarted(PluginState.Disabled, "未包含在 Plugins:EnabledPluginIds 白名单中");
                return PluginState.Disabled;
            }

            // 闸门 2：完整性（摘要/签名）。
            var integrity = await _verifier
                .VerifyAsync(load.Directory, manifest, cancellationToken)
                .ConfigureAwait(false);
            _integrity[registration.PluginId] = integrity;

            if (!integrity.IsAcceptable)
            {
                host.MarkNotStarted(
                    PluginState.Failed,
                    $"完整性校验未通过：{string.Join("; ", integrity.Errors)}");

                await _audit.RecordAsync(
                    registration.PluginId,
                    PluginAuditActions.IntegrityRejected,
                    null,
                    actor,
                    PluginAuditOutcomes.Denied,
                    0,
                    string.Join("; ", integrity.Errors),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return PluginState.Failed;
            }

            // 闸门 3：必填配置是否已填写。
            if (RequiresConfiguration(manifest) && string.IsNullOrWhiteSpace(registration.ConfigJson))
            {
                host.MarkNotStarted(
                    PluginState.NeedsConfiguration,
                    $"插件需要配置：{string.Join(", ", manifest.Config!.Required)}");
                return PluginState.NeedsConfiguration;
            }

            // 闸门 4：权限授予。
            var decision = PluginAccessPolicy.CheckStart(
                DeclaredPermissions(manifest),
                registration.GrantedPermissions,
                _options.AutoGrantPermissions);

            if (!decision.IsAllowed)
            {
                host.MarkNotStarted(PluginState.PermissionRequired, decision.Reason);
                return PluginState.PermissionRequired;
            }

            await host.StartAsync(registration, cancellationToken).ConfigureAwait(false);

            if (!silent)
            {
                await _audit.RecordAsync(
                    registration.PluginId,
                    PluginAuditActions.Start,
                    null,
                    actor,
                    PluginAuditOutcomes.Success,
                    0,
                    $"v{manifest.Version}",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            await PersistStateAsync(registration, host, cancellationToken).ConfigureAwait(false);
            return host.State;
        }
        catch (Exception exception)
        {
            // 单个插件失败不得阻止核心启动。
            _logger.LogError(exception, "Plugin {PluginId} could not be started; continuing without it", load.Id);

            await _audit.RecordAsync(
                load.Id,
                PluginAuditActions.Start,
                null,
                actor,
                PluginAuditOutcomes.Failure,
                0,
                exception.Message,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return host.State;
        }
    }

    /// <summary>读取或刷新安装态：保留用户意图（启用/配置/授权），只同步 manifest 自述与版本。</summary>
    private async Task<PluginRegistration> ResolveRegistrationAsync(
        PluginManifestLoadResult load,
        CancellationToken cancellationToken)
    {
        var manifest = load.Manifest!;

        if (_registrations.TryGetValue(manifest.Id, out var existing)
            && string.Equals(existing.Version, manifest.Version, StringComparison.Ordinal))
        {
            return existing;
        }

        var merged = existing is null
            ? PluginRegistration.Create(
                manifest.Id,
                manifest.Name,
                manifest.Version,
                manifest.Publisher,
                enabled: true,
                configJson: string.Empty,
                grantedPermissions: [])
            : existing with
            {
                Name = manifest.Name,
                Version = manifest.Version,
                Publisher = manifest.Publisher,
                UpdatedAt = DateTimeOffset.UtcNow
            };

        _registrations[manifest.Id] = merged;

        try
        {
            await _registry.SaveAsync(merged, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to persist registration for plugin {PluginId}", manifest.Id);
        }

        return merged;
    }

    private bool IsAllowedByConfiguration(string pluginId) =>
        _options.EnabledPluginIds.Count == 0
        || _options.EnabledPluginIds.Contains(pluginId, StringComparer.OrdinalIgnoreCase);

    private static bool RequiresConfiguration(PluginManifest manifest) =>
        manifest.Config?.Required.Count > 0;

    private static IReadOnlyList<string> DeclaredPermissions(PluginManifest manifest) =>
        manifest.Capabilities
            .SelectMany(capability => capability.Permissions)
            .Concat(manifest.Permissions)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>状态快照：文件布局 + 运行时 + 用户意图 + 完整性，供界面一次拿全。</summary>
    public IReadOnlyList<PluginStatusSnapshot> GetStatuses()
    {
        var ids = _loads.Keys.Union(_hosts.Keys, StringComparer.Ordinal).ToList();
        var snapshots = new List<PluginStatusSnapshot>(ids.Count);

        foreach (var id in ids)
        {
            _loads.TryGetValue(id, out var load);
            _hosts.TryGetValue(id, out var host);
            _registrations.TryGetValue(id, out var registration);
            _integrity.TryGetValue(id, out var integrity);

            var manifest = load?.Manifest;
            var health = host?.LastHealth;
            var state = host?.State
                ?? (load?.IsUsable == true ? PluginState.Discovered : PluginState.Failed);

            var declared = manifest is null ? [] : DeclaredPermissions(manifest);
            var granted = registration?.GrantedPermissions ?? [];
            var missing = declared
                .Where(permission => !granted.Contains(permission, StringComparer.OrdinalIgnoreCase))
                .ToList();

            snapshots.Add(new PluginStatusSnapshot(
                id,
                manifest?.Name ?? id,
                manifest?.Version ?? "0.0.0",
                manifest?.Publisher ?? string.Empty,
                state.ToString(),
                load?.Directory ?? string.Empty,
                host?.Capabilities.Select(capability => capability.Id).ToList()
                    ?? manifest?.Capabilities.Select(capability => capability.Id).ToList()
                    ?? [],
                health is null
                    ? null
                    : $"{health.Status}{(string.IsNullOrWhiteSpace(health.Detail) ? string.Empty : $": {health.Detail}")}",
                host?.LastError ?? (load is { IsUsable: false } ? string.Join("; ", load.Validation.Errors) : null),
                registration?.Enabled ?? true,
                load?.ActiveVersion,
                load?.InstalledVersions ?? [],
                granted,
                missing,
                integrity?.Status,
                IsConfigured(manifest, registration),
                host?.InFlightInvocations ?? 0,
                host?.IsDraining ?? false,
                host?.Isolation.Short));
        }

        return snapshots.OrderBy(snapshot => snapshot.Id, StringComparer.Ordinal).ToList();
    }

    private static bool IsConfigured(PluginManifest? manifest, PluginRegistration? registration) =>
        manifest is null
        || manifest.Config?.Required.Count is null or 0
        || !string.IsNullOrWhiteSpace(registration?.ConfigJson);

    public PluginProcessHost? FindHost(string pluginId) =>
        _hosts.TryGetValue(pluginId, out var host) ? host : null;

    /// <summary>
    /// 定时同步是否应继续为该插件排队：已安装、且未被用户停用。
    ///
    /// <para>
    /// 不要求进程正在运行：任务真正执行时会按需拉起（并用退避避免崩溃循环）。
    /// 但用户明确停用过的插件绝不能被“定时同步”偷偷拉起来。
    /// </para>
    /// </summary>
    public bool IsScheduledSyncEligible(string pluginId) =>
        _hosts.ContainsKey(pluginId)
        && (!_registrations.TryGetValue(pluginId, out var registration) || registration.Enabled);

    public IReadOnlyList<PluginProcessHost> RunningHosts =>
        _hosts.Values.Where(host => host.State is PluginState.Running or PluginState.Degraded).ToList();

    public Task<IReadOnlyList<PluginAuditRecord>> GetAuditAsync(
        string? pluginId,
        int limit,
        CancellationToken cancellationToken) =>
        _registry.QueryAuditAsync(pluginId, limit, cancellationToken);

    /// <summary>取已存在或新建一个宿主；目录（版本）变过时旧宿主连同进程一起丢弃。</summary>
    private PluginProcessHost GetOrCreateHost(PluginManifestLoadResult load)
    {
        if (_hosts.TryGetValue(load.Id, out var existing))
        {
            if (string.Equals(existing.Directory, load.Directory, StringComparison.OrdinalIgnoreCase))
                return existing;

            // 版本已切换：旧宿主连同进程一起丢弃。
            _ = existing.DisposeAsync();
        }

        var dataDirectory = _paths.DataDirectory(load.Id);
        Directory.CreateDirectory(dataDirectory);

        var host = new PluginProcessHost(
            load,
            _options,
            dataDirectory,
            _limiter,
            _loggerFactory.CreateLogger($"Plugin.{load.Id}"),
            _paths.Root);

        _hosts[load.Id] = host;
        return host;
    }
}
