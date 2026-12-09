using MyFirstMafAgent.Api.Application.Backup;
using MyFirstMafAgent.Api.Infrastructure.Backup;

namespace MyFirstMafAgent.Api.Hosting;

/// <summary>
/// 备份模块：只注册一个服务。端点由 <c>ApiEndpointMappings</c> 统一挂载，
/// 启动期的恢复应用由 <c>ApiHost</c> 在建立连接池之前调用。
/// </summary>
public static class BackupModule
{
    /// <summary>注册备份能力（单例：无状态，内部只读配置与文件系统）。</summary>
    /// <param name="services">服务集合。</param>
    /// <returns>同一个服务集合，便于链式调用。</returns>
    public static IServiceCollection AddBackupModule(this IServiceCollection services)
    {
        services.AddSingleton<IBackupService, BackupService>();
        return services;
    }
}
