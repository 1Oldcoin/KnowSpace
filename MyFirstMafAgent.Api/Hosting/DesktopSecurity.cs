using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Hosting;

/// <summary>
/// 本机/服务端 API 安全设置。
///
/// <para>
/// 监听 127.0.0.1 不等同于鉴权：同一台机器上的其它进程同样可以访问回环端口。
/// 因此桌面模式必须携带一次性随机令牌。令牌由宿主进程生成并通过环境变量传入，
/// <b>不</b>写入 URL、日志、前端持久化存储，也不出现在 ready 文件中。
/// </para>
///
/// <para>
/// 服务端部署（云主机/容器/内网）没有宿主来生成令牌，改用长期令牌
/// <c>Server:ApiToken</c> / 环境变量 <c>MAF_SERVER_TOKEN</c>，走同一个中间件、同一个请求头。
/// 反向代理也可以在自己的认证通过后注入 <c>X-Api-Token</c>，浏览器端就不需要改代码。
/// 服务端长期密钥用于网页首次初始化管理员账号（<c>/api/auth/bootstrap/*</c>），
/// 初始化后浏览器改用账号密码登录换取 HttpOnly 会话 Cookie；桌面一次性令牌不开放网页登录。
/// </para>
///
/// <para>
/// 两者都没配置时（纯本机控制台调试），本层整体禁用，行为与之前完全一致。
/// </para>
/// </summary>
/// <param name="Enabled">是否启用了 <c>/api</c> 访问闸门。</param>
/// <param name="Token">生效的 API 访问令牌；未启用时为 <c>null</c>。</param>
/// <param name="StrictContentSecurityPolicy">是否为 HTML 响应附加严格 CSP。</param>
/// <param name="AllowAnonymousHealth">是否放行未鉴权的 <c>/api/health</c>。</param>
/// <param name="WebLoginEnabled">是否允许网页初始化管理员账号并用账号密码登录。</param>
public sealed record DesktopSecurityOptions(
    bool Enabled,
    string? Token,
    bool StrictContentSecurityPolicy,
    bool AllowAnonymousHealth = false,
    bool WebLoginEnabled = false)
{
    public const string TokenEnvironmentVariable = "DESKTOP_API_TOKEN";
    public const string StrictCspEnvironmentVariable = "DESKTOP_STRICT_CSP";
    public const string TokenHeaderName = "X-Api-Token";

    /// <summary>健康检查路径：负载均衡与容器探活拿不到令牌，需要单独放行。</summary>
    public const string HealthPath = "/api/health";

    /// <summary>受限内容安全策略：用于桌面窗口，禁止内联脚本与外部资源。</summary>
    public const string StrictContentSecurityPolicyValue =
        "default-src 'self'; " +
        "script-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; " +
        "media-src 'self' blob:; " +
        "font-src 'self' data:; " +
        "connect-src 'self'; " +
        "object-src 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'; " +
        "frame-ancestors 'none'";

    /// <summary>按约定优先级解析生效令牌与安全选项。</summary>
    /// <param name="configuration">应用配置。</param>
    /// <returns>解析后的不可变安全选项快照。</returns>
    public static DesktopSecurityOptions FromConfiguration(IConfiguration configuration)
    {
        // 优先级：桌面宿主注入的环境变量 > 服务端长期令牌环境变量 > 配置文件。
        // 桌面令牌是每次启动重新生成的，一旦存在就应该压过任何写在文件里的静态值。
        var configured = configuration["Desktop:ApiToken"];
        var token = string.IsNullOrWhiteSpace(configured)
            ? Environment.GetEnvironmentVariable(TokenEnvironmentVariable)
            : configured;

        // 网页登录只认「配置文件 / 服务端环境变量」这一路长期密钥：
        // 桌面一次性令牌只在壳的本地代理里注入，不能作为浏览器登录入口。
        var webLoginEnabled = false;

        if (string.IsNullOrWhiteSpace(token))
        {
            token = Environment.GetEnvironmentVariable(ServerSecurityOptions.TokenEnvironmentVariable);
            webLoginEnabled = !string.IsNullOrWhiteSpace(token);
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            token = configuration[$"{ServerSecurityOptions.SectionName}:ApiToken"];
            webLoginEnabled = !string.IsNullOrWhiteSpace(token);
        }

        token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        webLoginEnabled = webLoginEnabled && token is not null;

        var strictCsp = configuration.GetValue<bool?>("Desktop:StrictContentSecurityPolicy")
            ?? ParseBoolean(Environment.GetEnvironmentVariable(StrictCspEnvironmentVariable));

        var allowAnonymousHealth = configuration.GetValue<bool?>($"{ServerSecurityOptions.SectionName}:AllowAnonymousHealth") ?? false;

        return new DesktopSecurityOptions(!string.IsNullOrEmpty(token), token, strictCsp, allowAnonymousHealth, webLoginEnabled);
    }

    private static bool ParseBoolean(string? value) =>
        value is not null
        && (value.Equals("1", StringComparison.Ordinal)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// API 令牌校验。只有 REST 数据面（<c>/api</c>）需要令牌；
/// 静态资源与 SPA 文档本身不需要，避免窗口加载首页时依赖自定义请求头。
///
/// <para>
/// <c>/mcp</c> <b>不在</b>此列：它是给外部智能体用的长期接口，
/// 而桌面令牌按设计不下发、不落盘，外部客户端根本拿不到。
/// MCP 的鉴权改由客户端密钥完成，见 <see cref="AgentClientGate"/>。
/// </para>
/// </summary>
public static class LocalApiTokenValidator
{
    private static readonly string[] ProtectedPrefixes = ["/api"];

    // 网页登录自身必须免令牌，否则浏览器永远无法建立会话。
    // 只列精确路径，避免将来新增 /api/auth/* 管理端点时被无意放行。
    private static readonly string[] AnonymousAuthPaths =
    [
        "/api/auth/status",
        "/api/auth/login",
        "/api/auth/logout",
        "/api/auth/bootstrap/verify-key",
        "/api/auth/bootstrap/register"
    ];

    /// <summary>
    /// 该请求路径是否属于必须鉴权的数据面。
    /// <paramref name="allowAnonymousHealth"/> 为 true 时放行 <c>/api/health</c>（负载均衡探活）；
    /// 网页登录与首次初始化的精确路径始终放行。
    /// </summary>
    /// <param name="path">请求路径。</param>
    /// <param name="allowAnonymousHealth">是否放行匿名健康检查。</param>
    /// <returns>需要令牌或网页会话才能访问时为 <c>true</c>。</returns>
    public static bool RequiresToken(PathString path, bool allowAnonymousHealth = false)
    {
        foreach (var prefix in ProtectedPrefixes)
        {
            if (!path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            if (allowAnonymousHealth && IsHealthPath(path)) return false;
            if (IsWebAuthPath(path)) return false;
            return true;
        }

        return false;
    }

    private static bool IsHealthPath(PathString path) =>
        path.Equals(new PathString(DesktopSecurityOptions.HealthPath), StringComparison.OrdinalIgnoreCase)
        || path.Equals(new PathString(DesktopSecurityOptions.HealthPath + "/"), StringComparison.OrdinalIgnoreCase);

    private static bool IsWebAuthPath(PathString path)
    {
        foreach (var anonymous in AnonymousAuthPaths)
        {
            if (path.Equals(new PathString(anonymous), StringComparison.OrdinalIgnoreCase)
                || path.Equals(new PathString(anonymous + "/"), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>令牌是否匹配。使用固定时间比较，避免计时侧信道。</summary>
    /// <param name="options">安全选项。</param>
    /// <param name="path">请求路径。</param>
    /// <param name="headerValue">请求头 <c>X-Api-Token</c> 的值。</param>
    /// <returns>该请求是否可以通过令牌闸门。</returns>
    public static bool IsAuthorized(DesktopSecurityOptions options, PathString path, StringValues headerValue)
    {
        if (!options.Enabled) return true;
        if (!RequiresToken(path, options.AllowAnonymousHealth)) return true;
        return HasValidHeaderToken(options, headerValue);
    }

    /// <summary>校验请求头里的 API 令牌（不做路径判断，供网页登录状态查询复用）。</summary>
    /// <param name="options">安全选项。</param>
    /// <param name="headerValue">请求头 <c>X-Api-Token</c> 的值。</param>
    /// <returns>令牌有效时为 <c>true</c>。</returns>
    public static bool HasValidHeaderToken(DesktopSecurityOptions options, StringValues headerValue)
    {
        if (!options.Enabled || options.Token is null) return false;
        if (StringValues.IsNullOrEmpty(headerValue)) return false;

        var provided = headerValue.ToString();
        if (string.IsNullOrEmpty(provided)) return false;

        return FixedTimeEquals(provided, options.Token);
    }

    /// <summary>校验首次初始化管理员账号时输入的访问密钥是否与有效令牌一致（固定时间比较）。</summary>
    /// <param name="options">安全选项。</param>
    /// <param name="candidate">用户在网页输入的密钥，空白会被忽略。</param>
    /// <returns>密钥一致时为 <c>true</c>。</returns>
    public static bool TokenMatches(DesktopSecurityOptions options, string? candidate)
    {
        if (!options.Enabled || options.Token is null || string.IsNullOrEmpty(candidate)) return false;
        return FixedTimeEquals(candidate.Trim(), options.Token);
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}

/// <summary>桌面安全中间件：本机令牌校验 + 严格 CSP。</summary>
public static class DesktopSecurityMiddleware
{
    public static void UseDesktopSecurity(this WebApplication app, DesktopSecurityOptions options)
    {
        if (!options.Enabled && !options.StrictContentSecurityPolicy) return;

        if (options.StrictContentSecurityPolicy)
        {
            app.Use(async (context, next) =>
            {
                context.Response.OnStarting(() =>
                {
                    var contentType = context.Response.ContentType;
                    if (contentType is not null
                        && contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.Headers["Content-Security-Policy"] =
                            DesktopSecurityOptions.StrictContentSecurityPolicyValue;
                        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                        context.Response.Headers["Referrer-Policy"] = "no-referrer";
                    }

                    return Task.CompletedTask;
                });

                await next();
            });
        }

        if (!options.Enabled) return;

        var logger = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("MyFirstMafAgent.Api.DesktopSecurity");

        app.Use(async (context, next) =>
        {
            if (!LocalApiTokenValidator.RequiresToken(context.Request.Path, options.AllowAnonymousHealth))
            {
                await next();
                return;
            }

            var header = context.Request.Headers[DesktopSecurityOptions.TokenHeaderName];
            if (LocalApiTokenValidator.IsAuthorized(options, context.Request.Path, header))
            {
                await next();
                return;
            }

            // 服务端部署允许用配置密钥换取的网页会话；桌面一次性令牌不会签发这种会话。
            if (options.WebLoginEnabled
                && context.RequestServices.GetService<WebSessionStore>() is { } sessions
                && sessions.TryValidate(context.Request.Cookies[WebSessionStore.CookieName], out _))
            {
                await next();
                return;
            }

            // 不记录令牌或会话内容，只记录被拒绝的方法与路径。
            logger.LogWarning("Rejected API request without a valid API token or web session: {Method} {Path}",
                context.Request.Method, context.Request.Path);

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await Results.Problem(
                title: "A valid local API token is required.",
                statusCode: StatusCodes.Status401Unauthorized,
                extensions: new Dictionary<string, object?> { ["traceId"] = context.TraceIdentifier })
                .ExecuteAsync(context);
        });
    }
}
