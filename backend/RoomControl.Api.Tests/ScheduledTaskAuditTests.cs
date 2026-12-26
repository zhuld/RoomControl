using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证定时任务后台执行按每条下发指令写入操作记录，并保留逐教室执行记录。</summary>
public sealed class ScheduledControlJobTests
{
    /// <summary>保存用于Scheduled At Utc的类型级状态。</summary>
    private static readonly DateTimeOffset ScheduledAtUtc = new(2026, 11, 24, 8, 30, 0, TimeSpan.Zero);

    /// <summary>执行执行Writes Execution And Command Audit Record处理。</summary>
    [Fact]
    public async Task ExecuteWritesExecutionAndCommandAuditRecord()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(ScheduleKind.Weekly, ScheduledAtUtc, targetCount: 1);
        // job：保存job值。
        var job = CreateJob(harness);

        await job.Execute(new FakeJobExecutionContext(harness.Targets[0].ScheduleId, ScheduledAtUtc));

        Assert.Equal(new[] { harness.Targets[0].MappingId }, harness.Sender.MappingIds);

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await harness.ContextFactory.CreateDbContextAsync();
        // execution：保存execution值。
        var execution = Assert.Single(await db.ScheduleExecutions.ToListAsync());
        Assert.Equal("Succeeded", execution.Status);

        // log：保存log值。
        var log = Assert.Single(await db.AuditLogs.ToListAsync());
        Assert.Equal(AuditLogCategories.Schedule, log.Category);
        Assert.Equal("自动执行定时任务 Join 7", log.Action);
        Assert.Equal("系统", log.Actor);
        Assert.Equal(StatusCodes.Status202Accepted, log.StatusCode);
        Assert.Equal("教室「A101」· 控制点「上课」· 定时任务「一键上课」", log.Target);
    }

    /// <summary>执行执行Honors Scheduler Cancellation Token处理。</summary>
    [Fact]
    public async Task ExecuteHonorsSchedulerCancellationToken()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(ScheduleKind.Weekly, ScheduledAtUtc, targetCount: 1);
        // cancellation：保存cancellation值。
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        // job：保存job值。
        var job = CreateJob(harness);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            job.Execute(new FakeJobExecutionContext(harness.Targets[0].ScheduleId, ScheduledAtUtc), cancellation.Token).AsTask());
        Assert.Empty(harness.Sender.MappingIds);
    }

    /// <summary>执行Group Execution Writes One Audit Record Per Target的具体处理。</summary>
    [Fact]
    public async Task GroupExecutionWritesOneAuditRecordPerTarget()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(ScheduleKind.Weekly, ScheduledAtUtc, targetCount: 2);
        // job：保存job值。
        var job = CreateJob(harness);

        // target：当前循环迭代出的元素。
        foreach (var target in harness.Targets)
        {
            await job.Execute(new FakeJobExecutionContext(target.ScheduleId, ScheduledAtUtc));
        }

        Assert.Equal(2, harness.Sender.MappingIds.Count);

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await harness.ContextFactory.CreateDbContextAsync();
        Assert.Equal(2, await db.ScheduleExecutions.CountAsync());

        // logs：保存logs值。
        var logs = await db.AuditLogs.ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, log =>
        {
            Assert.Equal(AuditLogCategories.Schedule, log.Category);
            Assert.Equal("自动执行定时任务 Join 7", log.Action);
            Assert.Equal("系统", log.Actor);
            Assert.Equal(StatusCodes.Status202Accepted, log.StatusCode);
        });
        Assert.Equal(
            new[]
            {
                "教室「A101」· 控制点「上课」· 定时任务「一键上课」",
                "教室「A102」· 控制点「上课」· 定时任务「一键上课」"
            },
            logs.Select(log => log.Target).OrderBy(target => target, StringComparer.Ordinal).ToArray());
    }

    /// <summary>执行Failed Execute Still Writes Command Audit Record For Every Target的具体处理。</summary>
    [Fact]
    public async Task FailedExecuteStillWritesCommandAuditRecordForEveryTarget()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync(ScheduleKind.Weekly, ScheduledAtUtc, targetCount: 2);
        harness.Sender.Failing.Add(harness.Targets[0].MappingId);
        // job：保存job值。
        var job = CreateJob(harness);

        // target：当前循环迭代出的元素。
        foreach (var target in harness.Targets)
        {
            await job.Execute(new FakeJobExecutionContext(target.ScheduleId, ScheduledAtUtc));
        }

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await harness.ContextFactory.CreateDbContextAsync();
        // failed：保存failed值。
        var failed = await db.ScheduleExecutions.SingleAsync(
            item => item.ScheduleId == harness.Targets[0].ScheduleId);
        Assert.Equal("Failed", failed.Status);
        Assert.Equal("中控离线", failed.Error);

        // logs：保存logs值。
        var logs = await db.AuditLogs.ToListAsync();
        Assert.Equal(2, logs.Count);
        // failedLog：保存failed Log值。
        var failedLog = logs.Single(log => log.Target.Contains("A101", StringComparison.Ordinal));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, failedLog.StatusCode);
        // succeededLog：保存succeeded Log值。
        var succeededLog = logs.Single(log => log.Target.Contains("A102", StringComparison.Ordinal));
        Assert.Equal(StatusCodes.Status202Accepted, succeededLog.StatusCode);
    }

    /// <summary>创建Job。</summary>
    private static ScheduledControlJob CreateJob(Harness harness) =>
        new(
            harness.ContextFactory,
            harness.Sender,
            new AuditLogWriter(harness.ContextFactory, TimeProvider.System),
            SiteTimeZone.ForTimeZone(TimeZoneInfo.Local),
            NullLogger<ScheduledControlJob>.Instance);

    /// <summary>表示Harness相关的数据和职责。</summary>
    private sealed class Harness : IAsyncDisposable
    {
        /// <summary>保存所属实例的connection状态。</summary>
        private readonly SqliteConnection _connection;

        /// <summary>执行Harness的具体处理。</summary>
        private Harness(
            SqliteConnection connection,
            IDbContextFactory<ControlDbContext> contextFactory,
            IReadOnlyList<(Guid ScheduleId, Guid MappingId)> targets)
        {
            _connection = connection;
            ContextFactory = contextFactory;
            Targets = targets;
        }

        /// <summary>获取或设置ContextFactory的当前值。</summary>
        public IDbContextFactory<ControlDbContext> ContextFactory { get; }

        /// <summary>获取或设置Sender的当前值。</summary>
        public FakeSender Sender { get; } = new();

        public IReadOnlyList<(Guid ScheduleId, Guid MappingId)> Targets { get; }

        /// <summary>创建Create。</summary>
        public static async Task<Harness> CreateAsync(
            ScheduleKind kind,
            DateTimeOffset runAtUtc,
            int targetCount)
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
            // groupId：group Id唯一标识。
            var groupId = Guid.NewGuid();
            // targets：保存targets值。
            var targets = new List<(Guid, Guid)>();

            await using (var db = await contextFactory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                // index：循环使用的局部状态或迭代变量。
                for (var index = 0; index < targetCount; index++)
                {
                    // room：新创建的 当前关联的教室。
                    var room = new Room { Name = $"A10{index + 1}" };
                    // controller：新创建的 当前控制器对象。
                    var controller = new Controller
                    {
                        Room = room,
                        Name = $"{room.Name}-CIP",
                        Host = "localhost"
                    };
                    room.Controller = controller;
                    // mapping：保存mapping值。
                    var mapping = new JoinMapping
                    {
                        Controller = controller,
                        Name = "上课",
                        Kind = JoinKind.Digital,
                        SendJoinNumber = 7,
                        StateJoinNumber = 2
                    };
                    controller.JoinMappings.Add(mapping);
                    db.Rooms.Add(room);
                    // schedule：新创建的 当前计划或计划项。
                    var schedule = new ControlSchedule
                    {
                        GroupId = groupId,
                        JoinMapping = mapping,
                        JoinMappingId = mapping.Id,
                        RoomName = room.Name,
                        JoinName = mapping.Name,
                        Name = "一键上课",
                        Kind = kind,
                        Enabled = true,
                        RunAtUtc = kind == ScheduleKind.Once ? runAtUtc : null,
                        WeekdayMask = kind == ScheduleKind.Weekly ? 127 : 0,
                        LocalTime = kind == ScheduleKind.Weekly ? new TimeSpan(8, 30, 0) : TimeSpan.Zero,
                        NextRunAtUtc = runAtUtc
                    };
                    db.Schedules.Add(schedule);
                    targets.Add((schedule.Id, mapping.Id));
                }

                await db.SaveChangesAsync();
            }

            return new Harness(connection, contextFactory, targets);
        }

        /// <summary>释放Dispose。</summary>
        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
    }

    /// <summary>表示Fake Sender相关的数据和职责。</summary>
    private sealed class FakeSender : IControlCommandSender
    {
        /// <summary>获取或设置MappingIds的当前值。</summary>
        public List<Guid> MappingIds { get; } = [];

        /// <summary>获取或设置Failing的当前值。</summary>
        public HashSet<Guid> Failing { get; } = [];

        /// <summary>发送Digital Pulse并处理远端响应。</summary>
        public Task SendDigitalPulseAsync(
            Guid mappingId,
            bool enforceEnableJoin,
            CancellationToken cancellationToken)
        {
            MappingIds.Add(mappingId);
            if (Failing.Contains(mappingId))
            {
                throw new ControllerUnavailableException("中控离线");
            }

            return Task.CompletedTask;
        }
/// <summary>验证Missed One Time Schedule Tests相关行为及约束。</summary>
    }

    /// <summary>表示Fake Job Execution Context相关的数据和职责。</summary>
    /// <summary>执行Fake Job Execution Context的具体处理。</summary>
    private sealed class FakeJobExecutionContext(
        Guid scheduleId,
        DateTimeOffset scheduledFireTimeUtc) : IJobExecutionContext
    {
        /// <summary>保存所属实例的data Map状态。</summary>
        private readonly JobDataMap _dataMap = CreateDataMap(scheduleId);

        /// <summary>获取或设置MergedJobDataMap的当前值。</summary>
        public JobDataMap MergedJobDataMap => _dataMap;

        /// <summary>获取或设置ScheduledFireTimeUtc的当前值。</summary>
        public DateTimeOffset? ScheduledFireTimeUtc => scheduledFireTimeUtc;

        /// <summary>获取或设置CancellationToken的当前值。</summary>
        public CancellationToken CancellationToken => CancellationToken.None;

        /// <summary>获取或设置Scheduler的当前值。</summary>
        public IScheduler Scheduler => throw new NotSupportedException();

        /// <summary>获取或设置JobDetail的当前值。</summary>
        public IJobDetail JobDetail => throw new NotSupportedException();

        /// <summary>获取或设置JobInstance的当前值。</summary>
        public IJob JobInstance => throw new NotSupportedException();

        /// <summary>获取或设置Trigger的当前值。</summary>
        public ITrigger Trigger => throw new NotSupportedException();

        /// <summary>获取或设置Calendar的当前值。</summary>
        public ICalendar? Calendar => throw new NotSupportedException();

        /// <summary>获取或设置Recovering的当前值。</summary>
        public bool Recovering => throw new NotSupportedException();

        /// <summary>获取或设置RecoveringTriggerKey的当前值。</summary>
        public TriggerKey RecoveringTriggerKey => throw new NotSupportedException();

        /// <summary>获取或设置RefireCount的当前值。</summary>
        public int RefireCount => throw new NotSupportedException();

        /// <summary>获取或设置RetryAttempt的当前值。</summary>
        public int RetryAttempt => 0;

        /// <summary>获取或设置FireTimeUtc的当前值。</summary>
        public DateTimeOffset FireTimeUtc => throw new NotSupportedException();

        /// <summary>获取或设置PreviousFireTimeUtc的当前值。</summary>
        public DateTimeOffset? PreviousFireTimeUtc => throw new NotSupportedException();

        /// <summary>获取或设置NextFireTimeUtc的当前值。</summary>
        public DateTimeOffset? NextFireTimeUtc => throw new NotSupportedException();

        /// <summary>获取或设置FireInstanceId的当前值。</summary>
        public string FireInstanceId => throw new NotSupportedException();

        /// <summary>获取或设置Result的当前值。</summary>
        public object? Result { get; set; }

        /// <summary>获取或设置JobRunTime的当前值。</summary>
        public TimeSpan JobRunTime => throw new NotSupportedException();

        /// <summary>执行Put的具体处理。</summary>
        public void Put(object key, object objectValue) => throw new NotSupportedException();

        /// <summary>获取Get。</summary>
        public object? Get(object key) => throw new NotSupportedException();

        /// <summary>创建Data Map。</summary>
        private static JobDataMap CreateDataMap(Guid scheduleId)
        {
            // map：保存map值。
            var map = new JobDataMap();
            map["scheduleId"] = scheduleId.ToString();
            // map：保存map值。
            return map;
/// <summary>验证Missed One Time Schedule Tests相关行为及约束。</summary>
        }
    }
}

/// <summary>验证停机期间到期的一次性任务在恢复时按任务组写入一条操作记录。</summary>
/// <summary>验证Missed One Time Schedule Tests对应的测试场景及约束。</summary>
[Collection(QuartzCollection.Name)]
public sealed class MissedOneTimeScheduleTests(QuartzSchedulerFixture quartz)
{
    /// <summary>执行Restore Records Missed Group In Single Audit Log的具体处理。</summary>
    [Fact]
    public async Task RestoreRecordsMissedGroupInSingleAuditLog()
    {
        // connection：新创建的 已建立或待关闭的连接。
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // services：保存services值。
        var services = new ServiceCollection();
        services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connection));
        // provider：保存provider值。
        using var provider = services.BuildServiceProvider();
        // contextFactory：保存context Factory值。
        var contextFactory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        // groupId：group Id唯一标识。
        var groupId = Guid.NewGuid();

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // roomName：当前循环迭代出的元素。
            foreach (var roomName in new[] { "A101", "A102" })
            {
                // room：新创建的 当前关联的教室。
                var room = new Room { Name = roomName };
                // controller：新创建的 当前控制器对象。
                var controller = new Controller
                {
                    Room = room,
                    Name = $"{roomName}-CIP",
                    Host = "localhost"
                };
                room.Controller = controller;
                // mapping：保存mapping值。
                var mapping = new JoinMapping
                {
                    Controller = controller,
                    Name = "上课",
                    Kind = JoinKind.Digital,
                    SendJoinNumber = 1,
                    StateJoinNumber = 2
                };
                controller.JoinMappings.Add(mapping);
                db.Rooms.Add(room);
                db.Schedules.Add(new ControlSchedule
                {
                    GroupId = groupId,
                    JoinMapping = mapping,
                    JoinMappingId = mapping.Id,
                    RoomName = room.Name,
                    JoinName = mapping.Name,
                    Name = "一次性上课",
                    Kind = ScheduleKind.Once,
                    Enabled = true,
                    RunAtUtc = DateTimeOffset.UtcNow.AddMinutes(-30)
                });
            }

            await db.SaveChangesAsync();
        }

        await quartz.CreateService(contextFactory).RestoreAsync(CancellationToken.None);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            Assert.Equal(2, await db.ScheduleExecutions.CountAsync());
            Assert.All(await db.ScheduleExecutions.ToListAsync(), execution =>
                Assert.Equal("Failed", execution.Status));

            // log：保存log值。
            var log = Assert.Single(await db.AuditLogs.ToListAsync());
            Assert.Equal(AuditLogCategories.Schedule, log.Category);
            Assert.Equal(ScheduleAudit.MissedAction, log.Action);
            Assert.Equal("系统", log.Actor);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, log.StatusCode);
            Assert.Equal("教室「A101」等 2 间 · 定时任务「一次性上课」", log.Target);
        }
    }
}

/// <summary>创建并配置Test Context Factory所需的实例。</summary>
/// <summary>验证Test Context Factory对应的测试场景及约束。</summary>
internal sealed class TestContextFactory(DbContextOptions<ControlDbContext> options)
    : IDbContextFactory<ControlDbContext>
{
    /// <summary>创建Db Context。</summary>
    public ControlDbContext CreateDbContext() => new(options);

    /// <summary>创建Db Context。</summary>
    public Task<ControlDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CreateDbContext());
}
