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

namespace RoomControl.Api.Tests;

/// <summary>验证 SignalR 房间分组操作会重新检查账号是否仍启用。</summary>
public sealed class ControlHubTests
{
    [Fact]
    public async Task JoinRoom_AddsGroupForActiveAccount()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);

        await fixture.CreateHub().JoinRoom(Guid.NewGuid());

        Assert.False(fixture.Context.Aborted);
        Assert.Single(fixture.Groups.Added);
    }

    [Fact]
    public async Task JoinRoom_AbortsConnectionWhenAccountDisabled()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: false);

        await fixture.CreateHub().JoinRoom(Guid.NewGuid());

        Assert.True(fixture.Context.Aborted);
        Assert.Empty(fixture.Groups.Added);
    }

    [Fact]
    public async Task LeaveRoom_AbortsConnectionWhenAccountDeleted()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        var hub = fixture.CreateHub();
        fixture.Service.DeleteUser(fixture.UserId, "other-admin");

        await hub.LeaveRoom(Guid.NewGuid());

        Assert.True(fixture.Context.Aborted);
        Assert.Empty(fixture.Groups.Removed);
    }

    [Fact]
    public async Task JoinRoom_AbortsConnectionAfterPasswordChange()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        var hub = fixture.CreateHub();
        Assert.True(fixture.Service.ChangePassword("ops", "secret123456", "secret654321"));

        await hub.JoinRoom(Guid.NewGuid());

        Assert.True(fixture.Context.Aborted);
        Assert.Empty(fixture.Groups.Added);
    }

    [Fact]
    public async Task ConnectedSession_IsAbortedWhenAccountDisabled()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();

        fixture.Service.UpdateUser(fixture.UserId, new UpdateUserRequest(null, null, false), "other-admin");

        Assert.True(fixture.Context.Aborted);
    }

    [Fact]
    public async Task ConnectedSession_IsAbortedWhenRoleDemoted()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();

        fixture.Service.UpdateUser(
            fixture.UserId,
            new UpdateUserRequest(null, UserRoleExtensions.ViewerName, null),
            "other-admin");

        Assert.True(fixture.Context.Aborted);
    }

    [Fact]
    public async Task ConnectedSession_IsAbortedWhenPasswordChanged()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();

        Assert.True(fixture.Service.ChangePassword("ops", "secret123456", "secret654321"));

        Assert.True(fixture.Context.Aborted);
    }

    [Fact]
    public async Task DisconnectedSession_IsNotAbortedOnLaterAccountChange()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();
        await hub.OnDisconnectedAsync(null);

        fixture.Service.UpdateUser(fixture.UserId, new UpdateUserRequest(null, null, false), "other-admin");

        Assert.False(fixture.Context.Aborted);
    }

    [Fact]
    public async Task RemoveInvalid_AbortsAdminSubscriberWithoutAdminRole()
    {
        await using var fixture = await ControlHubFixture.CreateAsync(isActive: true);
        var hub = fixture.CreateHub();
        await hub.OnConnectedAsync();
        fixture.Connections.RequireAdmin(fixture.Context.ConnectionId);

        Assert.Equal(0, fixture.Connections.RemoveInvalid((_, _) => (true, true)));
        Assert.False(fixture.Context.Aborted);

        Assert.Equal(1, fixture.Connections.RemoveInvalid((_, _) => (true, false)));
        Assert.True(fixture.Context.Aborted);
    }

    private sealed class ControlHubFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private ControlHubFixture(
            SqliteConnection connection,
            UserService service,
            RealtimeConnectionRegistry connections,
            Guid userId)
        {
            _connection = connection;
            Service = service;
            Connections = connections;
            UserId = userId;
            var session = service.GetActiveSession("ops");
            Context = new TestCallerContext("ops", session?.SecurityStamp);
            Groups = new TestGroupManager();
        }

        public UserService Service { get; }
        public RealtimeConnectionRegistry Connections { get; }
        public Guid UserId { get; }
        public TestCallerContext Context { get; }
        public TestGroupManager Groups { get; }

        public static async Task<ControlHubFixture> CreateAsync(bool isActive)
        {
            // 共享内存 SQLite 连接使测试中的 UserService 和 Hub 使用同一份账号数据。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ControlDbContext>()
                .UseSqlite(connection)
                .Options;
            var db = new ControlDbContext(options);
            await db.Database.EnsureCreatedAsync();

            var connections = new RealtimeConnectionRegistry();
            var service = new UserService(db, connections);
            service.CreateUser(new CreateUserRequest("other-admin", "secret123456", UserRoleExtensions.AdminName, true));
            var user = service.CreateUser(
                new CreateUserRequest("ops", "secret123456", UserRoleExtensions.OperatorName, isActive));
            return new ControlHubFixture(connection, service, connections, user.Id);
        }

        public ControlHub CreateHub() => new(Service, Connections) { Context = Context, Groups = Groups };

        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
    }

    private sealed class TestCallerContext(string username, string? securityStamp) : HubCallerContext
    {
        private readonly ClaimsPrincipal _user =
            new(new ClaimsIdentity(
                securityStamp is null
                    ? [new Claim(ClaimTypes.Name, username)]
                    : [
                        new Claim(ClaimTypes.Name, username),
                        new Claim(UserService.SecurityStampClaimType, securityStamp),
                    ],
                "test"));

        public bool Aborted { get; private set; }
        public override string ConnectionId => "conn-1";
        public override string? UserIdentifier => username;
        public override ClaimsPrincipal? User => _user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override void Abort() => Aborted = true;
    }

    private sealed class TestGroupManager : IGroupManager
    {
        public List<string> Added { get; } = [];
        public List<string> Removed { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Added.Add(groupName);
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Removed.Add(groupName);
            return Task.CompletedTask;
        }
    }
}
