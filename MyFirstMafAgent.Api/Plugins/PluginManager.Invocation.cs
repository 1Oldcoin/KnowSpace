using System.Diagnostics;
using System.Text.Json.Nodes;
using MyFirstMafAgent.Api.Application.Plugins;
using MyFirstMafAgent.Plugins.Sdk;
using MyFirstMafAgent.Plugins.Sdk.Rpc;

namespace MyFirstMafAgent.Api.Plugins;

/// <summary>
/// 插件调用面：健康检查、能力调用（含副作用闸门与审计）、崩溃后的退避重启。
///
/// <para>
/// 这一组的共同约束是「不能把排空中的插件顺手拉起来」：升级期间的软下线状态
/// 必须保持到进程真正停止，否则文件被占用会让升级失败。
/// </para>
/// </summary>
public sealed partial class PluginManager
{
    // ───────────────────────────── 健康与调用 ─────────────────────────────

    /// <summary>当前各插件的并发/排队占用（运维与界面用）。</summary>
    public IReadOnlyList<PluginConcurrencySnapshot> GetConcurrencySnapshot() => _limiter.Snapshot();

    public async Task<PluginHealth> CheckHealthAsync(string pluginId, string actor, CancellationToken cancellationToken)
    {
        var host = RequireHost(pluginId);
        var health = await host.CheckHealthAsync(cancellationToken).ConfigureAwait(false);

        await _audit.RecordAsync(
            pluginId,
            PluginAuditActions.HealthCheck,
            null,
            actor,
            health.IsUsable ? PluginAuditOutcomes.Success : PluginAuditOutcomes.Failure,
            0,
            health.Detail,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return health;
    }

    /// <summary>调用插件能力：先过副作用闸门，再确保进程存活，最后写审计。</summary>
    public async Task<PluginInvocationResult> InvokeAsync(
        string pluginId,
        string capabilityId,
        JsonNode? arguments,
        PluginInvocationContext context,
        CancellationToken cancellationToken)
    {
        var host = RequireHost(pluginId);
        var registration = await GetRegistrationAsync(pluginId, cancellationToken).ConfigureAwait(false);

        if (registration is { Enabled: false })
            throw new PluginRpcException(PluginProtocol.ErrorPermissionDenied, $"插件 '{pluginId}' 已停用");

        var capability = FindCapability(host, capabilityId);

        var decision = PluginAccessPolicy.CheckInvocation(
            capability,
            context.Confirmed,
            context.Actor,
            _options.RequireConfirmationForSideEffects);

        if (!decision.IsAllowed)
        {
            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Invoke,
                capabilityId,
                context.Actor,
                PluginAuditOutcomes.Denied,
                0,
                decision.Reason,
                arguments,
                cancellationToken).ConfigureAwait(false);

            throw new PluginRpcException(PluginProtocol.ErrorPermissionDenied, decision.Reason ?? "调用被拒绝");
        }

        await EnsureStartedAsync(host, registration, cancellationToken).ConfigureAwait(false);

        var started = Stopwatch.StartNew();
        try
        {
            var result = await host.InvokeAsync(capabilityId, arguments, cancellationToken).ConfigureAwait(false);
            started.Stop();

            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Invoke,
                capabilityId,
                context.Actor,
                PluginAuditOutcomes.Success,
                started.ElapsedMilliseconds,
                $"sideEffect={capability.SideEffect}",
                arguments,
                cancellationToken).ConfigureAwait(false);

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            started.Stop();
            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Invoke,
                capabilityId,
                context.Actor,
                PluginAuditOutcomes.Cancelled,
                started.ElapsedMilliseconds,
                "调用方取消",
                arguments,
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (PluginRpcException exception)
        {
            started.Stop();
            await _audit.RecordAsync(
                pluginId,
                PluginAuditActions.Invoke,
                capabilityId,
                context.Actor,
                PluginAuditOutcomes.Failure,
                started.ElapsedMilliseconds,
                $"code={exception.Code} {exception.Message}",
                arguments,
                cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static PluginCapability FindCapability(PluginProcessHost host, string capabilityId) =>
        host.Capabilities.FirstOrDefault(capability => string.Equals(capability.Id, capabilityId, StringComparison.Ordinal))
        ?? host.Manifest.Capabilities.FirstOrDefault(capability => string.Equals(capability.Id, capabilityId, StringComparison.Ordinal))
        ?? throw new PluginRpcException(
            PluginProtocol.ErrorUnknownCapability,
            $"capability '{capabilityId}' is not declared by plugin '{host.Id}'");

    /// <summary>进程崩溃后按退避重启，避免崩溃循环打满 CPU。</summary>
    private async Task EnsureStartedAsync(
        PluginProcessHost host,
        PluginRegistration? registration,
        CancellationToken cancellationToken)
    {
        if (host.State is PluginState.Running or PluginState.Degraded or PluginState.Starting) return;

        // 排空中的插件绝不能"顺手重启"：这正是升级前主动软下线的状态，
        // 重启会把刚腾出来的进程又拉回来（文件被占用，升级必失败），
        // 也会让排空语义变成"排空了但还能调用"。
        if (host.IsDraining || host.State is PluginState.Draining)
            throw new PluginRpcException(
                PluginProtocol.ErrorUnhealthy,
                $"plugin '{host.Id}' is draining for an upgrade; retry later");

        if (host.State is PluginState.Disabled or PluginState.NeedsConfiguration or PluginState.PermissionRequired)
            throw new PluginRpcException(
                PluginProtocol.ErrorNotConfigured,
                $"plugin '{host.Id}' is not ready ({host.State}): {host.LastError}");

        if (!_options.RestartOnCrash) return;

        var backoff = TimeSpan.FromSeconds(Math.Max(5, _options.MaxRestartBackoffSeconds));

        if (_restartAttempts.TryGetValue(host.Id, out var lastAttempt)
            && DateTimeOffset.UtcNow - lastAttempt < backoff)
        {
            throw new PluginRpcException(
                PluginProtocol.ErrorUnhealthy,
                $"plugin '{host.Id}' is in restart backoff until {(lastAttempt + backoff):O}");
        }

        _restartAttempts[host.Id] = DateTimeOffset.UtcNow;
        _logger.LogInformation("Restarting plugin {PluginId}", host.Id);

        try
        {
            await host.StartAsync(registration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Plugin {PluginId} restart failed", host.Id);
        }
    }

    private PluginProcessHost RequireHost(string pluginId)
    {
        if (_hosts.TryGetValue(pluginId, out var host)) return host;

        if (_loads.TryGetValue(pluginId, out var load) && !load.IsUsable)
            throw new PluginRpcException(
                PluginProtocol.ErrorUnhealthy,
                $"plugin '{pluginId}' is not usable: {string.Join("; ", load.Validation.Errors)}");

        throw new PluginRpcException(PluginProtocol.ErrorUnknownCapability, $"plugin '{pluginId}' is not installed");
    }
}
