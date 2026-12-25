namespace MyFirstMafAgent.Api.Domain.Auth;

/// <summary>管理员账号注册字段的规范化与校验规则。</summary>
public static class AdminAccountRules
{
    /// <summary>昵称最大长度。</summary>
    public const int MaxNicknameLength = 32;

    /// <summary>账号最小长度。</summary>
    public const int MinUsernameLength = 3;

    /// <summary>账号最大长度。</summary>
    public const int MaxUsernameLength = 32;

    /// <summary>密码最小长度。</summary>
    public const int MinPasswordLength = 8;

    /// <summary>密码最大长度。</summary>
    public const int MaxPasswordLength = 128;

    /// <summary>规范化并校验昵称。</summary>
    /// <param name="nickname">用户输入的昵称。</param>
    /// <returns>去除首尾空白后的昵称。</returns>
    /// <exception cref="AdminAccountValidationException">昵称为空、过长或包含控制字符。</exception>
    public static string NormalizeNickname(string? nickname)
    {
        var value = nickname?.Trim();
        if (string.IsNullOrEmpty(value))
            throw new AdminAccountValidationException("请输入昵称。");
        if (value.Length > MaxNicknameLength)
            throw new AdminAccountValidationException($"昵称不能超过 {MaxNicknameLength} 个字符。");
        foreach (var character in value)
        {
            if (char.IsControl(character))
                throw new AdminAccountValidationException("昵称不能包含控制字符。");
        }

        return value;
    }

    /// <summary>规范化并校验登录账号（统一转为小写，仅允许字母、数字和下划线）。</summary>
    /// <param name="username">用户输入的登录账号。</param>
    /// <returns>规范化后的登录账号。</returns>
    /// <exception cref="AdminAccountValidationException">账号为空、长度不符或包含非法字符。</exception>
    public static string NormalizeUsername(string? username)
    {
        var value = username?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value))
            throw new AdminAccountValidationException("请输入账号。");
        if (value.Length is < MinUsernameLength or > MaxUsernameLength)
            throw new AdminAccountValidationException($"账号长度需在 {MinUsernameLength} 到 {MaxUsernameLength} 个字符之间。");
        foreach (var character in value)
        {
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
                throw new AdminAccountValidationException("账号只能包含字母、数字和下划线。");
        }

        return value;
    }

    /// <summary>校验密码强度下限，不修改原始密码（空格也算密码的一部分）。</summary>
    /// <param name="password">用户输入的密码。</param>
    /// <returns>原样返回的密码。</returns>
    /// <exception cref="AdminAccountValidationException">密码为空、仅空白或长度不符。</exception>
    public static string ValidatePassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(password))
            throw new AdminAccountValidationException("请输入密码。");
        if (password.Length is < MinPasswordLength or > MaxPasswordLength)
            throw new AdminAccountValidationException($"密码长度需在 {MinPasswordLength} 到 {MaxPasswordLength} 个字符之间。");

        return password;
    }
}
