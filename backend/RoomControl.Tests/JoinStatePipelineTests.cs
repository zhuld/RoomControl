using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Data;
using RoomControl.Api.Hubs;
using RoomControl.Gateway;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证状态写入管道按顺序合并更新，并让回放纠正等待此前更新落库。</summary>
public sealed class JoinStatePipelineTests
{
    /// <summary>执行Reconcile Waits For Queued Updates Before Clearing Unreported Joins的具体处理。</summary>
    [Fact]
    public async Task ReconcileWaitsForQueuedUpdatesBeforeClearingUnreportedJoins()
    {
        // connection：新创建的 已建立或待关闭的连接。
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // options：新创建的 方法或连接使用的配置选项。
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        // contextFactory：保存context Factory值。
        var contextFactory = new TestContextFactory(options);
        // controllerId：controller Id唯一标识。
        Guid controllerId;

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // room：新创建的 当前关联的教室。
            var room = new Room { Name = "A101" };
            // controller：新创建的 当前控制器对象。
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

        // store：保存store值。
        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);
        // pipeline：保存pipeline值。
        var pipeline = new JoinStatePipeline(store, NullLogger<JoinStatePipeline>.Instance);
        await pipeline.StartAsync(CancellationToken.None);
        try
        {
            // 若纠正先于更新执行，最终会停留在高电平；正确顺序应先写高、再按回放结果清回低。
            await pipeline.EnqueueAsync(controllerId, new AdapterJoinUpdate(6, true), CancellationToken.None);
            await pipeline.ReconcileAsync(controllerId, Array.Empty<int>(), CancellationToken.None);
            await pipeline.FlushAsync(CancellationToken.None);

            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await contextFactory.CreateDbContextAsync();
            // snapshot：保存snapshot值。
            var snapshot = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            Assert.False(snapshot.DigitalValue);
            Assert.Equal(2, await db.AuditLogs.CountAsync());
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>执行Flush Waits For Queued Updates To Be Saved的具体处理。</summary>
    [Fact]
    public async Task FlushWaitsForQueuedUpdatesToBeSaved()
    {
        // connection：新创建的 已建立或待关闭的连接。
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // options：新创建的 方法或连接使用的配置选项。
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        // contextFactory：保存context Factory值。
        var contextFactory = new TestContextFactory(options);
        // controllerId：controller Id唯一标识。
        Guid controllerId;

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // room：新创建的 当前关联的教室。
            var room = new Room { Name = "A101" };
            // controller：新创建的 当前控制器对象。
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

        // store：保存store值。
        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);
        // pipeline：保存pipeline值。
        var pipeline = new JoinStatePipeline(store, NullLogger<JoinStatePipeline>.Instance);
        await pipeline.StartAsync(CancellationToken.None);
        try
        {
            await pipeline.EnqueueAsync(controllerId, new AdapterJoinUpdate(6, true), CancellationToken.None);
            await pipeline.EnqueueAsync(controllerId, new AdapterJoinUpdate(6, false), CancellationToken.None);
            await pipeline.EnqueueAsync(controllerId, new AdapterJoinUpdate(6, true), CancellationToken.None);
            await pipeline.FlushAsync(CancellationToken.None);

            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await contextFactory.CreateDbContextAsync();
            // snapshot：保存snapshot值。
            var snapshot = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            Assert.True(snapshot.DigitalValue);
        }
        finally
        {
            await pipeline.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>创建并配置Test Context Factory所需的实例。</summary>
    /// <summary>验证Test Context Factory对应的测试场景及约束。</summary>
    private sealed class TestContextFactory(DbContextOptions<ControlDbContext> options)
        : IDbContextFactory<ControlDbContext>
    {
        /// <summary>创建Db Context。</summary>
        public ControlDbContext CreateDbContext() => new(options);

        /// <summary>创建Db Context。</summary>
        public Task<ControlDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    /// <summary>表示Test Hub Context相关的数据和职责。</summary>
    private sealed class TestHubContext : IHubContext<ControlHub>
    {
        /// <summary>获取或设置Clients的当前值。</summary>
        public IHubClients Clients { get; } = new TestHubClients();
        /// <summary>获取或设置Groups的当前值。</summary>
        public IGroupManager Groups { get; } = new TestGroupManager();
    }

    /// <summary>表示Test Hub Clients相关的数据和职责。</summary>
    private sealed class TestHubClients : IHubClients
    {
        /// <summary>保存所属实例的proxy状态。</summary>
        private readonly TestClientProxy _proxy = new();

        /// <summary>获取或设置All的当前值。</summary>
        public IClientProxy All => _proxy;
        /// <summary>执行All Except的具体处理。</summary>
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _proxy;
        /// <summary>执行Client的具体处理。</summary>
        public IClientProxy Client(string connectionId) => _proxy;
        /// <summary>执行Clients的具体处理。</summary>
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _proxy;
        /// <summary>执行Group的具体处理。</summary>
        public IClientProxy Group(string groupName) => _proxy;
        /// <summary>执行Group Except的具体处理。</summary>
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _proxy;
        /// <summary>执行Groups的具体处理。</summary>
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => _proxy;
        /// <summary>在请求管道中启用r。</summary>
        public IClientProxy User(string userId) => _proxy;
        /// <summary>在请求管道中启用rs。</summary>
        public IClientProxy Users(IReadOnlyList<string> userIds) => _proxy;
        /// <summary>获取或设置Others的当前值。</summary>
        public IClientProxy Others => _proxy;
        /// <summary>执行Others In Group的具体处理。</summary>
        public IClientProxy OthersInGroup(string groupName) => _proxy;
    }

    /// <summary>表示Test Client Proxy相关的数据和职责。</summary>
    private sealed class TestClientProxy : IClientProxy
    {
        /// <summary>发送Core并处理远端响应。</summary>
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    /// <summary>表示Test Group Manager相关的数据和职责。</summary>
    private sealed class TestGroupManager : IGroupManager
    {
        /// <summary>执行添加To Group处理。</summary>
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        /// <summary>执行移除From Group处理。</summary>
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
