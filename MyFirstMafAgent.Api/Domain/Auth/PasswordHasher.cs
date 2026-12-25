using System.Security.Cryptography;

namespace MyFirstMafAgent.Api.Domain.Auth;

/// <summary>管理员密码散列：PBKDF2-HMAC-SHA256 + 随机盐。</summary>
public static class PasswordHasher
{
    /// <summary>散列算法标识。</summary>
    public const string Algorithm = "pbkdf2-sha256";

    /// <summary>PBKDF2 迭代次数（OWASP 推荐的 SHA-256 下限量级）。</summary>
    public const int Iterations = 210_000;

    private const int SaltSize = 16;

    private const int HashSize = 32;

    /// <summary>为密码生成带随机盐的散列字符串。</summary>
    /// <param name="password">明文密码。</param>
    /// <returns>格式为 <c>pbkdf2-sha256$迭代次数$盐$散列</c> 的字符串。</returns>
    public static string Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        return $"{Algorithm}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>校验明文密码与已保存的散列是否一致（固定时间比较）。</summary>
    /// <param name="password">用户输入的明文密码。</param>
    /// <param name="encoded">已保存的散列字符串。</param>
    /// <returns>匹配时为 <c>true</c>；格式非法或不匹配时为 <c>false</c>。</returns>
    public static bool Verify(string? password, string? encoded)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(encoded)) return false;

        var parts = encoded.Split('$');
        if (parts.Length != 4 || !string.Equals(parts[0], Algorithm, StringComparison.Ordinal)) return false;
        if (!int.TryParse(parts[1], out var iterations) || iterations is < 10_000 or > 1_000_000) return false;

        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length == 0 || expected.Length == 0) return false;

        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
