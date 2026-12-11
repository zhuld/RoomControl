using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Data;
using RoomControl.Api.Hubs;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证状态写入管道按顺序合并更新，并让回放纠正等待此前更新落库。</summary>
public sealed class JoinStatePipelineTests
{
    [Fact]
    public async Task ReconcileWaitsForQueuedUpdatesBeforeClearingUnreportedJoins()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        var contextFactory = new TestContextFactory(options);
        Guid controllerId;

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var room = new Room { Name = "A101" };
            var controller = new Controller { Room = room, Name = "CIP", Host = "localhost" };
            room.Controller = controller;
            controller.JoinMappings.Add(new JoinMapping
            {
                Controller = controller,
                Name = "Main light",
                Kind = JoinKind.Digital,
                SendJoinNumber = 5,
                StateJoinNumber = 6,
                EnableJoinNumber = 7
            });
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            controllerId = controller.Id;
        }

        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);
        var pipeline = new JoinStatePipeline(store, NullLogger<JoinStatePipeline>.Instance);
        await pipeline.StartAsync(CancellationToken.None);
        try
        {
            // 若纠正先于更新执行，最终会停留在高电平；正确顺序应先写高、再按回放结果清回低。
            await pipeline.EnqueueAsync(controllerId, new AdapterJoinUpdate(6, true), CancellationToken.None);
            await pipeline.ReconcileAsync(controllerId, Array.Empty<int>(), CancellationToken.None);
            await pipeline.FlushAsync(CancellationToken.None);

            await using var db = await contextFactory.CreateDbContextAsync();
            var snapshot = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            Assert.False(snapshot.DigitalValue);
            Assert.Equal(2, await db.AuditLogs.CountAsync());
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FlushWaitsForQueuedUpdatesToBeSaved()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        var contextFactory = new TestContextFactory(options);
        Guid controllerId;

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var room = new Room { Name = "A101" };
            var controller = new Controller { Room = room, Name = "CIP", Host = "localhost" };
            room.Controller = controller;
            controller.JoinMappings.Add(new JoinMapping
            {
                Controller = controller,
                Name = "Main light",
                Kind = JoinKind.Digital,
                SendJoinNumber = 5,
                StateJoinNumber = 6,
                EnableJoinNumber = 7
            });
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            controllerId = controller.Id;
        }

        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);
        var pipeline = new JoinStatePipeline(store, NullLogger<JoinStatePipeline>.Instance);
        await pipeline.StartAsync(CancellationToken.None);
        try
        {
            await pipeline.EnqueueAsync(controllerId, new AdapterJoinUpdate(6, true), CancellationToken.None);
            await pipeline.EnqueueAsync(controllerId, new AdapterJoinUpdate(6, false), CancellationToken.None);
            await pipeline.EnqueueAsync(controllerId, new AdapterJoinUpdate(6, true), CancellationToken.None);
            await pipeline.FlushAsync(CancellationToken.None);

            await using var db = await contextFactory.CreateDbContextAsync();
            var snapshot = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            Assert.True(snapshot.DigitalValue);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    private sealed class TestContextFactory(DbContextOptions<ControlDbContext> options)
        : IDbContextFactory<ControlDbContext>
    {
        public ControlDbContext CreateDbContext() => new(options);

        public Task<ControlDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class TestHubContext : IHubContext<ControlHub>
    {
        public IHubClients Clients { get; } = new TestHubClients();
        public IGroupManager Groups { get; } = new TestGroupManager();
    }

    private sealed class TestHubClients : IHubClients
    {
        private readonly TestClientProxy _proxy = new();

        public IClientProxy All => _proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _proxy;
        public IClientProxy Client(string connectionId) => _proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _proxy;
        public IClientProxy Group(string groupName) => _proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => _proxy;
        public IClientProxy User(string userId) => _proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => _proxy;
        public IClientProxy Others => _proxy;
        public IClientProxy OthersInGroup(string groupName) => _proxy;
    }

    private sealed class TestClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class TestGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
