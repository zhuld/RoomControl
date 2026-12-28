using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Data;
using RoomControl.Api.Hubs;
using RoomControl.Api.Models;
using RoomControl.Api.Services;
using RoomControl.Gateway;

namespace RoomControl.Api.Tests;

/// <summary>验证使能 Join 只限制手动操作，定时任务不受其影响。</summary>
public sealed class ControllerConnectionServiceTests
{
    /// <summary>执行Pulse_Rejected For Manual Operation When Enable Join Is Low的具体处理。</summary>
    [Fact]
    public async Task Pulse_RejectedForManualOperationWhenEnableJoinIsLow()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();

        // exception：捕获并用于诊断的异常对象。
        var exception = await Assert.ThrowsAsync<ConflictException>(
            () => harness.Service.SendDigitalPulseAsync(harness.MappingId, enforceEnableJoin: true, CancellationToken.None));

        Assert.Contains("使能 Join", exception.Message);
        Assert.Empty(harness.Adapter.Pulses);
    }

    /// <summary>执行Pulse_Allowed For Automation When Enable Join Is Low的具体处理。</summary>
    [Fact]
    public async Task Pulse_AllowedForAutomationWhenEnableJoinIsLow()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();

        await harness.Service.SendDigitalPulseAsync(harness.MappingId, enforceEnableJoin: false, CancellationToken.None);

        Assert.Equal(new[] { 5 }, harness.Adapter.Pulses);
        Assert.Equal(0, harness.Adapter.StateRequestCount);
    }

    /// <summary>执行Pulse_Allowed For Manual Operation When Enable Join Is High的具体处理。</summary>
    [Fact]
    public async Task Pulse_AllowedForManualOperationWhenEnableJoinIsHigh()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(enableHigh: true);

        await harness.Service.SendDigitalPulseAsync(harness.MappingId, enforceEnableJoin: true, CancellationToken.None);

        Assert.Equal(new[] { 5 }, harness.Adapter.Pulses);
    }

    /// <summary>执行Analog Command_Is Sent To Configured Analog Join的具体处理。</summary>
    [Fact]
    public async Task AnalogCommand_IsSentToConfiguredAnalogJoin()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(mappingKind: JoinKind.Analog);

        await harness.Service.SendAnalogAsync(harness.MappingId, 1234, CancellationToken.None);

        Assert.Equal((5, (ushort)1234), Assert.Single(harness.Adapter.AnalogCommands));
    }

    /// <summary>执行Serial Command_Is Sent To Configured Serial Join的具体处理。</summary>
    [Fact]
    public async Task SerialCommand_IsSentToConfiguredSerialJoin()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(mappingKind: JoinKind.Serial);

        await harness.Service.SendSerialAsync(harness.MappingId, "ready", CancellationToken.None);

        Assert.Equal((5, "ready"), Assert.Single(harness.Adapter.SerialCommands));
    }

    /// <summary>连接_Starts Only After Application Started。</summary>
    [Fact]
    public async Task Connect_StartsOnlyAfterApplicationStarted()
    {
        // lifetime：保存lifetime值。
        var lifetime = new TestApplicationLifetime();
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(lifetime: lifetime);

        // 宿主启动完成前不建立中控连接。
        var early = await Task.WhenAny(harness.Adapter.Running, Task.Delay(TimeSpan.FromMilliseconds(300)));
        Assert.NotSame(harness.Adapter.Running, early);

        lifetime.MarkStarted();

        await harness.Adapter.Running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>执行停止Before Application Started_Completes Without Faulting Background Service处理。</summary>
    [Fact]
    public async Task StopBeforeApplicationStarted_CompletesWithoutFaultingBackgroundService()
    {
        // lifetime：保存lifetime值。
        var lifetime = new TestApplicationLifetime();
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(lifetime: lifetime, waitForRunning: false);

        await harness.Service.StopAsync(CancellationToken.None);

        Assert.True(harness.Service.ExecuteTask?.IsCompletedSuccessfully);
        Assert.False(harness.Adapter.Running.IsCompleted);
    }

    /// <summary>连接_Records Start And Connected Events。</summary>
    [Fact]
    public async Task Connect_RecordsStartAndConnectedEvents()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();

        // events：保存events值。
        var events = harness.TrafficMonitor.GetRecent(harness.ControllerId)
            .Where(entry => entry.Direction == ControllerTrafficMonitor.EventDirection)
            .ToList();

        Assert.Contains(events, entry => entry.Summary.StartsWith("开始连接") && entry.Hex.Length == 0);
        Assert.Contains(events, entry => entry.Summary == "已连接");
    }

    /// <summary>连接_Records Timeout When Handshake Times Out。</summary>
    [Fact]
    public async Task Connect_RecordsTimeoutWhenHandshakeTimesOut()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(
            configureAdapter: adapter => adapter.ConnectFailure = new OperationCanceledException(),
            waitForRunning: false);

        // entry：异步操作返回的 集合或映射中的单个条目。
        var entry = await harness.WaitForEventAsync("连接超时");
        Assert.Equal(ControllerTrafficMonitor.EventDirection, entry.Direction);
    }

    /// <summary>连接_Records Disconnect When Running Loop Ends。</summary>
    [Fact]
    public async Task Connect_RecordsDisconnectWhenRunningLoopEnds()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(
            configureAdapter: adapter => adapter.RunCompletes = true);

        // entry：异步操作返回的 集合或映射中的单个条目。
        var entry = await harness.WaitForEventAsync("连接断开");
        Assert.StartsWith("连接断开：", entry.Summary);
    }

    /// <summary>表示Harness相关的数据和职责。</summary>
    private sealed class Harness : IAsyncDisposable
    {
        /// <summary>保存所属实例的connection状态。</summary>
        private readonly SqliteConnection _connection;

        /// <summary>保存所属实例的gateway状态。</summary>
        private readonly InProcessControllerGateway _gateway;

        /// <summary>执行Harness的具体处理。</summary>
        private Harness(
            SqliteConnection connection,
            ControllerConnectionService service,
            InProcessControllerGateway gateway,
            TestAdapters.Adapter adapter,
            ControllerTrafficMonitor trafficMonitor,
            JoinStatePipeline joinStatePipeline,
            Guid controllerId,
            Guid mappingId,
            TestApplicationLifetime lifetime)
        {
            _connection = connection;
            Service = service;
            _gateway = gateway;
            Adapter = adapter;
            TrafficMonitor = trafficMonitor;
            JoinStatePipeline = joinStatePipeline;
            ControllerId = controllerId;
            MappingId = mappingId;
            Lifetime = lifetime;
        }

        /// <summary>获取或设置Service的当前值。</summary>
        public ControllerConnectionService Service { get; }

        /// <summary>获取或设置JoinStatePipeline的当前值。</summary>
        public JoinStatePipeline JoinStatePipeline { get; }

        /// <summary>获取或设置Adapter的当前值。</summary>
        public TestAdapters.Adapter Adapter { get; }

        /// <summary>获取或设置TrafficMonitor的当前值。</summary>
        public ControllerTrafficMonitor TrafficMonitor { get; }

        /// <summary>获取或设置ControllerId的当前值。</summary>
        public Guid ControllerId { get; }

        /// <summary>获取或设置MappingId的当前值。</summary>
        public Guid MappingId { get; }

        /// <summary>获取或设置Lifetime的当前值。</summary>
        public TestApplicationLifetime Lifetime { get; }

        /// <summary>执行Wait For Event的具体处理。</summary>
        public async Task<ControllerTrafficEntry> WaitForEventAsync(string prefix)
        {
            // deadline：保存deadline值。
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                // entry：集合或映射中的单个条目。
                var entry = TrafficMonitor.GetRecent(ControllerId)
                    .FirstOrDefault(item =>
                        item.Direction == ControllerTrafficMonitor.EventDirection &&
                        item.Summary.StartsWith(prefix));
                if (entry is not null)
                {
                    // entry：集合或映射中的单个条目。
                    return entry;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException($"未等到以「{prefix}」开头的通讯记录。");
        }

        /// <summary>创建Create。</summary>
        public static async Task<Harness> CreateAsync(
            // enableHigh：保存enable High值。
            bool enableHigh = false,
            // lifetime：保存lifetime值。
            TestApplicationLifetime? lifetime = null,
            // configureAdapter：保存configure Adapter值。
            Action<TestAdapters.Adapter>? configureAdapter = null,
            // waitForRunning：保存wait For Running值。
            bool waitForRunning = true,
            // mappingKind：保存mapping Kind值。
            JoinKind mappingKind = JoinKind.Digital)
        {
            // connection：新创建的 已建立或待关闭的连接。
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            // options：新创建的 方法或连接使用的配置选项。
            var options = new DbContextOptionsBuilder<ControlDbContext>()
                .UseSqlite(connection)
                .Options;
            // contextFactory：保存context Factory值。
            var contextFactory = new TestContextFactory(options);
            // adapter：保存adapter值。
            var adapter = new TestAdapters.Adapter();
            configureAdapter?.Invoke(adapter);
            // mappingId：mapping Id唯一标识。
            Guid mappingId;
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
                // mapping：保存mapping值。
                var mapping = new JoinMapping
                {
                    Controller = controller,
                    Name = "Main light",
                    Kind = mappingKind,
                    SendJoinNumber = 5,
                    StateJoinNumber = 6,
                    EnableJoinNumber = mappingKind == JoinKind.Digital ? 7 : 0
                };
                controller.JoinMappings.Add(mapping);
                db.Rooms.Add(room);

                await db.SaveChangesAsync();
                mappingId = mapping.Id;
                controllerId = controller.Id;
            }

            // stateStore：保存state Store值。
            var stateStore = new ControllerStateStore(
                contextFactory,
                new TestHubContext(),
                new RoomControlDiagnostics(),
                NullLogger<ControllerStateStore>.Instance);
            // trafficMonitor：保存traffic Monitor值。
            var trafficMonitor = new ControllerTrafficMonitor(
                new TestHubContext(),
                NullLogger<ControllerTrafficMonitor>.Instance);
            // joinStatePipeline：保存join State Pipeline值。
            var joinStatePipeline = new JoinStatePipeline(stateStore, NullLogger<JoinStatePipeline>.Instance);
            await joinStatePipeline.StartAsync(CancellationToken.None);
            lifetime ??= TestApplicationLifetime.Started();
            // gateway：保存gateway值。
            var gateway = new InProcessControllerGateway(
                new TestAdapters.Factory(adapter),
                NullLogger<InProcessControllerGateway>.Instance);
            // service：新创建的 本次调用的业务服务。
            var service = new ControllerConnectionService(
                contextFactory,
                gateway,
                stateStore,
                joinStatePipeline,
                trafficMonitor,
                new RoomControlDiagnostics(),
                lifetime,
                new ControllerConfigNotifier(),
                NullLogger<ControllerConnectionService>.Instance);

            await service.StartAsync(CancellationToken.None);
            // harness：保存harness值。
            var harness = new Harness(
                connection,
                service,
                gateway,
                adapter,
                trafficMonitor,
                joinStatePipeline,
                controllerId,
                mappingId,
                lifetime);
            if (!lifetime.IsStarted || !waitForRunning)
            {
                // 未启动的宿主或预期连接失败的用例自行验证，不在创建阶段等待运行循环。
                return harness;
            }

            try
            {
                // 适配器进入运行循环时连接已注册，此时再发起脉冲请求才代表真实的在线场景。
                await adapter.Running.WaitAsync(TimeSpan.FromSeconds(10));
                if (enableHigh)
                {
                    // 连接建立后使能快照会重置为低电平，只有设备上报才是高电平来源。
                    await using var db = await contextFactory.CreateDbContextAsync();
                    db.JoinSnapshots.Add(new JoinSnapshot
                    {
                        ControllerId = controllerId,
                        Kind = JoinKind.Digital,
                        JoinNumber = 7,
                        DigitalValue = true,
                        LastReportedAtUtc = DateTimeOffset.UtcNow
                    });
                    await db.SaveChangesAsync();
                }
            }
            catch
            {
                await harness.DisposeAsync();
                throw;
            }

            // harness：保存harness值。
            return harness;
        }

        /// <summary>释放Dispose。</summary>
        public async ValueTask DisposeAsync()
        {
            await Service.StopAsync(CancellationToken.None);
            Service.Dispose();
            await _gateway.DisposeAsync();
            await JoinStatePipeline.StopAsync(CancellationToken.None);
            await _connection.DisposeAsync();
        }
    }

    /// <summary>可控的宿主生命周期，用于验证启动完成前不会连接中控。</summary>
    private sealed class TestApplicationLifetime : IHostApplicationLifetime
    {
        /// <summary>保存所属实例的started状态。</summary>
        private readonly CancellationTokenSource _started = new();

        /// <summary>获取或设置IsStarted的当前值。</summary>
        public bool IsStarted => _started.IsCancellationRequested;

        /// <summary>获取或设置ApplicationStarted的当前值。</summary>
        public CancellationToken ApplicationStarted => _started.Token;

        /// <summary>获取或设置ApplicationStopping的当前值。</summary>
        public CancellationToken ApplicationStopping => CancellationToken.None;

        /// <summary>获取或设置ApplicationStopped的当前值。</summary>
        public CancellationToken ApplicationStopped => CancellationToken.None;

        /// <summary>执行Mark Started的具体处理。</summary>
        public void MarkStarted() => _started.Cancel();

        /// <summary>执行停止Application处理。</summary>
        public void StopApplication()
        {
        }

        /// <summary>执行启动ed处理。</summary>
        public static TestApplicationLifetime Started()
        {
            // lifetime：保存lifetime值。
            var lifetime = new TestApplicationLifetime();
            lifetime.MarkStarted();
            // lifetime：保存lifetime值。
            return lifetime;
        }
    }

    /// <summary>表示Test Adapters相关的数据和职责。</summary>
    private static class TestAdapters
    {
        /// <summary>创建并配置Factory所需的实例。</summary>
        /// <summary>执行Factory的具体处理。</summary>
        public sealed class Factory(Adapter adapter) : IControllerAdapterFactory
        {
            /// <summary>创建Create。</summary>
            public IControllerAdapter Create(ControllerEndpoint controller) => adapter;
        }

        /// <summary>表示Adapter相关的数据和职责。</summary>
        public sealed class Adapter : IControllerAdapter
        {
            /// <summary>保存所属实例的running状态。</summary>
            private readonly TaskCompletionSource _running = new(TaskCreationOptions.RunContinuationsAsynchronously);
            /// <summary>保存所属实例的state Request Count状态。</summary>
            private int _stateRequestCount;

            public event Func<AdapterJoinUpdate, Task>? JoinUpdated
            {
                add { }
                remove { }
            }

            public event Func<IReadOnlyCollection<int>, Task>? StateRefreshCompleted
            {
                add { }
                remove { }
            }

            public event Func<AdapterTrafficFrame, Task>? TrafficRecorded
            {
                add { }
                remove { }
            }

            /// <summary>获取或设置Running的当前值。</summary>
            public Task Running => _running.Task;

            /// <summary>获取或设置Pulses的当前值。</summary>
            public ConcurrentQueue<int> Pulses { get; } = new();
            public ConcurrentQueue<(int JoinNumber, ushort Value)> AnalogCommands { get; } = new();
            public ConcurrentQueue<(int JoinNumber, string Value)> SerialCommands { get; } = new();

            /// <summary>获取或设置StateRequestCount的当前值。</summary>
            public int StateRequestCount => Volatile.Read(ref _stateRequestCount);

            /// <summary>模拟握手失败；为 null 时连接立即成功。</summary>
            public Exception? ConnectFailure { get; set; }

            /// <summary>运行循环是否立即结束，用于模拟连接断开。</summary>
            public bool RunCompletes { get; set; }

            /// <summary>连接目标。</summary>
            public Task ConnectAsync(CancellationToken cancellationToken)
            {
                if (ConnectFailure is not null)
                {
                    // ConnectFailure：保存Connect Failure值。
                    throw ConnectFailure;
                }

                return Task.CompletedTask;
            }

            /// <summary>运行目标。</summary>
            public Task RunAsync(CancellationToken cancellationToken)
            {
                _running.TrySetResult();
                return RunCompletes
                    ? Task.CompletedTask
                    : Task.Delay(Timeout.Infinite, cancellationToken);
            }

            /// <summary>发送Digital Pulse并处理远端响应。</summary>
            public Task SendDigitalPulseAsync(int joinNumber, CancellationToken cancellationToken)
            {
                Pulses.Enqueue(joinNumber);
                return Task.CompletedTask;
            }

            /// <summary>发送Analog并处理远端响应。</summary>
            public Task SendAnalogAsync(int joinNumber, ushort value, CancellationToken cancellationToken)
            {
                AnalogCommands.Enqueue((joinNumber, value));
                return Task.CompletedTask;
            }

            /// <summary>发送Serial并处理远端响应。</summary>
            public Task SendSerialAsync(int joinNumber, string value, CancellationToken cancellationToken)
            {
                SerialCommands.Enqueue((joinNumber, value));
                return Task.CompletedTask;
            }

            /// <summary>执行Request State的具体处理。</summary>
            public Task RequestStateAsync(CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _stateRequestCount);
                return Task.CompletedTask;
            }

            /// <summary>释放Dispose。</summary>
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
        /// <summary>保存用于Proxy的类型级状态。</summary>
        private static readonly IClientProxy Proxy = new TestClientProxy();

        /// <summary>获取或设置All的当前值。</summary>
        public IClientProxy All => Proxy;
        /// <summary>执行All Except的具体处理。</summary>
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
        /// <summary>执行Client的具体处理。</summary>
        public IClientProxy Client(string connectionId) => Proxy;
        /// <summary>执行Clients的具体处理。</summary>
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
        /// <summary>执行Group的具体处理。</summary>
        public IClientProxy Group(string groupName) => Proxy;
        /// <summary>执行Group Except的具体处理。</summary>
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
        /// <summary>执行Groups的具体处理。</summary>
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
        /// <summary>在请求管道中启用r。</summary>
        public IClientProxy User(string userId) => Proxy;
        /// <summary>在请求管道中启用rs。</summary>
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
        /// <summary>获取或设置Others的当前值。</summary>
        public IClientProxy Others => Proxy;
        /// <summary>执行Others In Group的具体处理。</summary>
        public IClientProxy OthersInGroup(string groupName) => Proxy;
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
