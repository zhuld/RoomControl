using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Hubs;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>验证 SignalR 房间分组操作会重新检查账号是否仍启用。</summary>
public sealed class ControlHubTests
{
    /// <summary>执行Join Room_Adds Group For Active Account的具体处理。</summary>
    [Fact]
    public async Task JoinRoom_AddsGroupForActiveAccount()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);

        await fixture.CreateHub().JoinRoom(Guid.NewGuid());

        Assert.False(fixture.Context.Aborted);
        Assert.Single(fixture.Groups.Added);
    }

    /// <summary>执行Join Room_Aborts Connection When Account Disabled的具体处理。</summary>
    [Fact]
    public async Task JoinRoom_AbortsConnectionWhenAccountDisabled()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: false);

        await fixture.CreateHub().JoinRoom(Guid.NewGuid());

        Assert.True(fixture.Context.Aborted);
        Assert.Empty(fixture.Groups.Added);
    }

    /// <summary>执行Leave Room_Aborts Connection When Account Deleted的具体处理。</summary>
    [Fact]
    public async Task LeaveRoom_AbortsConnectionWhenAccountDeleted()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        // hub：保存hub值。
        var hub = fixture.CreateHub();
        fixture.Service.DeleteUser(fixture.UserId, "other-admin");

        await hub.LeaveRoom(Guid.NewGuid());

        Assert.True(fixture.Context.Aborted);
        Assert.Empty(fixture.Groups.Removed);
    }

    /// <summary>执行Join Room_Aborts Connection After Password Change的具体处理。</summary>
    [Fact]
    public async Task JoinRoom_AbortsConnectionAfterPasswordChange()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        // hub：保存hub值。
        var hub = fixture.CreateHub();
        Assert.True(fixture.Service.ChangePassword("ops", "secret123456", "secret654321"));

        await hub.JoinRoom(Guid.NewGuid());

        Assert.True(fixture.Context.Aborted);
        Assert.Empty(fixture.Groups.Added);
    }

    /// <summary>连接ed Session_Is Aborted When Account Disabled。</summary>
    [Fact]
    public async Task ConnectedSession_IsAbortedWhenAccountDisabled()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        // hub：保存hub值。
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();

        fixture.Service.UpdateUser(fixture.UserId, new UpdateUserRequest(null, null, false), "other-admin");

        Assert.True(fixture.Context.Aborted);
    }

    /// <summary>连接ed Session_Is Aborted When Role Demoted。</summary>
    [Fact]
    public async Task ConnectedSession_IsAbortedWhenRoleDemoted()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        // hub：保存hub值。
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();

        fixture.Service.UpdateUser(
            fixture.UserId,
            new UpdateUserRequest(null, UserRoleExtensions.ViewerName, null),
            "other-admin");

        Assert.True(fixture.Context.Aborted);
    }

    /// <summary>连接ed Session_Is Aborted When Password Changed。</summary>
    [Fact]
    public async Task ConnectedSession_IsAbortedWhenPasswordChanged()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        // hub：保存hub值。
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();

        Assert.True(fixture.Service.ChangePassword("ops", "secret123456", "secret654321"));

        Assert.True(fixture.Context.Aborted);
    }

    /// <summary>断开ed Session_Is Not Aborted On Later Account Change。</summary>
    [Fact]
    public async Task DisconnectedSession_IsNotAbortedOnLaterAccountChange()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        // hub：保存hub值。
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();
        await hub.OnDisconnectedAsync(null);

        fixture.Service.UpdateUser(fixture.UserId, new UpdateUserRequest(null, null, false), "other-admin");

        Assert.False(fixture.Context.Aborted);
    }

    /// <summary>超过绝对会话寿命的 Cookie 建立的 SignalR 长连接在下次操作时必须被中止。</summary>
    [Fact]
    public async Task JoinRoom_AbortsConnectionAfterAbsoluteSessionLifetime()
    {
        var expiredIssued = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds().ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true, expiredIssued);

        await fixture.CreateHub().JoinRoom(Guid.NewGuid());

        Assert.True(fixture.Context.Aborted);
        Assert.Empty(fixture.Groups.Added);
    }

    /// <summary>执行移除Invalid_Aborts Admin Subscriber Without Admin Role处理。</summary>
    [Fact]
    public async Task RemoveInvalid_AbortsAdminSubscriberWithoutAdminRole()
    {
        // fixture：保存fixture值。
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        // hub：保存hub值。
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();
        fixture.Connections.RequireAdmin(fixture.Context.ConnectionId);

        Assert.Equal(0, fixture.Connections.RemoveInvalid((_, _, _, _) => (true, true)));
        Assert.False(fixture.Context.Aborted);

        Assert.Equal(1, fixture.Connections.RemoveInvalid((_, _, _, _) => (true, false)));
        Assert.True(fixture.Context.Aborted);
    }

    /// <summary>表示Control Hub Fixture相关的数据和职责。</summary>
    private sealed class ControlHubFixture : IAsyncDisposable
    {
        /// <summary>保存所属实例的connection状态。</summary>
        private readonly SqliteConnection _connection;

        /// <summary>执行Control Hub Fixture的具体处理。</summary>
        private ControlHubFixture(
            SqliteConnection connection,
            UserService service,
            RealtimeConnectionRegistry connections,
            Guid userId,
            string? sessionIssued)
        {
            _connection = connection;
            Service = service;
            Connections = connections;
            UserId = userId;
            // session：保存session值。
            var session = service.GetActiveSession("ops");
            Context = new TestCallerContext("ops", session?.SecurityStamp, sessionIssued);
            Groups = new TestGroupManager();
        }

        /// <summary>获取或设置Service的当前值。</summary>
        public UserService Service { get; }
        /// <summary>获取或设置Connections的当前值。</summary>
        public RealtimeConnectionRegistry Connections { get; }
        /// <summary>获取或设置UserId的当前值。</summary>
        public Guid UserId { get; }
        /// <summary>获取或设置Context的当前值。</summary>
        public TestCallerContext Context { get; }
        /// <summary>获取或设置Groups的当前值。</summary>
        public TestGroupManager Groups { get; }

        /// <summary>创建Create。</summary>
        public static async Task<ControlHubFixture> CreateAsync(bool isActive, string? sessionIssued = null)
        {
            // 共享内存 SQLite 连接使测试中的 UserService 和 Hub 使用同一份账号数据。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            // options：新创建的 方法或连接使用的配置选项。
            var options = new DbContextOptionsBuilder<ControlDbContext>()
                .UseSqlite(connection)
                .Options;
            // db：新创建的 数据库上下文或当前数据库操作句柄。
            var db = new ControlDbContext(options);
            await db.Database.EnsureCreatedAsync();

            // connections：保存connections值。
            var connections = new RealtimeConnectionRegistry();
            // service：新创建的 本次调用的业务服务。
            var service = new UserService(db, connections);
            service.CreateUser(new CreateUserRequest("other-admin", "secret123456", UserRoleExtensions.AdminName, true));
            // user：保存user值。
            var user = service.CreateUser(
                new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, isActive));
            return new ControlHubFixture(connection, service, connections, user.Id, sessionIssued);
        }

        /// <summary>创建Hub。</summary>
        public ControlHub CreateHub() => new(Service, Connections) { Context = Context, Groups = Groups };

        /// <summary>释放Dispose。</summary>
        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
    }

    /// <summary>表示Test Caller Context相关的数据和职责。</summary>
    /// <summary>验证Test Caller Context对应的测试场景及约束。</summary>
    private sealed class TestCallerContext(string username, string? securityStamp, string? sessionIssued = null)
        : HubCallerContext
    {
        /// <summary>保存所属实例的user状态。</summary>
        private readonly ClaimsPrincipal _user = CreateUser(username, securityStamp, sessionIssued);

        private static ClaimsPrincipal CreateUser(string username, string? securityStamp, string? sessionIssued)
        {
            var claims = new List<Claim> { new(ClaimTypes.Name, username) };
            if (securityStamp is not null)
            {
                claims.Add(new Claim(UserService.SecurityStampClaimType, securityStamp));
            }
            if (sessionIssued is not null)
            {
                claims.Add(new Claim(UserService.SessionIssuedClaimType, sessionIssued));
            }
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        }

        /// <summary>获取或设置Aborted的当前值。</summary>
        public bool Aborted { get; private set; }
        /// <summary>获取或设置ConnectionId的当前值。</summary>
        public override string ConnectionId => "conn-1";
        /// <summary>获取或设置UserIdentifier的当前值。</summary>
        public override string? UserIdentifier => username;
        /// <summary>获取或设置User的当前值。</summary>
        public override ClaimsPrincipal? User => _user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        /// <summary>获取或设置ConnectionAborted的当前值。</summary>
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        /// <summary>获取或设置Features的当前值。</summary>
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        /// <summary>执行Abort的具体处理。</summary>
        public override void Abort() => Aborted = true;
    }

    /// <summary>表示Test Group Manager相关的数据和职责。</summary>
    private sealed class TestGroupManager : IGroupManager
    {
        /// <summary>获取或设置Added的当前值。</summary>
        public List<string> Added { get; } = [];
        /// <summary>获取或设置Removed的当前值。</summary>
        public List<string> Removed { get; } = [];

        /// <summary>执行添加To Group处理。</summary>
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Added.Add(groupName);
            return Task.CompletedTask;
        }

        /// <summary>执行移除From Group处理。</summary>
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Removed.Add(groupName);
            return Task.CompletedTask;
        }
    }
}
