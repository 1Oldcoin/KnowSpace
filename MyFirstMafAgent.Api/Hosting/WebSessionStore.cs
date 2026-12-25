using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace MyFirstMafAgent.Api.Hosting;

/// <summary>
/// 网页访问密钥登录签发的服务端会话存储（仅进程内存）。
///
/// <para>
/// 会话 ID 是 256 位随机值，只通过 HttpOnly Cookie 下发，不写入日志或前端存储。
/// 会话使用绝对过期时间，进程重启后全部失效，需要重新使用账号密码登录。
/// 与桌面一次性令牌的取舍一致：鉴权状态不需要跨重启持久化。
/// </para>
/// </summary>
public sealed class WebSessionStore(TimeProvider? timeProvider = null)
{
    /// <summary>浏览器携带网页会话的 Cookie 名。</summary>
    public const string CookieName = "maf_web_session";

    /// <summary>单个会话的有效期（绝对过期）。</summary>
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);

    /// <summary>内存里的会话数超过该值时顺带清理过期项，避免长期运行无限增长。</summary>
    private const int PruneThreshold = 1024;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);

    /// <summary>创建一个新的网页会话。</summary>
    /// <returns>包含会话 ID 与过期时间的记录。</returns>
    public CreatedWebSession Create()
    {
        if (_sessions.Count > PruneThreshold) Prune();

        var sessionId = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expiresAt = _time.GetUtcNow().Add(SessionLifetime);
        _sessions[sessionId] = new SessionEntry(expiresAt);
        return new CreatedWebSession(sessionId, expiresAt);
    }

    /// <summary>校验会话 ID 是否仍然有效；过期项会被顺带移除。</summary>
    /// <param name="sessionId">Cookie 里的会话 ID。</param>
    /// <param name="expiresAt">有效时返回会话过期时间。</param>
    /// <returns>会话存在且未过期时为 <c>true</c>。</returns>
    public bool TryValidate(string? sessionId, out DateTimeOffset expiresAt)
    {
        expiresAt = default;
        if (string.IsNullOrEmpty(sessionId)) return false;
        if (!_sessions.TryGetValue(sessionId, out var entry)) return false;

        if (entry.ExpiresAt <= _time.GetUtcNow())
        {
            _sessions.TryRemove(sessionId, out _);
            return false;
        }

        expiresAt = entry.ExpiresAt;
        return true;
    }

    /// <summary>撤销会话（登出时调用）。</summary>
    /// <param name="sessionId">要撤销的会话 ID；为 <c>null</c> 或空时无操作。</param>
    public void Revoke(string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId)) _sessions.TryRemove(sessionId, out _);
    }

    /// <summary>清理所有已过期会话。</summary>
    private void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var (sessionId, entry) in _sessions)
        {
            if (entry.ExpiresAt <= now) _sessions.TryRemove(sessionId, out _);
        }
    }

    /// <summary>会话在内存中的存储项：只保存过期时间，不保存任何用户数据。</summary>
    private sealed class SessionEntry(DateTimeOffset expiresAt)
    {
        /// <summary>绝对过期时间（UTC）。</summary>
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
    }
}

/// <summary>新建网页会话的结果。</summary>
/// <param name="SessionId">随机会话 ID，写入 HttpOnly Cookie。</param>
/// <param name="ExpiresAt">会话过期时间（UTC）。</param>
public sealed record CreatedWebSession(string SessionId, DateTimeOffset ExpiresAt);
