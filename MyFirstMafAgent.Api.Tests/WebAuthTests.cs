using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using MyFirstMafAgent.Api.Application.Agents;
using MyFirstMafAgent.Api.Application.Auth;
using MyFirstMafAgent.Api.Domain.Auth;
using MyFirstMafAgent.Api.Hosting;
using MyFirstMafAgent.Api.Options;
using Xunit;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 网页管理员认证的契约测试：免令牌路径、首次初始化、账号密码登录、会话生命周期、失败限流与 Cookie 属性。
/// </summary>
public sealed class WebAuthTests
{
    private const string ServerKey = "server-access-key-0123456789abcdef";
    private const string DesktopKey = "desktop-one-time-token";
    private const string AdminNickname = "管理员";
    private const string AdminUsername = "admin_01";
    private const string AdminPassword = "Passw0rd!";

    private static DesktopSecurityOptions ServerOptions() =>
        new(true, ServerKey, StrictContentSecurityPolicy: false, WebLoginEnabled: true);

    private static DesktopSecurityOptions DesktopOptions() =>
        new(true, DesktopKey, StrictContentSecurityPolicy: false, WebLoginEnabled: false);

    private static DesktopSecurityOptions Disabled() =>
        new(false, null, StrictContentSecurityPolicy: false);

    private static WebAuthService CreateService(
        DesktopSecurityOptions security,
        out WebSessionStore store,
        out AgentAuthThrottle throttle,
        out InMemoryAdminAccountRepository repository,
        TimeProvider? timeProvider = null,
        ServerSecurityOptions? serverOptions = null)
    {
        var clock = timeProvider ?? new FakeTimeProvider();
        store = new WebSessionStore(clock);
        throttle = new AgentAuthThrottle(clock);
        repository = new InMemoryAdminAccountRepository();
        return new WebAuthService(
            security,
            store,
            throttle,
            Microsoft.Extensions.Options.Options.Create(serverOptions ?? new ServerSecurityOptions
            {
                FailedAuthLimitPerMinute = 3,
                FailedAuthBlockSeconds = 300
            }),
            new AdminAccountService(repository),
            NullLogger<WebAuthService>.Instance);
    }

    /// <summary>用访问密钥完成一次管理员初始化，供后续登录测试准备账号。</summary>
    private static async Task SeedAdminAsync(WebAuthService service)
    {
        var result = await service.RegisterAdminAsync(
            ServerKey,
            AdminNickname,
            AdminUsername,
            AdminPassword,
            "198.51.100.1",
            CancellationToken.None);
        Assert.Equal(WebAuthOutcome.Success, result.Outcome);
    }

    [Theory]
    [InlineData("/api/auth/status")]
    [InlineData("/api/auth/login")]
    [InlineData("/api/auth/logout")]
    [InlineData("/api/auth/bootstrap/verify-key")]
    [InlineData("/api/auth/bootstrap/register")]
    [InlineData("/API/AUTH/STATUS/")]
    [InlineData("/api/auth/bootstrap/verify-key/")]
    public void Web_auth_paths_are_anonymous(string path)
    {
        Assert.False(LocalApiTokenValidator.RequiresToken(new PathString(path)));
    }

    [Theory]
    [InlineData("/api/auth")]
    [InlineData("/api/auth/sessions")]
    [InlineData("/api/auth/statusx")]
    [InlineData("/api/auth/bootstrap")]
    [InlineData("/api/auth/bootstrap/other")]
    [InlineData("/api/agent-clients")]
    public void Other_api_paths_still_require_a_token(string path)
    {
        Assert.True(LocalApiTokenValidator.RequiresToken(new PathString(path)));
    }

    [Fact]
    public void Options_enable_web_login_only_for_server_configured_keys()
    {
        using var _ = ClearTokenEnvironment();

        var serverConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Server:ApiToken"] = ServerKey
            })
            .Build();
        var serverOptions = DesktopSecurityOptions.FromConfiguration(serverConfiguration);
        Assert.True(serverOptions.Enabled);
        Assert.Equal(ServerKey, serverOptions.Token);
        Assert.True(serverOptions.WebLoginEnabled);

        // 桌面一次性令牌优先级更高，即使配置文件里也有服务端密钥也不开放网页登录。
        var desktopConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Desktop:ApiToken"] = DesktopKey,
                ["Server:ApiToken"] = ServerKey
            })
            .Build();
        var desktopOptions = DesktopSecurityOptions.FromConfiguration(desktopConfiguration);
        Assert.Equal(DesktopKey, desktopOptions.Token);
        Assert.False(desktopOptions.WebLoginEnabled);

        var emptyOptions = DesktopSecurityOptions.FromConfiguration(
            new ConfigurationBuilder().Build());
        Assert.False(emptyOptions.Enabled);
        Assert.False(emptyOptions.WebLoginEnabled);
    }

    [Fact]
    public async Task Bootstrap_verifies_key_then_creates_admin_account_and_session()
    {
        var security = ServerOptions();
        var service = CreateService(security, out var store, out _, out var repository);

        Assert.False(await service.IsAdminInitializedAsync(CancellationToken.None));

        var wrongKey = await service.VerifyBootstrapKeyAsync("wrong-key", "203.0.113.5", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.InvalidKey, wrongKey.Outcome);

        var verified = await service.VerifyBootstrapKeyAsync("  " + ServerKey + "  ", "203.0.113.5", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.Success, verified.Outcome);
        Assert.Null(verified.Session);
        Assert.False(await service.IsAdminInitializedAsync(CancellationToken.None));

        var result = await service.RegisterAdminAsync(
            ServerKey,
            "  " + AdminNickname + "  ",
            "Admin_01",
            AdminPassword,
            "203.0.113.5",
            CancellationToken.None);

        Assert.Equal(WebAuthOutcome.Success, result.Outcome);
        Assert.Equal(AdminNickname, result.Nickname);
        var session = Assert.IsType<CreatedWebSession>(result.Session);
        Assert.True(store.TryValidate(session.SessionId, out var expiresAt));
        Assert.Equal(result.Session.ExpiresAt, expiresAt);
        Assert.True(await service.IsAdminInitializedAsync(CancellationToken.None));

        var account = Assert.IsType<AdminAccount>(repository.Account);
        Assert.Equal(AdminNickname, account.Nickname);
        Assert.Equal(AdminUsername, account.Username);
        Assert.NotEqual(AdminPassword, account.PasswordHash);
        Assert.True(PasswordHasher.Verify(AdminPassword, account.PasswordHash));

        // 初始化完成后不能再用密钥重复注册或校验初始化密钥。
        var secondRegister = await service.RegisterAdminAsync(
            ServerKey, "其他人", "other_admin", "An0therPass!", "203.0.113.6", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.AlreadyInitialized, secondRegister.Outcome);
        Assert.Same(account, repository.Account);

        var verifyAgain = await service.VerifyBootstrapKeyAsync(ServerKey, "203.0.113.7", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.AlreadyInitialized, verifyAgain.Outcome);

        // 访问密钥不再能作为登录密码直接进入。
        var keyAsPassword = await service.LoginAsync(AdminUsername, ServerKey, "203.0.113.8", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.InvalidCredentials, keyAsPassword.Outcome);
    }

    [Fact]
    public async Task Bootstrap_sets_hardened_session_cookie()
    {
        var security = ServerOptions();
        var service = CreateService(security, out _, out _, out _);
        var result = await service.RegisterAdminAsync(
            ServerKey, AdminNickname, AdminUsername, AdminPassword, "203.0.113.5", CancellationToken.None);

        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        WebAuthService.AppendSessionCookie(context, result.Session!);
        var cookie = context.Response.Headers.SetCookie.ToString();
        Assert.Contains(WebSessionStore.CookieName + "=", cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_uses_account_and_password()
    {
        var security = ServerOptions();
        var service = CreateService(security, out var store, out _, out _);
        await SeedAdminAsync(service);

        // 账号大小写不敏感。
        var success = await service.LoginAsync("ADMIN_01 ", AdminPassword, "203.0.113.2", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.Success, success.Outcome);
        Assert.Equal(AdminNickname, success.Nickname);
        var session = Assert.IsType<CreatedWebSession>(success.Session);
        Assert.True(store.TryValidate(session.SessionId, out _));

        var wrongPassword = await service.LoginAsync(AdminUsername, "wrong-password", "203.0.113.3", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.InvalidCredentials, wrongPassword.Outcome);
        Assert.Null(wrongPassword.Session);

        var unknownAccount = await service.LoginAsync("nobody", AdminPassword, "203.0.113.4", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.InvalidCredentials, unknownAccount.Outcome);
    }

    [Fact]
    public async Task Login_rejects_wrong_credentials_and_throttles_after_the_limit()
    {
        var security = ServerOptions();
        var service = CreateService(security, out _, out _, out _, serverOptions: new ServerSecurityOptions
        {
            FailedAuthLimitPerMinute = 2,
            FailedAuthBlockSeconds = 300
        });
        await SeedAdminAsync(service);

        Assert.Equal(
            WebAuthOutcome.InvalidCredentials,
            (await service.LoginAsync(AdminUsername, "wrong-1", "203.0.113.9", CancellationToken.None)).Outcome);
        Assert.Equal(
            WebAuthOutcome.InvalidCredentials,
            (await service.LoginAsync(AdminUsername, "wrong-2", "203.0.113.9", CancellationToken.None)).Outcome);

        // 达到上限后，即使下一次输入正确密码也会被失败闸门挡住。
        var throttled = await service.LoginAsync(AdminUsername, AdminPassword, "203.0.113.9", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.Throttled, throttled.Outcome);
        Assert.InRange(throttled.RetryAfterSeconds, 1, 300);

        // 其它来源不受牵连。
        Assert.Equal(
            WebAuthOutcome.Success,
            (await service.LoginAsync(AdminUsername, AdminPassword, "203.0.113.10", CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Bootstrap_wrong_key_is_throttled_and_does_not_create_account()
    {
        var security = ServerOptions();
        var service = CreateService(security, out _, out _, out var repository, serverOptions: new ServerSecurityOptions
        {
            FailedAuthLimitPerMinute = 2,
            FailedAuthBlockSeconds = 300
        });

        Assert.Equal(
            WebAuthOutcome.InvalidKey,
            (await service.VerifyBootstrapKeyAsync("wrong-key", "203.0.113.11", CancellationToken.None)).Outcome);
        Assert.Equal(
            WebAuthOutcome.InvalidKey,
            (await service.RegisterAdminAsync("wrong-key", AdminNickname, AdminUsername, AdminPassword, "203.0.113.11", CancellationToken.None)).Outcome);

        var throttled = await service.RegisterAdminAsync(
            ServerKey, AdminNickname, AdminUsername, AdminPassword, "203.0.113.11", CancellationToken.None);
        Assert.Equal(WebAuthOutcome.Throttled, throttled.Outcome);
        Assert.Null(repository.Account);
        Assert.False(await service.IsAdminInitializedAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Registration_validates_nickname_username_and_password()
    {
        var security = ServerOptions();
        var service = CreateService(security, out _, out _, out var repository);

        var invalidInputs = new (string? Nickname, string? Username, string? Password)[]
        {
            ("", AdminUsername, AdminPassword),
            ("管理员", "ab", AdminPassword),
            ("管理员", "bad name", AdminPassword),
            ("管理员", "管理员", AdminPassword),
            ("管理员", AdminUsername, "short"),
            ("管理员", AdminUsername, "        ")
        };

        foreach (var (nickname, username, password) in invalidInputs)
        {
            var result = await service.RegisterAdminAsync(
                ServerKey, nickname, username, password, "203.0.113.12", CancellationToken.None);
            Assert.Equal(WebAuthOutcome.ValidationFailed, result.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        }

        Assert.Null(repository.Account);
        Assert.False(await service.IsAdminInitializedAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Login_reports_disabled_desktop_and_uninitialized_modes()
    {
        var disabledService = CreateService(Disabled(), out _, out _, out _);
        Assert.Equal(WebAuthOutcome.Disabled,
            (await disabledService.LoginAsync(AdminUsername, AdminPassword, "203.0.113.1", CancellationToken.None)).Outcome);
        Assert.Equal(WebAuthOutcome.Disabled,
            (await disabledService.VerifyBootstrapKeyAsync(ServerKey, "203.0.113.1", CancellationToken.None)).Outcome);
        Assert.Equal(WebAuthOutcome.Disabled,
            (await disabledService.RegisterAdminAsync(ServerKey, AdminNickname, AdminUsername, AdminPassword, "203.0.113.1", CancellationToken.None)).Outcome);

        var desktopService = CreateService(DesktopOptions(), out _, out _, out _);
        Assert.Equal(WebAuthOutcome.LoginUnavailable,
            (await desktopService.LoginAsync(AdminUsername, AdminPassword, "203.0.113.1", CancellationToken.None)).Outcome);
        Assert.Equal(WebAuthOutcome.LoginUnavailable,
            (await desktopService.VerifyBootstrapKeyAsync(DesktopKey, "203.0.113.1", CancellationToken.None)).Outcome);
        Assert.Equal(WebAuthOutcome.LoginUnavailable,
            (await desktopService.RegisterAdminAsync(DesktopKey, AdminNickname, AdminUsername, AdminPassword, "203.0.113.1", CancellationToken.None)).Outcome);

        var serverService = CreateService(ServerOptions(), out _, out _, out _);
        Assert.Equal(WebAuthOutcome.NotInitialized,
            (await serverService.LoginAsync(AdminUsername, AdminPassword, "203.0.113.1", CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Session_expires_after_the_fixed_lifetime()
    {
        var clock = new FakeTimeProvider();
        var service = CreateService(ServerOptions(), out var store, out _, out _, clock);
        await SeedAdminAsync(service);
        var result = await service.LoginAsync(AdminUsername, AdminPassword, "203.0.113.2", CancellationToken.None);
        var session = Assert.IsType<CreatedWebSession>(result.Session);

        clock.Advance(WebSessionStore.SessionLifetime - TimeSpan.FromSeconds(1));
        Assert.True(store.TryValidate(session.SessionId, out _));

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(store.TryValidate(session.SessionId, out _));
    }

    [Fact]
    public async Task Logout_revokes_the_session_and_deletes_the_cookie()
    {
        var security = ServerOptions();
        var service = CreateService(security, out var store, out _, out _);
        await SeedAdminAsync(service);
        var session = (await service.LoginAsync(AdminUsername, AdminPassword, "203.0.113.3", CancellationToken.None)).Session!;

        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{WebSessionStore.CookieName}={session.SessionId}";

        Assert.True(service.HasValidSession(context));
        service.Logout(context);
        Assert.False(store.TryValidate(session.SessionId, out _));

        WebAuthService.DeleteSessionCookie(context);
        var cookie = context.Response.Headers.SetCookie.ToString();
        Assert.Contains(WebSessionStore.CookieName + "=;", cookie, StringComparison.Ordinal);
    }

    [Fact]
    public void Valid_header_token_authenticates_without_a_session()
    {
        var security = ServerOptions();
        var service = CreateService(security, out _, out _, out _);

        var context = new DefaultHttpContext();
        Assert.False(service.IsAuthenticated(context));
        Assert.False(service.HasValidSession(context));

        context.Request.Headers[DesktopSecurityOptions.TokenHeaderName] = ServerKey;
        Assert.True(service.IsAuthenticated(context));
        Assert.False(service.HasValidSession(context));
    }

    [Fact]
    public void Desktop_token_mode_does_not_accept_web_sessions()
    {
        // 构造一个“存在会话”的存储，验证桌面令牌模式不会误认 Cookie 会话。
        var store = new WebSessionStore();
        var session = store.Create();
        var service = new WebAuthService(
            DesktopOptions(),
            store,
            new AgentAuthThrottle(),
            Microsoft.Extensions.Options.Options.Create(new ServerSecurityOptions()),
            new AdminAccountService(new InMemoryAdminAccountRepository()),
            NullLogger<WebAuthService>.Instance);

        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{WebSessionStore.CookieName}={session.SessionId}";

        Assert.False(service.IsAuthenticated(context));
        Assert.False(service.HasValidSession(context));
    }

    [Fact]
    public async Task Consent_access_guard_accepts_a_valid_web_session()
    {
        var security = ServerOptions();
        var service = CreateService(security, out var store, out _, out _);
        await SeedAdminAsync(service);
        var session = (await service.LoginAsync(AdminUsername, AdminPassword, "203.0.113.4", CancellationToken.None)).Session!;

        var services = new ServiceCollection()
            .AddSingleton(security)
            .AddSingleton(store)
            .BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.4");
        context.Request.Headers.Cookie = $"{WebSessionStore.CookieName}={session.SessionId}";

        Assert.Null(ConsentAccessGuard.Validate(context));

        var anonymous = new DefaultHttpContext { RequestServices = services };
        anonymous.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.4");
        Assert.NotNull(ConsentAccessGuard.Validate(anonymous));
    }

    [Fact]
    public void Password_hasher_round_trips_and_rejects_tampering()
    {
        var hash = PasswordHasher.Hash(AdminPassword);

        Assert.StartsWith(PasswordHasher.Algorithm + "$", hash, StringComparison.Ordinal);
        Assert.False(hash.Contains(AdminPassword, StringComparison.Ordinal));
        Assert.True(PasswordHasher.Verify(AdminPassword, hash));
        Assert.False(PasswordHasher.Verify("passw0rd!", hash));
        Assert.False(PasswordHasher.Verify(AdminPassword, "not-a-hash"));
        Assert.False(PasswordHasher.Verify(AdminPassword, null));
        Assert.False(PasswordHasher.Verify(null, hash));
        Assert.NotEqual(hash, PasswordHasher.Hash(AdminPassword));
    }

    [Fact]
    public void Token_matching_is_exact_and_trims_input_whitespace()
    {
        var security = ServerOptions();

        Assert.True(LocalApiTokenValidator.TokenMatches(security, ServerKey));
        Assert.True(LocalApiTokenValidator.TokenMatches(security, " " + ServerKey + "\t"));
        Assert.False(LocalApiTokenValidator.TokenMatches(security, ServerKey.ToUpperInvariant()));
        Assert.False(LocalApiTokenValidator.TokenMatches(security, ""));
        Assert.False(LocalApiTokenValidator.TokenMatches(security, null));
        Assert.True(LocalApiTokenValidator.HasValidHeaderToken(security, new StringValues(ServerKey)));
        Assert.False(LocalApiTokenValidator.HasValidHeaderToken(security, new StringValues(" " + ServerKey)));
    }

    private static IDisposable ClearTokenEnvironment()
    {
        var desktop = Environment.GetEnvironmentVariable(DesktopSecurityOptions.TokenEnvironmentVariable);
        var server = Environment.GetEnvironmentVariable(ServerSecurityOptions.TokenEnvironmentVariable);
        Environment.SetEnvironmentVariable(DesktopSecurityOptions.TokenEnvironmentVariable, null);
        Environment.SetEnvironmentVariable(ServerSecurityOptions.TokenEnvironmentVariable, null);
        return new EnvironmentRestore(desktop, server);
    }

    /// <summary>测试结束时恢复被临时清空的两个令牌环境变量。</summary>
    private sealed class EnvironmentRestore(string? desktop, string? server) : IDisposable
    {
        /// <summary>恢复原始环境变量值。</summary>
        public void Dispose()
        {
            Environment.SetEnvironmentVariable(DesktopSecurityOptions.TokenEnvironmentVariable, desktop);
            Environment.SetEnvironmentVariable(ServerSecurityOptions.TokenEnvironmentVariable, server);
        }
    }

    /// <summary>内存管理员账号仓储，模拟数据库的单账号原子创建语义。</summary>
    private sealed class InMemoryAdminAccountRepository : IAdminAccountRepository
    {
        private readonly object _gate = new();
        private AdminAccount? _account;

        /// <summary>当前已创建的管理员账号（测试断言用）。</summary>
        public AdminAccount? Account
        {
            get
            {
                lock (_gate) return _account;
            }
        }

        /// <inheritdoc/>
        public Task<AdminAccount?> GetAsync(CancellationToken cancellationToken)
        {
            lock (_gate) return Task.FromResult(_account);
        }

        /// <inheritdoc/>
        public Task<bool> TryCreateAsync(AdminAccount account, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_account is not null) return Task.FromResult(false);
                _account = account;
                return Task.FromResult(true);
            }
        }
    }

    /// <summary>可手动推进的时钟，用于测试会话过期与限流窗口。</summary>
    private sealed class FakeTimeProvider : TimeProvider
    {
        /// <summary>当前 UTC 时间。</summary>
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        /// <inheritdoc/>
        public override DateTimeOffset GetUtcNow() => _now;

        /// <summary>推进时钟。</summary>
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
