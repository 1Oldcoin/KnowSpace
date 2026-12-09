using ModelContextProtocol.Protocol;
using MyFirstMafAgent.Api.Application.Agents;
using MyFirstMafAgent.Api.Mcp;
using MyFirstMafAgent.Api.OAuth;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Hosting;

/// <summary>MCP 服务端是否启用及挂载路径。</summary>
public sealed record McpServerRegistration(bool Enabled, string Path);

/// <summary>
/// MCP 模块：把本机知识库以 Streamable HTTP 暴露给外部智能体，并维护外部 MCP 客户端注册表。
/// 工具实现只做协议适配，检索/写入必须委托给知识应用服务。
/// </summary>
public static class McpModule
{
    public static McpServerRegistration AddMcpModule(
        this IServiceCollection services,
        IConfiguration configuration,
        HostProfileInfo profile)
    {
        services.AddSingleton<McpClientRegistry>();

        // 外部接入方：客户端密钥校验、限流与工具准入都依赖这三个服务。
        services.AddHttpContextAccessor();
        services.AddSingleton<AgentClientService>();
        services.AddSingleton<AgentRateLimiter>();
        // 鉴权失败闸门：按来源 IP 计，防无上限的密钥重试与日志刷屏。
        services.AddSingleton<AgentAuthThrottle>();

        // 协议层诊断：记录每个 /mcp 请求是 initialize(Legacy) 还是 server/discover(Modern)。
        services.AddSingleton<McpProtocolDiagnostics>();

        // OAuth 2.1：资源服务器 + 内置授权服务器（同源，降低 Cursor 的兼容性问题）。
        services.Configure<McpOAuthOptions>(configuration.GetSection(McpOAuthOptions.SectionName));
        services.AddSingleton<OAuthTokenService>();
        services.AddSingleton<CimdClientMetadataResolver>();
        services.AddSingleton<OAuthService>();

        var enabled = configuration.GetValue<bool?>($"{McpOptions.SectionName}:EnableServer") ?? true;
        var path = configuration.GetValue<string?>($"{McpOptions.SectionName}:ServerPath");
        if (string.IsNullOrWhiteSpace(path)) path = "/mcp";

        if (enabled)
        {
            var server = services
                .AddMcpServer(options => options.ServerInfo = new Implementation
                {
                    // 这是客户端（Cursor / Claude Desktop）工具列表里显示的名字，属于「用户可见的
                    // 产品标识」，跟安装包/exe 的命名保持一致；不要写成项目目录名。
                    Name = "zhijian-knowledge",
                    Version = "1.0.0"
                })
                .WithHttpTransport(options => options.Stateless = true)
                .WithTools<KnowledgeMcpTools>()
                .WithTools<AvatarMcpTools>()
                .WithTools<ChatHistoryMcpTools>()
                .WithTools<TodoMcpTools>();

            // 服务端上的"本机目录"是服务器的文件系统，不能交给远程 Agent。
            if (!profile.IsServer)
                server.WithTools<LocalFileMcpTools>();
        }

        return new McpServerRegistration(enabled, path);
    }
}
