using MyFirstMafAgent.Api.Contracts;
using MyFirstMafAgent.Api.Hosting;

namespace MyFirstMafAgent.Api.Endpoints;

/// <summary>
/// 网页管理员认证端点。
///
/// <para>
/// 首次使用时先通过 <c>/api/auth/bootstrap/verify-key</c> 校验访问密钥，再用
/// <c>/api/auth/bootstrap/register</c> 注册昵称、账号和密码并建立会话；此后只通过
/// <c>/api/auth/login</c> 使用账号密码登录。访问密钥不再直接换取登录会话。
/// </para>
///
/// <para>
/// <c>status</c> / <c>login</c> / <c>logout</c> / <c>bootstrap/*</c> 在
/// <see cref="LocalApiTokenValidator"/> 中免令牌，是浏览器建立会话的唯一入口；
/// 其余 <c>/api/*</c> 仍需有效令牌或网页会话。失败与 MCP / OAuth 共用按来源 IP 的失败闸门。
/// </para>
/// </summary>
public static class AuthEndpoints
{
    /// <summary>注册网页登录与管理员初始化路由。</summary>
    /// <param name="endpoints">端点构建器。</param>
    public static void MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/auth").WithTags("认证");

        group.MapGet("/status", async (
            HttpContext context,
            DesktopSecurityOptions security,
            WebAuthService auth,
            CancellationToken cancellationToken) =>
        {
            var adminInitialized = security.WebLoginEnabled
                && await auth.IsAdminInitializedAsync(cancellationToken);
            var authenticated = auth.IsAuthenticated(context);
            // 仅在已通过认证时返回昵称，避免匿名访问泄露管理员信息。
            var nickname = adminInitialized && authenticated
                ? await auth.GetAdminNicknameAsync(cancellationToken)
                : null;
            return Results.Ok(new WebAuthStatusResponse(
                security.Enabled,
                authenticated,
                security.WebLoginEnabled,
                auth.HasValidSession(context),
                adminInitialized,
                nickname));
        });

        group.MapPost("/login", async (
            WebLoginRequest request,
            HttpContext context,
            WebAuthService auth,
            CancellationToken cancellationToken) =>
        {
            var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var result = await auth.LoginAsync(request.Username, request.Password, remote, cancellationToken);
            return ToHttpResult(context, result);
        });

        group.MapPost("/bootstrap/verify-key", async (
            WebBootstrapKeyRequest request,
            HttpContext context,
            WebAuthService auth,
            CancellationToken cancellationToken) =>
        {
            var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var result = await auth.VerifyBootstrapKeyAsync(request.Key, remote, cancellationToken);
            return result.Outcome == WebAuthOutcome.Success
                ? Results.Ok(new WebBootstrapKeyResponse(true))
                : ToHttpResult(context, result);
        });

        group.MapPost("/bootstrap/register", async (
            WebBootstrapRegisterRequest request,
            HttpContext context,
            WebAuthService auth,
            CancellationToken cancellationToken) =>
        {
            var remote = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var result = await auth.RegisterAdminAsync(
                request.Key,
                request.Nickname,
                request.Username,
                request.Password,
                remote,
                cancellationToken);
            return ToHttpResult(context, result);
        });

        group.MapPost("/logout", (
            HttpContext context,
            WebAuthService auth) =>
        {
            auth.Logout(context);
            WebAuthService.DeleteSessionCookie(context);
            return Results.NoContent();
        });
    }

    /// <summary>把认证结果映射为 HTTP 响应；成功时写入会话 Cookie。</summary>
    private static IResult ToHttpResult(HttpContext context, WebAuthResult result)
    {
        switch (result.Outcome)
        {
            case WebAuthOutcome.Success:
                WebAuthService.AppendSessionCookie(context, result.Session!);
                return Results.Ok(new WebLoginResponse(true, result.Session!.ExpiresAt, result.Nickname));

            case WebAuthOutcome.Disabled:
                return Results.BadRequest(new { error = "当前部署未配置访问密钥，无需登录。" });

            case WebAuthOutcome.LoginUnavailable:
                return Results.Json(
                    new
                    {
                        error = "当前生效的是桌面客户端的一次性令牌，不提供网页登录。" +
                                "请在服务端配置文件设置 Server:ApiToken（或环境变量 MAF_SERVER_TOKEN）后重启。"
                    },
                    statusCode: StatusCodes.Status403Forbidden);

            case WebAuthOutcome.Throttled:
                context.Response.Headers.RetryAfter = result.RetryAfterSeconds.ToString();
                return Results.Json(
                    new { error = $"尝试次数过多，请 {result.RetryAfterSeconds} 秒后重试。" },
                    statusCode: StatusCodes.Status429TooManyRequests);

            case WebAuthOutcome.AlreadyInitialized:
                return Results.Json(
                    new { error = result.ErrorMessage ?? "管理员账号已初始化，请使用账号密码登录。" },
                    statusCode: StatusCodes.Status409Conflict);

            case WebAuthOutcome.NotInitialized:
                return Results.Json(
                    new { error = result.ErrorMessage ?? "管理员账号尚未初始化，请先使用访问密钥初始化管理员账号。" },
                    statusCode: StatusCodes.Status409Conflict);

            case WebAuthOutcome.ValidationFailed:
                return Results.BadRequest(new { error = result.ErrorMessage ?? "注册信息不合法。" });

            case WebAuthOutcome.InvalidKey:
                return Results.Json(
                    new { error = result.ErrorMessage ?? "访问密钥不正确。" },
                    statusCode: StatusCodes.Status401Unauthorized);

            default:
                return Results.Json(
                    new { error = result.ErrorMessage ?? "账号或密码不正确。" },
                    statusCode: StatusCodes.Status401Unauthorized);
        }
    }
}
