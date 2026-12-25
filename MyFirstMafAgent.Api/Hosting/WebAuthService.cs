using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Application.Agents;
using MyFirstMafAgent.Api.Application.Auth;
using MyFirstMafAgent.Api.Domain.Auth;
using MyFirstMafAgent.Api.Options;

namespace MyFirstMafAgent.Api.Hosting;

/// <summary>网页认证操作的结果分类。</summary>
public enum WebAuthOutcome
{
    /// <summary>校验通过，已创建管理员账号或会话。</summary>
    Success,

    /// <summary>首次初始化时输入的访问密钥不正确。</summary>
    InvalidKey,

    /// <summary>账号或密码不正确。</summary>
    InvalidCredentials,

    /// <summary>注册信息不合法。</summary>
    ValidationFailed,

    /// <summary>管理员账号尚未初始化，需要先用访问密钥完成初始化。</summary>
    NotInitialized,

    /// <summary>管理员账号已初始化，不能重复注册。</summary>
    AlreadyInitialized,

    /// <summary>当前部署没有启用访问闸门，无需登录。</summary>
    Disabled,

    /// <summary>生效的是桌面一次性令牌，不提供网页登录。</summary>
    LoginUnavailable,

    /// <summary>来源 IP 的失败次数超限，暂时封禁。</summary>
    Throttled
}

/// <summary>网页认证操作结果。</summary>
/// <param name="Outcome">结果分类。</param>
/// <param name="Session">认证成功时创建的服务端会话。</param>
/// <param name="RetryAfterSeconds">被限流时建议的重试等待秒数。</param>
/// <param name="ErrorMessage">校验失败时给用户看的说明。</param>
/// <param name="Nickname">认证成功时的管理员昵称。</param>
public sealed record WebAuthResult(
    WebAuthOutcome Outcome,
    CreatedWebSession? Session = null,
    int RetryAfterSeconds = 0,
    string? ErrorMessage = null,
    string? Nickname = null);

/// <summary>
/// 网页管理员认证服务。
///
/// <para>
/// 首次打开网页时，用户先输入配置文件里的访问密钥（<c>Server:ApiToken</c> /
/// <c>MAF_SERVER_TOKEN</c>）验证身份，再注册管理员昵称、账号与密码；账号持久化在数据库，
/// 密码只保存 PBKDF2 散列。初始化完成后，网页登录只接受账号密码，访问密钥不再用于直接登录。
/// </para>
///
/// <para>
/// 桌面一次性令牌不会开放网页登录，桌面客户端仍由本地代理注入 <c>X-Api-Token</c>。
/// 反向代理注入 <c>X-Api-Token</c> 的部署也继续可用。
/// </para>
/// </summary>
public sealed class WebAuthService(
    DesktopSecurityOptions security,
    WebSessionStore sessions,
    AgentAuthThrottle throttle,
    IOptions<ServerSecurityOptions> serverOptions,
    AdminAccountService accounts,
    ILogger<WebAuthService> logger)
{
    /// <summary>当前请求是否已通过 <c>/api</c> 闸门（有效请求头或有效网页会话）。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    /// <returns>已通过或未启用安全闸门时为 <c>true</c>。</returns>
    public bool IsAuthenticated(HttpContext context)
    {
        if (!security.Enabled) return true;

        var header = context.Request.Headers[DesktopSecurityOptions.TokenHeaderName];
        if (LocalApiTokenValidator.HasValidHeaderToken(security, header)) return true;

        return HasValidSession(context);
    }

    /// <summary>当前请求是否携带有效的网页会话 Cookie。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    /// <returns>允许网页登录且会话有效时为 <c>true</c>。</returns>
    public bool HasValidSession(HttpContext context) =>
        security.WebLoginEnabled
        && sessions.TryValidate(context.Request.Cookies[WebSessionStore.CookieName], out _);

    /// <summary>管理员账号是否已经初始化。</summary>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>已创建管理员账号时为 <c>true</c>。</returns>
    public Task<bool> IsAdminInitializedAsync(CancellationToken cancellationToken) =>
        accounts.IsInitializedAsync(cancellationToken);

    /// <summary>读取当前管理员昵称。</summary>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>已初始化时返回管理员昵称；否则返回 <c>null</c>。</returns>
    public async Task<string?> GetAdminNicknameAsync(CancellationToken cancellationToken) =>
        (await accounts.GetAsync(cancellationToken))?.Nickname;

    /// <summary>校验首次初始化时输入的访问密钥，不创建会话或账号。</summary>
    /// <param name="key">用户输入的访问密钥。</param>
    /// <param name="remoteAddress">请求来源地址，用于失败限流。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>密钥校验结果；失败时按原因返回对应分类。</returns>
    public async Task<WebAuthResult> VerifyBootstrapKeyAsync(
        string? key,
        string remoteAddress,
        CancellationToken cancellationToken)
    {
        if (!security.Enabled) return new WebAuthResult(WebAuthOutcome.Disabled);
        if (!security.WebLoginEnabled) return new WebAuthResult(WebAuthOutcome.LoginUnavailable);

        var limits = serverOptions.Value;
        if (throttle.IsBlocked(remoteAddress, out var retryAfterSeconds))
            return new WebAuthResult(WebAuthOutcome.Throttled, RetryAfterSeconds: retryAfterSeconds);

        if (await accounts.IsInitializedAsync(cancellationToken))
            return new WebAuthResult(WebAuthOutcome.AlreadyInitialized, ErrorMessage: AlreadyInitializedMessage);

        if (!LocalApiTokenValidator.TokenMatches(security, key))
            return RejectKey(remoteAddress, limits);

        throttle.RecordSuccess(remoteAddress);
        return new WebAuthResult(WebAuthOutcome.Success);
    }

    /// <summary>使用访问密钥初始化管理员账号，并签发首个网页会话。</summary>
    /// <param name="key">用户输入的访问密钥。</param>
    /// <param name="nickname">管理员昵称。</param>
    /// <param name="username">登录账号。</param>
    /// <param name="password">登录密码。</param>
    /// <param name="remoteAddress">请求来源地址，用于失败限流。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>初始化结果；成功时附带新会话。</returns>
    public async Task<WebAuthResult> RegisterAdminAsync(
        string? key,
        string? nickname,
        string? username,
        string? password,
        string remoteAddress,
        CancellationToken cancellationToken)
    {
        if (!security.Enabled) return new WebAuthResult(WebAuthOutcome.Disabled);
        if (!security.WebLoginEnabled) return new WebAuthResult(WebAuthOutcome.LoginUnavailable);

        var limits = serverOptions.Value;
        if (throttle.IsBlocked(remoteAddress, out var retryAfterSeconds))
            return new WebAuthResult(WebAuthOutcome.Throttled, RetryAfterSeconds: retryAfterSeconds);

        if (await accounts.IsInitializedAsync(cancellationToken))
            return new WebAuthResult(WebAuthOutcome.AlreadyInitialized, ErrorMessage: AlreadyInitializedMessage);

        if (!LocalApiTokenValidator.TokenMatches(security, key))
            return RejectKey(remoteAddress, limits);

        throttle.RecordSuccess(remoteAddress);

        AdminAccount account;
        try
        {
            account = await accounts.RegisterAsync(nickname, username, password, cancellationToken);
        }
        catch (AdminAccountValidationException exception)
        {
            return new WebAuthResult(WebAuthOutcome.ValidationFailed, ErrorMessage: exception.Message);
        }
        catch (AdminAccountAlreadyInitializedException exception)
        {
            return new WebAuthResult(WebAuthOutcome.AlreadyInitialized, ErrorMessage: exception.Message);
        }

        var session = sessions.Create();
        logger.LogInformation("Admin account initialized and web session created for {RemoteAddress}", remoteAddress);
        return new WebAuthResult(WebAuthOutcome.Success, session, Nickname: account.Nickname);
    }

    /// <summary>使用管理员账号密码登录并签发网页会话。</summary>
    /// <param name="username">登录账号。</param>
    /// <param name="password">登录密码。</param>
    /// <param name="remoteAddress">请求来源地址，用于失败限流。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>登录结果；成功时附带新会话。</returns>
    public async Task<WebAuthResult> LoginAsync(
        string? username,
        string? password,
        string remoteAddress,
        CancellationToken cancellationToken)
    {
        if (!security.Enabled) return new WebAuthResult(WebAuthOutcome.Disabled);
        if (!security.WebLoginEnabled) return new WebAuthResult(WebAuthOutcome.LoginUnavailable);

        var limits = serverOptions.Value;
        if (throttle.IsBlocked(remoteAddress, out var retryAfterSeconds))
            return new WebAuthResult(WebAuthOutcome.Throttled, RetryAfterSeconds: retryAfterSeconds);

        if (!await accounts.IsInitializedAsync(cancellationToken))
            return new WebAuthResult(WebAuthOutcome.NotInitialized, ErrorMessage: NotInitializedMessage);

        var account = await accounts.AuthenticateAsync(username, password, cancellationToken);
        if (account is null)
        {
            var blocked = throttle.RecordFailure(
                remoteAddress,
                limits.FailedAuthLimitPerMinute,
                limits.FailedAuthBlockSeconds);

            // 只记录来源与是否触发封禁，不记录用户输入的账号或密码。
            logger.LogWarning(
                "Web login rejected for {RemoteAddress}; blocked={Blocked}",
                remoteAddress, blocked);

            return new WebAuthResult(WebAuthOutcome.InvalidCredentials, ErrorMessage: "账号或密码不正确。");
        }

        throttle.RecordSuccess(remoteAddress);
        var session = sessions.Create();
        logger.LogInformation("Web login succeeded for {RemoteAddress}", remoteAddress);
        return new WebAuthResult(WebAuthOutcome.Success, session, Nickname: account.Nickname);
    }

    /// <summary>撤销当前请求 Cookie 对应的会话（不存在时无操作）。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public void Logout(HttpContext context)
    {
        var sessionId = context.Request.Cookies[WebSessionStore.CookieName];
        if (!string.IsNullOrEmpty(sessionId)) sessions.Revoke(sessionId);
    }

    /// <summary>
    /// 把会话写入响应 Cookie（HttpOnly + SameSite=Lax，HTTPS 下加 Secure）。
    /// 用 Lax 而非 Strict：OAuth 同意页等顶层导航可能来自外部客户端，需要携带会话；
    /// 跨站 POST/PUT/DELETE 仍不会带上 Cookie。
    /// </summary>
    /// <param name="context">当前 HTTP 请求。</param>
    /// <param name="session">要下发的会话。</param>
    public static void AppendSessionCookie(HttpContext context, CreatedWebSession session)
    {
        context.Response.Cookies.Append(
            WebSessionStore.CookieName,
            session.SessionId,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
                Path = "/",
                Expires = session.ExpiresAt,
                IsEssential = true
            });
    }

    /// <summary>让浏览器删除网页会话 Cookie。</summary>
    /// <param name="context">当前 HTTP 请求。</param>
    public static void DeleteSessionCookie(HttpContext context)
    {
        context.Response.Cookies.Delete(
            WebSessionStore.CookieName,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
                Path = "/",
                IsEssential = true
            });
    }

    private const string AlreadyInitializedMessage = "管理员账号已初始化，请使用账号密码登录。";

    private const string NotInitializedMessage = "管理员账号尚未初始化，请先使用访问密钥初始化管理员账号。";

    /// <summary>记录访问密钥校验失败并返回对应结果（仅在首次初始化流程中使用）。</summary>
    private WebAuthResult RejectKey(string remoteAddress, ServerSecurityOptions limits)
    {
        var blocked = throttle.RecordFailure(
            remoteAddress,
            limits.FailedAuthLimitPerMinute,
            limits.FailedAuthBlockSeconds);

        // 只记录来源与是否触发封禁，不记录用户输入或真实密钥。
        logger.LogWarning(
            "Bootstrap access key rejected for {RemoteAddress}; blocked={Blocked}",
            remoteAddress, blocked);

        return new WebAuthResult(WebAuthOutcome.InvalidKey, ErrorMessage: "访问密钥不正确。");
    }
}
