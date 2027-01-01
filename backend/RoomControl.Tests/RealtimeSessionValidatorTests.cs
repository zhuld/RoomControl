using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Realtime;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证实时连接在分组操作前和定期复核时按账号当前会话状态与权限处理。</summary>
public sealed class RealtimeSessionValidatorTests
{
    /// <summary>账号启用且安全戳一致时校验通过，并返回数据库中的当前角色。</summary>
    [Fact]
    public async Task ActiveAccount_ReturnsCurrentRole()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: true);
        var connection = fixture.CreateConnection();

        Assert.True(fixture.Validator.IsCurrentSession(connection, out var role));
        Assert.Equal(UserRole.Operator, role);
    }

    /// <summary>账号被禁用后既有连接校验失败。</summary>
    [Fact]
    public async Task DisabledAccount_IsInvalid()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: false);
        var connection = fixture.CreateConnection();

        Assert.False(fixture.Validator.IsCurrentSession(connection, out var role));
        Assert.Null(role);
    }

    /// <summary>账号被删除后既有连接校验失败。</summary>
    [Fact]
    public async Task DeletedAccount_IsInvalid()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: true);
        var connection = fixture.CreateConnection();
        Assert.True(fixture.Service.DeleteUser(fixture.UserId, "other-admin"));

        Assert.False(fixture.Validator.IsCurrentSession(connection, out _));
    }

    /// <summary>密码修改轮换安全戳后，旧连接的安全戳不再匹配。</summary>
    [Fact]
    public async Task PasswordChange_InvalidatesExistingConnection()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: true);
        var connection = fixture.CreateConnection();
        Assert.True(fixture.Service.ChangePassword("ops", "secret123456", "secret654321"));

        Assert.False(fixture.Validator.IsCurrentSession(connection, out _));
    }

    /// <summary>超过绝对会话寿命的 Cookie 所建连接校验失败。</summary>
    [Fact]
    public async Task ExpiredAbsoluteSession_IsInvalid()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: true);
        var expiredIssued = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds();
        var connection = fixture.CreateConnection(sessionIssuedUnix: expiredIssued);

        Assert.False(fixture.Validator.IsCurrentSession(connection, out _));
    }

    /// <summary>连接存活超过滑动寿命上限时校验失败。</summary>
    [Fact]
    public async Task ConnectionOlderThanSlidingLifetime_IsInvalid()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: true);
        var connection = fixture.CreateConnection(
            connectedAtUtc: DateTimeOffset.UtcNow - SessionLifetime.SlidingLifetime - TimeSpan.FromMinutes(1));

        Assert.False(fixture.Validator.IsCurrentSession(connection, out _));
    }

    /// <summary>账号禁用后，用户服务立即通过登记表断开连接。</summary>
    [Fact]
    public async Task AccountChanges_ImmediatelyAbortRegisteredConnection()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: true);
        var connection = fixture.CreateConnection();
        var aborted = 0;
        fixture.Connections.Register(
            connection.ConnectionId,
            connection.Username,
            connection.SecurityStamp,
            connection.SessionIssuedUnix,
            connection.ConnectedAtUtc,
            () => Interlocked.Increment(ref aborted));

        fixture.Service.UpdateUser(fixture.UserId, new UpdateUserRequest(null, null, false), "other-admin");
        Assert.Equal(1, aborted);
    }

    /// <summary>连接注销后，后续账号变更不再触发中止回调。</summary>
    [Fact]
    public async Task UnregisteredConnection_IsNotAbortedOnLaterAccountChange()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: true);
        var aborted = 0;
        fixture.Connections.Register(
            "conn-1",
            "ops",
            fixture.SecurityStamp,
            null,
            DateTimeOffset.UtcNow,
            () => Interlocked.Increment(ref aborted));
        fixture.Connections.Unregister("conn-1");

        fixture.Service.UpdateUser(fixture.UserId, new UpdateUserRequest(null, null, false), "other-admin");

        Assert.Equal(0, aborted);
    }

    /// <summary>定期复核会断开已订阅管理员数据但不再具备管理员角色的连接。</summary>
    [Fact]
    public async Task RemoveInvalid_AbortsAdminSubscriberWithoutAdminRole()
    {
        await using var fixture = await SessionFixture.CreateAsync(isActive: true);
        var connection = fixture.CreateConnection();
        var aborted = 0;
        fixture.Connections.Register(
            connection.ConnectionId,
            connection.Username,
            connection.SecurityStamp,
            connection.SessionIssuedUnix,
            connection.ConnectedAtUtc,
            () => Interlocked.Increment(ref aborted));
        fixture.Connections.RequireAdmin(connection.ConnectionId);

        Assert.Equal(0, fixture.Connections.RemoveInvalid((_, _, _, _) => (true, true)));
        Assert.Equal(0, aborted);

        Assert.Equal(1, fixture.Connections.RemoveInvalid((_, _, _, _) => (true, false)));
        Assert.Equal(1, aborted);
    }

    /// <summary>用共享内存 SQLite 构造真实 UserService 与实时会话校验器。</summary>
    private sealed class SessionFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _provider;
        private readonly AsyncServiceScope _scope;

        private SessionFixture(
            SqliteConnection connection,
            ServiceProvider provider,
            AsyncServiceScope scope,
            UserService service,
            RealtimeConnectionRegistry connections,
            RealtimeSessionValidator validator,
            Guid userId,
            string securityStamp)
        {
            _connection = connection;
            _provider = provider;
            _scope = scope;
            Service = service;
            Connections = connections;
            Validator = validator;
            UserId = userId;
            SecurityStamp = securityStamp;
        }

        public UserService Service { get; }
        public RealtimeConnectionRegistry Connections { get; }
        public RealtimeSessionValidator Validator { get; }
        public Guid UserId { get; }
        public string SecurityStamp { get; }

        public static async Task<SessionFixture> CreateAsync(bool isActive)
        {
            // 共享内存 SQLite 连接使测试中的 UserService 与实时校验器使用同一份账号数据。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection();
            services.AddDbContext<ControlDbContext>(options => options.UseSqlite(connection));
            services.AddSingleton<RealtimeConnectionRegistry>();
            services.AddScoped<UserService>();
            var provider = services.BuildServiceProvider();
            var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            await db.Database.EnsureCreatedAsync();
            var service = scope.ServiceProvider.GetRequiredService<UserService>();
            service.CreateUser(new CreateUserRequest("other-admin", "secret123456", UserRoleExtensions.AdminName, true));
            service.CreateUser(new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, isActive));
            var user = db.Users.AsNoTracking().Single(item => item.Username == "ops");
            var validator = new RealtimeSessionValidator(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new ConfigurationBuilder().Build());
            return new SessionFixture(
                connection,
                provider,
                scope,
                service,
                provider.GetRequiredService<RealtimeConnectionRegistry>(),
                validator,
                user.Id,
                user.SecurityStamp);
        }

        /// <summary>按当前账号快照构造一条测试连接。</summary>
        public RealtimeConnection CreateConnection(
            long? sessionIssuedUnix = null,
            DateTimeOffset? connectedAtUtc = null) =>
            new(
                Guid.NewGuid().ToString("N"),
                "ops",
                SecurityStamp,
                sessionIssuedUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                connectedAtUtc ?? DateTimeOffset.UtcNow,
                () => { });

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
