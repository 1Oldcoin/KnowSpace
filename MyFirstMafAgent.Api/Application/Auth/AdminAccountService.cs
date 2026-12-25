using MyFirstMafAgent.Api.Domain.Auth;

namespace MyFirstMafAgent.Api.Application.Auth;

/// <summary>管理员账号用例：首次初始化、登录凭据校验与初始化状态查询。</summary>
public sealed class AdminAccountService(IAdminAccountRepository repository)
{
    /// <summary>读取当前管理员账号（可能尚未初始化）。</summary>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>管理员账号；未初始化时为 <c>null</c>。</returns>
    public Task<AdminAccount?> GetAsync(CancellationToken cancellationToken) =>
        repository.GetAsync(cancellationToken);

    /// <summary>管理员账号是否已经初始化。</summary>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>已存在管理员账号时为 <c>true</c>。</returns>
    public async Task<bool> IsInitializedAsync(CancellationToken cancellationToken) =>
        await repository.GetAsync(cancellationToken) is not null;

    /// <summary>校验注册信息并创建管理员账号（仅允许首次创建）。</summary>
    /// <param name="nickname">管理员昵称。</param>
    /// <param name="username">登录账号。</param>
    /// <param name="password">登录密码。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>已创建的管理员账号。</returns>
    /// <exception cref="AdminAccountValidationException">注册信息不合法。</exception>
    /// <exception cref="AdminAccountAlreadyInitializedException">管理员账号已初始化。</exception>
    public async Task<AdminAccount> RegisterAsync(
        string? nickname,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        var normalizedNickname = AdminAccountRules.NormalizeNickname(nickname);
        var normalizedUsername = AdminAccountRules.NormalizeUsername(username);
        var validatedPassword = AdminAccountRules.ValidatePassword(password);

        if (await repository.GetAsync(cancellationToken) is not null)
            throw new AdminAccountAlreadyInitializedException();

        var now = DateTimeOffset.UtcNow;
        var account = new AdminAccount(
            normalizedNickname,
            normalizedUsername,
            PasswordHasher.Hash(validatedPassword),
            now,
            now);

        // 依赖仓储的原子插入（唯一主键 + ON CONFLICT DO NOTHING）兜住并发首次注册。
        if (!await repository.TryCreateAsync(account, cancellationToken))
            throw new AdminAccountAlreadyInitializedException();

        return account;
    }

    /// <summary>校验账号密码。</summary>
    /// <param name="username">用户输入的账号（大小写不敏感）。</param>
    /// <param name="password">用户输入的密码。</param>
    /// <param name="cancellationToken">取消标记。</param>
    /// <returns>凭据正确时返回账号；否则返回 <c>null</c>。</returns>
    public async Task<AdminAccount?> AuthenticateAsync(
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) return null;

        var normalizedUsername = username.Trim().ToLowerInvariant();
        var account = await repository.GetAsync(cancellationToken);

        if (account is null)
        {
            // 即使账号尚未初始化也执行一次等价耗时的散列，避免通过响应时间探测初始化状态。
            _ = PasswordHasher.Hash(password);
            return null;
        }

        if (!string.Equals(account.Username, normalizedUsername, StringComparison.Ordinal))
        {
            _ = PasswordHasher.Hash(password);
            return null;
        }

        return PasswordHasher.Verify(password, account.PasswordHash) ? account : null;
    }
}
