using MyFirstMafAgent.Api.Application.Auth;

namespace MyFirstMafAgent.Api.Hosting;

/// <summary>网页管理员认证模块：注册会话存储、账号服务与认证服务。</summary>
public static class WebAuthModule
{
    /// <summary>注册网页认证所需的服务。</summary>
    /// <param name="services">服务集合。</param>
    /// <returns>原服务集合，便于链式调用。</returns>
    public static IServiceCollection AddWebAuth(this IServiceCollection services)
    {
        services.AddSingleton<WebSessionStore>();
        services.AddSingleton<AdminAccountService>();
        services.AddSingleton<WebAuthService>();
        return services;
    }
}
