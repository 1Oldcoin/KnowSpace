using System.Text.Json;
using System.Text.Json.Nodes;
using MyFirstMafAgent.Api.Application.Plugins;
using MyFirstMafAgent.Plugins.Sdk;

namespace MyFirstMafAgent.Api.Plugins;

/// <summary>
/// 插件配置校验与安装记录读写。
///
/// <para>
/// 安装记录（<see cref="PluginRegistration"/>）是「用户意图」的持久化形态：
/// 启用、配置、授权、范围与上次状态都在这里。<c>_registrations</c> 是它的进程内缓存，
/// 所有写入都必须同时更新缓存与数据库，否则同一进程内的后续判定会看到旧值。
/// </para>
/// </summary>
public sealed partial class PluginManager
{
    // ───────────────────────────── 配置与状态 ─────────────────────────────

    /// <summary>按 manifest 的 JSON Schema 校验配置；空配置只允许在没有必填项时通过。</summary>
    public static IReadOnlyList<string> ValidateConfig(PluginManifest manifest, string configJson)
    {
        var errors = new List<string>();
        var contract = manifest.Config;

        if (string.IsNullOrWhiteSpace(configJson))
        {
            if (contract?.Required.Count > 0)
                errors.Add($"缺少必填配置：{string.Join(", ", contract.Required)}");

            return errors;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(configJson);
        }
        catch (JsonException)
        {
            return ["配置不是合法的 JSON"];
        }

        if (node is not JsonObject configObject)
            return ["配置必须是 JSON 对象"];

        errors.AddRange(JsonSchemaLite.Validate(contract?.Schema, configObject));

        if (contract is not null)
        {
            foreach (var required in contract.Required)
            {
                if (!configObject.ContainsKey(required))
                    errors.Add($"必填字段 {required} 缺失");
            }
        }

        return errors;
    }

    private async Task<PluginRegistration?> GetRegistrationAsync(string pluginId, CancellationToken cancellationToken)
    {
        if (_registrations.TryGetValue(pluginId, out var cached)) return cached;

        try
        {
            var stored = await _registry.GetAsync(pluginId, cancellationToken).ConfigureAwait(false);
            if (stored is not null) _registrations[pluginId] = stored;
            return stored;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to read registration for plugin {PluginId}", pluginId);
            return null;
        }
    }

    private async Task SaveRegistrationAsync(PluginRegistration registration, CancellationToken cancellationToken)
    {
        _registrations[registration.PluginId] = registration;

        try
        {
            await _registry.SaveAsync(registration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to persist registration for plugin {PluginId}", registration.PluginId);
        }
    }

    /// <summary>把运行时状态回写到安装记录，便于重启后仍能看到上次失败原因。</summary>
    private async Task PersistStateAsync(
        PluginRegistration registration,
        PluginProcessHost host,
        CancellationToken cancellationToken)
    {
        var snapshot = registration with
        {
            LastKnownState = host.State.ToString(),
            LastError = host.LastError,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _registrations[registration.PluginId] = snapshot;

        try
        {
            await _registry.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Failed to persist runtime state for plugin {PluginId}", registration.PluginId);
        }
    }
}
