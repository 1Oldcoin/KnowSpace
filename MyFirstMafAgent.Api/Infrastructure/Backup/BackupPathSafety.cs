namespace MyFirstMafAgent.Api.Infrastructure.Backup;

/// <summary>
/// 备份包解压前的路径安全检查。
///
/// <para>
/// zip 里的 entry 名是攻击面：<c>../../</c>、绝对路径、Windows 盘符前缀都能让解压写到目标目录之外。
/// 这里统一成「相对路径或拒绝」，让恢复流程与启动期还原共用同一套判断。
/// </para>
/// </summary>
internal static class BackupPathSafety
{
    /// <summary>
    /// 把 zip entry 名规范化成相对路径。含 <c>..</c>、<c>.</c> 段、绝对路径或盘符前缀时返回 null。
    /// </summary>
    /// <param name="entryName">zip entry 的 FullName。</param>
    /// <returns>用当前平台分隔符拼接的相对路径；不安全时返回 null。</returns>
    internal static string? NormalizeEntryPath(string entryName)
    {
        var normalized = entryName.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':', StringComparison.Ordinal)) return null;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return null;
        if (segments.Any(segment => segment is "." or "..")) return null;

        return string.Join(Path.DirectorySeparatorChar, segments);
    }

    /// <summary>
    /// <paramref name="target"/> 是否位于 <paramref name="root"/> 之内（含根本身）。
    /// 两边都会先规范化，因此 <c>..</c> 逃逸会被识破。
    /// </summary>
    /// <param name="target">待检查的绝对或相对路径。</param>
    /// <param name="root">允许的根目录。</param>
    /// <returns>在根目录之内返回 true。</returns>
    internal static bool IsUnder(string target, string root)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normalizedTarget = Path.GetFullPath(target);
        return normalizedTarget.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}
