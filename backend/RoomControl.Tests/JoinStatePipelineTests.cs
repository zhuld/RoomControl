using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Data;
using RoomControl.Gateway;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Tests;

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
            new TestRealtimeNotifier(),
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
            new TestRealtimeNotifier(),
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
}
