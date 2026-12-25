namespace MyFirstMafAgent.Api.Domain.Auth;

/// <summary>管理员账号（当前为单管理员模型）。</summary>
/// <param name="Nickname">界面展示昵称。</param>
/// <param name="Username">登录账号，已规范化为小写。</param>
/// <param name="PasswordHash">PBKDF2 口令散列，不保存明文密码。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最后更新时间（UTC）。</param>
public sealed record AdminAccount(
    string Nickname,
    string Username,
    string PasswordHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>管理员账号仓储端口。</summary>
public interface IAdminAccountRepository
{
    /// <summary>读取唯一的管理员账号。</summary>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>已初始化的管理员账号；尚未初始化时为 <c>null</c>。</returns>
    Task<AdminAccount?> GetAsync(CancellationToken cancellationToken);

    /// <summary>尝试创建管理员账号；账号已存在时不覆盖。</summary>
    /// <param name="account">待创建的管理员账号。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>创建成功时为 <c>true</c>；已存在时返回 <c>false</c>。</returns>
    Task<bool> TryCreateAsync(AdminAccount account, CancellationToken cancellationToken);
}

/// <summary>管理员账号注册信息不合法。</summary>
/// <param name="message">面向用户的校验错误说明。</param>
public sealed class AdminAccountValidationException(string message) : Exception(message);

/// <summary>管理员账号已经初始化，不能重复创建。</summary>
public sealed class AdminAccountAlreadyInitializedException()
    : Exception("管理员账号已初始化，请使用账号密码登录。");
