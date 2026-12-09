using MyFirstMafAgent.Api.Application.Plugins;
using MyFirstMafAgent.Plugins.Sdk;

namespace MyFirstMafAgent.Api.Plugins;

/// <summary>
/// 插件生命周期操作：启停、配置/授权/范围变更、安装升级、排空、回滚、卸载、重启。
///
/// <para>
/// 除 <see cref="DrainAsync"/> 外，这些方法都要先拿 <c>_lifecycleGate</c>：
/// 安装、切换版本、启停交叉执行会让 active 指针与进程状态互相踩。
/// </para>
/// </summary>
public sealed partial class PluginManager
{
    // ───────────────────────────── 生命周期操作 ─────────────────────────────

    /// <summary>启用/停用插件（持久化）。停用会先停进程，启用会重新走四道闸门。</summary>
    public async Task<PluginOperationResult> SetEnabledAsync(
        string pluginId,
        bool enabled,
        string actor,
        CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loads.ContainsKey(pluginId))
                return PluginOperationResult.Fail(pluginId, $"插件 '{pluginId}' 未安装");

            var registration = await GetRegistrationAsync(pluginId, cancellationToken).ConfigureAwait(false);
            if (registration is null)
                return PluginOperationResult.Fail(pluginId, $"插件 '{pluginId}' 没有安装记录");

            await SaveRegistrationAsync(
                registration with { Enabled = enabled, UpdatedAt = DateTimeOffset.UtcNow },
                cancellationToken).ConfigureAwait(false);

            if (enabled)
            {
                if (_loads.TryGetValue(pluginId, out var load) && load.IsUsable)
                    await StartSafelyAsync(load, actor, silent: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await StopHostAsync(pluginId).ConfigureAwait(false);
                FindHost(pluginId)?.MarkNotStarted(PluginState.Disabled, "插件已停用");
            }

            await _audit.RecordAsync(
                pluginId,
                enabled ? PluginAuditActions.Enable : PluginAuditActions.Disable,
                null,
                actor,
                PluginAuditOutcomes.Success,
                0,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return PluginOperationResult.Ok(pluginId, FindHost(pluginId)?.State.ToString());
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>更新插件配置：先按 manifest 的 JSON Schema 校验，再持久化并重启插件。</summary>
    public async Task<PluginOperationResult> UpdateConfigAsync(
        string pluginId,
        string configJson,
        string actor,
        CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loads.TryGetValue(pluginId, out var load) || load.Manifest is null)
                return PluginOperationResult.Fail(pluginId, $"插件 '{pluginId}' 未安装");

            var errors = ValidateConfig(load.Manifest, configJson);
            if (errors.Count > 0) return PluginOperationResult.Fail(pluginId, [.. errors]);

            var registration = await GetRegistrationAsync(pluginId, cancellationToken).ConfigureAwait(false)
                ?? PluginRegistration.Create(
                    pluginId,
                    load.Manifest.Name,
                    load.Manifest.Version,
                    load.Manifest.Publisher,
                    enabled: true,
                    configJson: string.Empty,
                    grantedPermissions: []);

            var normalized = string.IsNullOrWhiteSpace(configJson) ? string.Empty : configJson.Trim();
            await SaveRegistrationAsync(
                registration with { ConfigJson = normalized, UpdatedAt = DateTimeOffset.UtcNow },
                cancellationToken).ConfigureAwait(false);

            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Configure,
                null,
                actor,
                PluginAuditOutcomes.Success,
                0,
                "配置已更新",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await RestartAsync(load, actor, cancellationToken).ConfigureAwait(false);
            return PluginOperationResult.Ok(pluginId, FindHost(pluginId)?.State.ToString());
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>更新授权列表。只允许授予 manifest 声明过的权限。</summary>
    public async Task<PluginOperationResult> UpdatePermissionsAsync(
        string pluginId,
        IReadOnlyList<string> permissions,
        string actor,
        CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loads.TryGetValue(pluginId, out var load) || load.Manifest is null)
                return PluginOperationResult.Fail(pluginId, $"插件 '{pluginId}' 未安装");

            var errors = PluginAccessPolicy.ValidateGrantRequest(DeclaredPermissions(load.Manifest), permissions);
            if (errors.Count > 0) return PluginOperationResult.Fail(pluginId, [.. errors]);

            var registration = await GetRegistrationAsync(pluginId, cancellationToken).ConfigureAwait(false)
                ?? PluginRegistration.Create(
                    pluginId,
                    load.Manifest.Name,
                    load.Manifest.Version,
                    load.Manifest.Publisher,
                    enabled: true,
                    configJson: string.Empty,
                    grantedPermissions: []);

            var normalized = permissions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            await SaveRegistrationAsync(
                registration with { GrantedPermissions = normalized, UpdatedAt = DateTimeOffset.UtcNow },
                cancellationToken).ConfigureAwait(false);

            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Grant,
                null,
                actor,
                PluginAuditOutcomes.Success,
                0,
                normalized.Count == 0 ? "已收回全部权限" : $"授予：{string.Join(", ", normalized)}",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await RestartAsync(load, actor, cancellationToken).ConfigureAwait(false);
            return PluginOperationResult.Ok(pluginId, FindHost(pluginId)?.State.ToString());
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 更新写入范围与配额：允许写入哪些知识库、单库最多多少条。
    /// 范围变更会立即生效（不需要重启插件），因为判定发生在核心摄取入口。
    /// </summary>
    public async Task<PluginOperationResult> UpdateScopeAsync(
        string pluginId,
        IReadOnlyList<Guid> allowedKnowledgeBaseIds,
        int maxDocuments,
        string actor,
        CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loads.TryGetValue(pluginId, out var load) || load.Manifest is null)
                return PluginOperationResult.Fail(pluginId, $"插件 '{pluginId}' 未安装");

            if (maxDocuments < 0)
                return PluginOperationResult.Fail(pluginId, "maxDocuments 不能为负数");

            // 允许写入的知识库必须真实存在，避免写一个永远匹配不上的 GUID。
            var errors = await PluginScopePolicy
                .ValidateAsync(allowedKnowledgeBaseIds, maxDocuments, _knowledgeBaseDirectory, cancellationToken)
                .ConfigureAwait(false);

            if (errors.Count > 0) return PluginOperationResult.Fail(pluginId, [.. errors]);

            var registration = await GetRegistrationAsync(pluginId, cancellationToken).ConfigureAwait(false)
                ?? PluginRegistration.Create(
                    pluginId,
                    load.Manifest.Name,
                    load.Manifest.Version,
                    load.Manifest.Publisher,
                    enabled: true,
                    configJson: string.Empty,
                    grantedPermissions: []);

            var normalized = allowedKnowledgeBaseIds.Distinct().ToList();
            await SaveRegistrationAsync(
                registration with
                {
                    AllowedKnowledgeBaseIds = normalized,
                    MaxDocuments = maxDocuments,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                cancellationToken).ConfigureAwait(false);

            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Scope,
                null,
                actor,
                PluginAuditOutcomes.Success,
                0,
                $"knowledgeBases={(normalized.Count == 0 ? "*" : string.Join(",", normalized))} maxDocuments={(maxDocuments == 0 ? "default" : maxDocuments.ToString())}",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return PluginOperationResult.Ok(pluginId, FindHost(pluginId)?.State.ToString());
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 安装或升级插件包。
    ///
    /// <para>顺序是刻意安排的：<b>先校验包 → 再排空在途调用 → 再停进程 → 才换文件</b>。</para>
    /// <list type="number">
    ///   <item><description>先校验：包有问题时正在运行的旧版本一点不受影响。</description></item>
    ///   <item><description>先排空：升级不该让正在跑的同步/工具调用变成无解释的失败。</description></item>
    ///   <item><description>先停进程：Windows 上运行中的 exe/持锁文件删不掉，不停就没法覆盖。</description></item>
    /// </list>
    /// </summary>
    public async Task<PluginInstallResult> InstallAsync(
        Stream package,
        string actor,
        CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 1) 只读校验：这一步不会动到任何生效目录。
            var staged = await _installer.StageAsync(package, cancellationToken).ConfigureAwait(false);
            using (staged)
            {
                if (!staged.Success)
                    return PluginInstallResult.Fail([.. staged.Errors]);

                // 2) 已安装则先排空并停止旧进程，否则文件替换会被占用。
                var upgrading = staged.PluginId is { } id && _loads.ContainsKey(id);
                if (upgrading)
                    await StopHostAsync(staged.PluginId!, cancellationToken).ConfigureAwait(false);

                // 3) 落盘 + 切换 active 指针。
                PluginInstallResult result;
                try
                {
                    result = await _installer
                        .InstallFromDirectoryAsync(staged.PackageDirectory, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // 旧进程刚退出时文件可能还被系统占着一瞬间。失败不能把插件留在“已停止”状态：
                    // 调用方会看到 500，但用户看到的应该是“升级失败，旧版本仍在服务”。
                    _logger.LogError(
                        exception, "Plugin {PluginId} install failed after stopping the old process", staged.PluginId);

                    if (upgrading) await TryRestoreAsync(staged.PluginId!, cancellationToken).ConfigureAwait(false);

                    return PluginInstallResult.Fail($"写入插件文件失败：{exception.Message}");
                }

                if (!result.Success || result.PluginId is null)
                {
                    if (upgrading) await TryRestoreAsync(staged.PluginId!, cancellationToken).ConfigureAwait(false);
                    return result;
                }

                await _audit.RecordAsync(
                    result.PluginId,
                    PluginAuditActions.Install,
                    null,
                    actor,
                    PluginAuditOutcomes.Success,
                    0,
                    $"v{result.Version}{(upgrading ? " (drain upgrade)" : string.Empty)} integrity={result.Integrity?.Status ?? "unknown"} digest={result.PackageDigest ?? "-"}",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                await ReloadAndStartAsync(result.PluginId, actor, cancellationToken).ConfigureAwait(false);
                return result;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 主动排空一个插件：不再接受新调用，等已发出的调用结束。
    /// 返回 false 表示超时（已有调用超过 <c>Plugins:DrainTimeoutSeconds</c> 还没结束）。
    /// </summary>
    public async Task<bool> DrainAsync(string pluginId, string actor, CancellationToken cancellationToken)
    {
        if (!_hosts.TryGetValue(pluginId, out var host)) return true;

        var drained = await host
            .DrainAsync(TimeSpan.FromSeconds(Math.Max(0, _options.DrainTimeoutSeconds)), cancellationToken)
            .ConfigureAwait(false);

        await _audit.RecordAsync(
            pluginId,
            PluginAuditActions.Drain,
            null,
            actor,
            drained ? PluginAuditOutcomes.Success : PluginAuditOutcomes.Failure,
            Math.Max(0, _options.DrainTimeoutSeconds) * 1000L,
            $"inFlight={host.InFlightInvocations} drained={drained}",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return drained;
    }

    /// <summary>回滚到上一个版本：切换指针后重启，启动失败则切回原版本。</summary>
    public async Task<PluginRollbackResult> RollbackAsync(
        string pluginId,
        string actor,
        CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loads.ContainsKey(pluginId))
                return PluginRollbackResult.Fail([$"插件 '{pluginId}' 未安装"]);

            await StopHostAsync(pluginId, cancellationToken).ConfigureAwait(false);

            var rolling = await _installer.RollbackAsync(pluginId, cancellationToken).ConfigureAwait(false);
            if (!rolling.Success) return rolling;

            var state = await ReloadAndStartAsync(pluginId, actor, cancellationToken).ConfigureAwait(false);

            if (state is PluginState.Failed or PluginState.PermissionRequired or PluginState.NeedsConfiguration)
            {
                // 回滚后的版本起不来：切回去，保持"当前可用的那个版本"仍在运行。
                var forward = await _installer.RollbackAsync(pluginId, cancellationToken).ConfigureAwait(false);
                if (forward.Success)
                    await ReloadAndStartAsync(pluginId, actor, cancellationToken).ConfigureAwait(false);

                return PluginRollbackResult.Fail(
                    [$"回滚到 {rolling.ToVersion} 后启动失败（{state}），已切回 {rolling.FromVersion}"]);
            }

            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Rollback,
                null,
                actor,
                PluginAuditOutcomes.Success,
                0,
                $"{rolling.FromVersion} → {rolling.ToVersion}",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return rolling;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>卸载：停进程、删版本目录与数据目录、删除安装记录。</summary>
    public async Task<PluginOperationResult> UninstallAsync(
        string pluginId,
        string actor,
        CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopHostAsync(pluginId, cancellationToken).ConfigureAwait(false);

            if (_hosts.TryRemove(pluginId, out var removed))
                await removed.DisposeAsync().ConfigureAwait(false);

            // 计数也要清掉：否则重装同一插件会沿用旧的“在途”状态。
            _limiter.Forget(pluginId);

            await _installer.UninstallAsync(pluginId, cancellationToken).ConfigureAwait(false);
            _loads.TryRemove(pluginId, out _);
            _registrations.TryRemove(pluginId, out _);
            _integrity.TryRemove(pluginId, out _);

            // 平台条目映射与同步游标必须一起清除：否则重装同一插件时会
            // “以为内容已经在库”，导致一条内容也拉不下来。
            try
            {
                await _itemMap.DeleteByPluginAsync(pluginId, cancellationToken).ConfigureAwait(false);
                await _syncStates.DeleteAllForPluginAsync(pluginId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to clear platform mapping for plugin {PluginId}", pluginId);
            }

            try
            {
                await _registry.DeleteAsync(pluginId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to delete registration for plugin {PluginId}", pluginId);
            }

            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Uninstall,
                null,
                actor,
                PluginAuditOutcomes.Success,
                0,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return PluginOperationResult.Ok(pluginId, PluginState.Stopped.ToString(), "插件已卸载");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>手动重启（配置或授权改动后会调用）。</summary>
    public async Task<PluginOperationResult> RestartAsync(
        string pluginId,
        string actor,
        CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loads.TryGetValue(pluginId, out var load))
                return PluginOperationResult.Fail(pluginId, $"插件 '{pluginId}' 未安装");

            var state = await RestartAsync(load, actor, cancellationToken).ConfigureAwait(false);
            return PluginOperationResult.Ok(pluginId, state.ToString());
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<PluginState> RestartAsync(
        PluginManifestLoadResult load,
        string actor,
        CancellationToken cancellationToken)
    {
        await StopHostAsync(load.Id, cancellationToken).ConfigureAwait(false);

        if (!load.IsUsable) return PluginState.Failed;

        return await StartSafelyAsync(load, actor, silent: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 停止插件进程。默认<b>先排空</b>：等正在执行的调用结束，超时才强制停止。
    /// 排空超时只记录告警不阻塞——一次卡死的调用不能成为升级的永久阻碍。
    /// </summary>
    private async Task StopHostAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        if (!_hosts.TryGetValue(pluginId, out var host)) return;

        if (host.InFlightInvocations > 0 || host.IsDraining)
        {
            var drained = await host
                .DrainAsync(TimeSpan.FromSeconds(Math.Max(0, _options.DrainTimeoutSeconds)), cancellationToken)
                .ConfigureAwait(false);

            if (!drained)
            {
                _logger.LogWarning(
                    "Plugin {PluginId} did not drain within {Timeout}s; forcing stop with {InFlight} invocation(s) in flight",
                    pluginId,
                    _options.DrainTimeoutSeconds,
                    host.InFlightInvocations);
            }
        }

        try
        {
            await host.StopAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to stop plugin {PluginId}", pluginId);
        }
    }

    /// <summary>
    /// 升级失败后的自救：把旧版本重新拉起来。
    ///
    /// <para>
    /// 升级是"先停旧进程再落盘"，所以落盘一旦失败，插件会停在"已停止"状态——
    /// 对用户来说等于"升级失败，插件也没了"。这里当场恢复旧版本，
    /// 让失败只影响这一次升级，而不是让插件停摆到下次重启。
    /// </para>
    /// </summary>
    private async Task TryRestoreAsync(string pluginId, CancellationToken cancellationToken)
    {
        try
        {
            var state = await ReloadAndStartAsync(pluginId, PluginActors.System, cancellationToken)
                .ConfigureAwait(false);

            _logger.LogWarning(
                "Plugin {PluginId} restored to its previous version after a failed upgrade (state={State})",
                pluginId,
                state);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to restore plugin {PluginId} after a failed upgrade", pluginId);
        }
    }

    /// <summary>重新从磁盘读取插件（版本可能已变）并启动。</summary>
    private async Task<PluginState> ReloadAndStartAsync(
        string pluginId,
        string actor,
        CancellationToken cancellationToken)
    {
        await StopHostAsync(pluginId, cancellationToken).ConfigureAwait(false);

        PluginManifestLoadResult load;
        try
        {
            load = _loader.LoadPlugin(_paths.PluginRoot(pluginId));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to reload plugin {PluginId}", pluginId);
            return PluginState.Failed;
        }

        _loads[pluginId] = load;

        if (!load.IsUsable)
        {
            GetOrCreateHost(load).MarkNotStarted(
                PluginState.Failed,
                string.Join("; ", load.Validation.Errors));
            return PluginState.Failed;
        }

        // 版本变化时重建宿主（旧进程已停止，目录可能已被替换）。
        if (_hosts.TryRemove(pluginId, out var stale))
            await stale.DisposeAsync().ConfigureAwait(false);

        return await StartSafelyAsync(load, actor, silent: false, cancellationToken).ConfigureAwait(false);
    }
}
