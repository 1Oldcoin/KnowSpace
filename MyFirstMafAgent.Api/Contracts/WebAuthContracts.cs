namespace MyFirstMafAgent.Api.Contracts;

/// <summary>网页账号密码登录请求。</summary>
/// <param name="Username">管理员登录账号。</param>
/// <param name="Password">管理员登录密码。</param>
public sealed record WebLoginRequest(string? Username, string? Password);

/// <summary>首次初始化时校验访问密钥的请求。</summary>
/// <param name="Key">服务端长期访问密钥（对应 <c>Server:ApiToken</c> / <c>MAF_SERVER_TOKEN</c>）。</param>
public sealed record WebBootstrapKeyRequest(string? Key);

/// <summary>使用访问密钥初始化管理员账号的请求。</summary>
/// <param name="Key">服务端长期访问密钥。</param>
/// <param name="Nickname">管理员昵称。</param>
/// <param name="Username">管理员登录账号。</param>
/// <param name="Password">管理员登录密码。</param>
public sealed record WebBootstrapRegisterRequest(
    string? Key,
    string? Nickname,
    string? Username,
    string? Password);

/// <summary>访问密钥校验成功响应。</summary>
/// <param name="Valid">固定为 <c>true</c>。</param>
public sealed record WebBootstrapKeyResponse(bool Valid);

/// <summary>网页登录状态响应。</summary>
/// <param name="SecurityEnabled">本次进程是否启用了 <c>/api</c> 访问闸门。</param>
/// <param name="Authenticated">当前请求是否已通过（有效 <c>X-Api-Token</c> 或有效网页会话）。</param>
/// <param name="LoginAvailable">是否允许使用服务端长期密钥初始化管理员账号并开放网页登录。</param>
/// <param name="SessionActive">当前请求是否携带有效的网页会话 Cookie。</param>
/// <param name="AdminInitialized">管理员账号是否已经初始化。</param>
public sealed record WebAuthStatusResponse(
    bool SecurityEnabled,
    bool Authenticated,
    bool LoginAvailable,
    bool SessionActive,
    bool AdminInitialized,
    string? Nickname = null);

/// <summary>网页登录或初始化成功响应。</summary>
/// <param name="Authenticated">固定为 <c>true</c>。</param>
/// <param name="ExpiresAt">会话过期时间（UTC）。</param>
/// <param name="Nickname">管理员昵称，用于界面默认显示名。</param>
public sealed record WebLoginResponse(bool Authenticated, DateTimeOffset ExpiresAt, string? Nickname = null);
