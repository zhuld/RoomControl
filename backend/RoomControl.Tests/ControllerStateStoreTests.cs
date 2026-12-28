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

/// <summary>验证中控重连和状态回放时快照的保留、重置与纠正规则。</summary>
public sealed class ControllerStateStoreTests
{
    /// <summary>保存Join Updates_Persists Analog And Serial Values By Signal Kind。</summary>
    [Fact]
    public async Task SaveJoinUpdates_PersistsAnalogAndSerialValuesBySignalKind()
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
            db.JoinMappings.AddRange(
                new JoinMapping
                {
                    Controller = controller,
                    Name = "Level",
                    Kind = JoinKind.Analog,
                    SendJoinNumber = 100,
                    StateJoinNumber = 101
                },
                new JoinMapping
                {
                    Controller = controller,
                    Name = "Display",
                    Kind = JoinKind.Serial,
                    SendJoinNumber = 200,
                    StateJoinNumber = 201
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
        await store.SaveJoinUpdatesAsync(
            controllerId,
            [
                AdapterJoinUpdate.Analog(101, 4096),
                AdapterJoinUpdate.Serial(201, "Input ready")
            ],
            CancellationToken.None);

        // verify：保存verify值。
        await using var verify = await contextFactory.CreateDbContextAsync();
        // analog：保存analog值。
        var analog = await verify.JoinSnapshots.SingleAsync(item => item.Kind == JoinKind.Analog);
        // serial：保存serial值。
        var serial = await verify.JoinSnapshots.SingleAsync(item => item.Kind == JoinKind.Serial);
        Assert.Equal((ushort?)4096, analog.AnalogValue);
        Assert.Equal("Input ready", serial.SerialValue);
    }

    /// <summary>执行Reconnecting Resets Enable State To Low Until That Join Reports Again的具体处理。</summary>
    [Fact]
    public async Task ReconnectingResetsEnableStateToLowUntilThatJoinReportsAgain()
    {
        // 普通状态保留最后值，但使能状态在设备重新上报高电平前必须按低电平处理。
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
            db.JoinSnapshots.AddRange(
                new JoinSnapshot
                {
                    ControllerId = controller.Id,
                    Kind = JoinKind.Digital,
                    JoinNumber = 6,
                    DigitalValue = true,
                    LastReportedAtUtc = DateTimeOffset.UtcNow
                },
                new JoinSnapshot
                {
                    ControllerId = controller.Id,
                    Kind = JoinKind.Digital,
                    JoinNumber = 7,
                    DigitalValue = true,
                    LastReportedAtUtc = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
            controllerId = controller.Id;
        }

        // store：保存store值。
        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);
        await store.SetConnectionAsync(controllerId, true, null, CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // status：异步操作返回的 本次操作的状态码或状态值。
            var status = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            // enable：保存enable值。
            var enable = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 7);
            Assert.True(status.DigitalValue);
            Assert.False(enable.DigitalValue);
        }

        await store.SaveJoinUpdatesAsync(controllerId, [new AdapterJoinUpdate(7, true)], CancellationToken.None);
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // enable：保存enable值。
            var enable = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 7);
            Assert.True(enable.DigitalValue);
        }
    }

    /// <summary>执行Reconcile State Snapshots_Clears Unreported State Joins And Keeps Enable Joins的具体处理。</summary>
    [Fact]
    public async Task ReconcileStateSnapshots_ClearsUnreportedStateJoinsAndKeepsEnableJoins()
    {
        // 状态回放结束时，只清除本轮未上报的高电平状态 Join。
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
            db.JoinSnapshots.AddRange(
                new JoinSnapshot
                {
                    ControllerId = controller.Id,
                    Kind = JoinKind.Digital,
                    JoinNumber = 6,
                    DigitalValue = true,
                    LastReportedAtUtc = DateTimeOffset.UtcNow
                },
                new JoinSnapshot
                {
                    ControllerId = controller.Id,
                    Kind = JoinKind.Digital,
                    JoinNumber = 7,
                    DigitalValue = true,
                    LastReportedAtUtc = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
            controllerId = controller.Id;
        }

        // store：保存store值。
        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);
        await store.ReconcileStateSnapshotsAsync(controllerId, [], CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // state：保存state值。
            var state = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            // enable：保存enable值。
            var enable = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 7);
            Assert.False(state.DigitalValue);
            Assert.True(enable.DigitalValue);
        }

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // state：保存state值。
            var state = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            state.DigitalValue = true;
            await db.SaveChangesAsync();
        }

        await store.ReconcileStateSnapshotsAsync(controllerId, [6], CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // state：保存state值。
            var state = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            Assert.True(state.DigitalValue);
        }
    }

    /// <summary>断开ing Online Controller_Records Only One Audit Entry。</summary>
    [Fact]
    public async Task DisconnectingOnlineController_RecordsOnlyOneAuditEntry()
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
            var room = new Room { Name = "A101", Building = "A楼", Floor = "1F" };
            // controller：新创建的 当前控制器对象。
            var controller = new Controller { Room = room, Name = "CIP", Host = "localhost", IsOnline = true };
            room.Controller = controller;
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
        await store.SetConnectionAsync(controllerId, false, "连接已停止。", CancellationToken.None);
        await store.SetConnectionAsync(controllerId, false, "连接已停止。", CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // entry：异步操作返回的 集合或映射中的单个条目。
            var entry = await db.AuditLogs.SingleAsync();
            Assert.Equal(AuditLogCategories.Connection, entry.Category);
            Assert.Equal("中控连接断开", entry.Action);
            Assert.Equal("教室「A楼 · 1F · A101」· 中控「CIP」", entry.Target);
            Assert.Equal("系统", entry.Actor);
        }
    }

    /// <summary>执行Reconnecting Controller_Records Connection Audit Entries On Each Transition的具体处理。</summary>
    [Fact]
    public async Task ReconnectingController_RecordsConnectionAuditEntriesOnEachTransition()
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
            var room = new Room { Name = "A101", Building = "A楼", Floor = "1F" };
            // controller：新创建的 当前控制器对象。
            var controller = new Controller { Room = room, Name = "CIP", Host = "localhost" };
            room.Controller = controller;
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
        // 重复上报同一状态不应重复记录，只在在线状态真正切换时写连接日志。
        await store.SetConnectionAsync(controllerId, true, null, CancellationToken.None);
        await store.SetConnectionAsync(controllerId, false, "连接已停止。", CancellationToken.None);
        await store.SetConnectionAsync(controllerId, false, "连接已停止。", CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // entries：保存entries值。
            var entries = await db.AuditLogs.OrderBy(entry => entry.OccurredAtUtc).ToListAsync();
            Assert.Equal(2, entries.Count);
            Assert.All(entries, entry => Assert.Equal(AuditLogCategories.Connection, entry.Category));
            Assert.Contains(entries, entry => entry.Action == "中控连接成功");
            Assert.Contains(entries, entry => entry.Action == "中控连接断开");
        }
    }

    /// <summary>保存Join Update_Records Audit Entry Only When Digital Value Changes。</summary>
    [Fact]
    public async Task SaveJoinUpdate_RecordsAuditEntryOnlyWhenDigitalValueChanges()
    {
        // 设备上报导致的状态变化写审计日志；相同电平重复上报不重复记录。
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
            var room = new Room { Name = "A101", Building = "A楼", Floor = "1F" };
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
            });
            db.Rooms.Add(room);
            db.JoinSnapshots.Add(new JoinSnapshot
            {
                ControllerId = controller.Id,
                Kind = JoinKind.Digital,
                JoinNumber = 6,
                DigitalValue = false,
                LastReportedAtUtc = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            controllerId = controller.Id;
        }

        // store：保存store值。
        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);
        await store.SaveJoinUpdatesAsync(controllerId, [new AdapterJoinUpdate(6, true)], CancellationToken.None);
        await store.SaveJoinUpdatesAsync(controllerId, [new AdapterJoinUpdate(6, true)], CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // entry：异步操作返回的 集合或映射中的单个条目。
            var entry = await db.AuditLogs.SingleAsync();
            Assert.Equal(AuditLogCategories.State, entry.Category);
            Assert.Equal("状态变更 Join 6：低电平 → 高电平", entry.Action);
            Assert.Equal("教室「A楼 · 1F · A101」· 控制点「Main light」", entry.Target);
            Assert.Equal("设备", entry.Actor);
        }
    }

    /// <summary>保存Join Update_First Low Report Does Not Record Audit Entry。</summary>
    [Fact]
    public async Task SaveJoinUpdate_FirstLowReportDoesNotRecordAuditEntry()
    {
        // 未上报过的 Join 按低电平处理，首次低电平回报不产生状态变化日志。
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
        await store.SaveJoinUpdatesAsync(controllerId, [new AdapterJoinUpdate(6, false)], CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            Assert.Empty(await db.AuditLogs.ToListAsync());
            // snapshot：保存snapshot值。
            var snapshot = await db.JoinSnapshots.SingleAsync(item => item.JoinNumber == 6);
            Assert.False(snapshot.DigitalValue);
        }
    }

    /// <summary>执行启动up Resets Persisted State Snapshots To Low处理。</summary>
    [Fact]
    public async Task StartupResetsPersistedStateSnapshotsToLow()
    {
        // 进程启动后设备尚未回报，数据库里残留的高电平不能继续显示，统一回落为低电平。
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
            var controller = new Controller { Room = room, Name = "CIP", Host = "localhost", IsOnline = true };
            room.Controller = controller;
            db.Rooms.Add(room);
            db.JoinSnapshots.AddRange(
                new JoinSnapshot
                {
                    ControllerId = controller.Id,
                    Kind = JoinKind.Digital,
                    JoinNumber = 6,
                    DigitalValue = true,
                    LastReportedAtUtc = DateTimeOffset.UtcNow
                },
                new JoinSnapshot
                {
                    ControllerId = controller.Id,
                    Kind = JoinKind.Digital,
                    JoinNumber = 7,
                    DigitalValue = false,
                    LastReportedAtUtc = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
            controllerId = controller.Id;
        }

        // store：保存store值。
        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);
        await store.MarkAllOfflineAsync(CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            Assert.All(await db.JoinSnapshots.ToListAsync(), snapshot => Assert.False(snapshot.DigitalValue));
            // controller：异步操作返回的 当前控制器对象。
            var controller = await db.Controllers.SingleAsync(item => item.Id == controllerId);
            Assert.False(controller.IsOnline);
        }
    }

    /// <summary>执行Status Broadcast Uses Independent Token And Survives Hub Failure的具体处理。</summary>
    [Fact]
    public async Task StatusBroadcastUsesIndependentTokenAndSurvivesHubFailure()
    {
        // 推送发生在状态落库之后：即使推送失败，也不能抛错或回滚在线状态。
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
        // roomId：当前教室的唯一标识。
        Guid roomId;

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // room：新创建的 当前关联的教室。
            var room = new Room { Name = "A101", Building = "A楼", Floor = "1F" };
            // controller：新创建的 当前控制器对象。
            var controller = new Controller { Room = room, Name = "CIP", Host = "localhost" };
            room.Controller = controller;
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            controllerId = controller.Id;
            roomId = room.Id;
        }

        // proxy：保存proxy值。
        var proxy = new RecordingClientProxy { Failure = new InvalidOperationException("hub unavailable") };
        // clients：保存clients值。
        var clients = new TestHubClients(proxy);
        // store：保存store值。
        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(clients),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);

        await store.SetConnectionAsync(controllerId, true, null, CancellationToken.None);

        Assert.Equal($"room:{roomId}", clients.LastGroup);
        Assert.Equal("controllerStatusChanged", proxy.LastMethod);
        // 推送不跟随设备读取循环的取消令牌。
        Assert.False(proxy.LastToken.CanBeCanceled);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            Assert.True((await db.Controllers.SingleAsync()).IsOnline);
        }
    }

    /// <summary>执行State Push_Carries Monotonic Version Within Same Epoch的具体处理。</summary>
    [Fact]
    public async Task StatePush_CarriesMonotonicVersionWithinSameEpoch()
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
        // roomId：当前教室的唯一标识。
        Guid roomId;

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // room：新创建的 当前关联的教室。
            var room = new Room { Name = "A101" };
            // controller：新创建的 当前控制器对象。
            var controller = new Controller { Room = room, Name = "CIP", Host = "localhost" };
            room.Controller = controller;
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            controllerId = controller.Id;
            roomId = room.Id;
        }

        // proxy：保存proxy值。
        var proxy = new RecordingClientProxy();
        // store：保存store值。
        var store = new ControllerStateStore(
            contextFactory,
            new TestHubContext(new TestHubClients(proxy)),
            new RoomControlDiagnostics(),
            NullLogger<ControllerStateStore>.Instance);

        await store.SaveJoinUpdatesAsync(controllerId, [new AdapterJoinUpdate(6, true)], CancellationToken.None);
        Assert.Equal("joinStateChanged", proxy.LastMethod);
        Assert.Equal(1L, PayloadProperty(proxy.LastArgs, "version"));
        Assert.Equal(store.StateEpoch, PayloadProperty(proxy.LastArgs, "epoch"));

        await store.SaveJoinUpdatesAsync(controllerId, [new AdapterJoinUpdate(6, false)], CancellationToken.None);
        Assert.Equal(2L, PayloadProperty(proxy.LastArgs, "version"));
        Assert.Equal(2L, store.GetRoomVersion(roomId));
    }

    /// <summary>执行Payload Property的具体处理。</summary>
    private static object? PayloadProperty(object?[]? args, string name) =>
        args is { Length: > 0 } && args[0] is { } payload
            ? payload.GetType().GetProperty(name)?.GetValue(payload)
            : null;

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
    /// <summary>验证Test Hub Context对应的测试场景及约束。</summary>
    private sealed class TestHubContext(IHubClients? clients = null) : IHubContext<ControlHub>
    {
        /// <summary>获取或设置Clients的当前值。</summary>
        public IHubClients Clients { get; } = clients ?? new TestHubClients(new TestClientProxy());
        /// <summary>获取或设置Groups的当前值。</summary>
        public IGroupManager Groups { get; } = new TestGroupManager();
    }

    /// <summary>表示Test Hub Clients相关的数据和职责。</summary>
    /// <summary>验证Test Hub Clients对应的测试场景及约束。</summary>
    private sealed class TestHubClients(IClientProxy proxy) : IHubClients
    {
        /// <summary>获取或设置LastGroup的当前值。</summary>
        public string? LastGroup { get; private set; }

        /// <summary>获取或设置All的当前值。</summary>
        public IClientProxy All => proxy;
        /// <summary>执行All Except的具体处理。</summary>
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => proxy;
        /// <summary>执行Client的具体处理。</summary>
        public IClientProxy Client(string connectionId) => proxy;
        /// <summary>执行Clients的具体处理。</summary>
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => proxy;
        /// <summary>执行Group的具体处理。</summary>
        public IClientProxy Group(string groupName)
        {
            LastGroup = groupName;
            // proxy：保存proxy值。
            return proxy;
        }

        /// <summary>执行Group Except的具体处理。</summary>
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => proxy;
        /// <summary>执行Groups的具体处理。</summary>
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => proxy;
        /// <summary>在请求管道中启用r。</summary>
        public IClientProxy User(string userId) => proxy;
        /// <summary>在请求管道中启用rs。</summary>
        public IClientProxy Users(IReadOnlyList<string> userIds) => proxy;
        /// <summary>获取或设置Others的当前值。</summary>
        public IClientProxy Others => proxy;
        /// <summary>执行Others In Group的具体处理。</summary>
        public IClientProxy OthersInGroup(string groupName) => proxy;
    }

    /// <summary>表示Test Client Proxy相关的数据和职责。</summary>
    private sealed class TestClientProxy : IClientProxy
    {
        /// <summary>发送Core并处理远端响应。</summary>
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    /// <summary>记录推送目标与令牌，并可模拟推送失败。</summary>
    private sealed class RecordingClientProxy : IClientProxy
    {
        /// <summary>获取或设置Failure的当前值。</summary>
        public Exception? Failure { get; init; }

        /// <summary>获取或设置LastMethod的当前值。</summary>
        public string? LastMethod { get; private set; }

        /// <summary>获取或设置LastArgs的当前值。</summary>
        public object?[]? LastArgs { get; private set; }

        /// <summary>获取或设置LastToken的当前值。</summary>
        public CancellationToken LastToken { get; private set; }

        /// <summary>发送Core并处理远端响应。</summary>
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            LastMethod = method;
            LastArgs = args;
            LastToken = cancellationToken;
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }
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
