using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证手动任务的目标维护、批量下发结果与控制点删除后的清理。</summary>
public sealed class ManualTaskTests
{
    /// <summary>执行Creating Task Requires The Same Control Point Name的具体处理。</summary>
    [Fact]
    public async Task CreatingTaskRequiresTheSameControlPointName()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();

        // exception：捕获并用于诊断的异常对象。
        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.CreateAsync(
                [harness.MappingIds[0], harness.MappingIds[2]],
                "混合任务",
                true,
                CancellationToken.None));

        Assert.Contains("同名控制点", exception.Message);
    }

    /// <summary>执行Stale Task Version Is Rejected的具体处理。</summary>
    [Fact]
    public async Task StaleTaskVersionIsRejected()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();
        // created：保存created值。
        var created = await harness.Service.CreateAsync(
            [harness.MappingIds[0]],
            "一键上课",
            true,
            CancellationToken.None);

        // conflict：保存conflict值。
        var conflict = await Assert.ThrowsAsync<ConflictException>(() =>
            harness.Service.UpdateAsync(
                created.Id,
                [harness.MappingIds[0]],
                "一键上课（旧版本）",
                true,
                created.Version + 1,
                CancellationToken.None));
        Assert.Contains("刷新", conflict.Message);

        // updated：保存updated值。
        var updated = await harness.Service.UpdateAsync(
            created.Id,
            [harness.MappingIds[0]],
            "一键上课（新版本）",
            true,
            created.Version,
            CancellationToken.None);
        Assert.True(updated.Version > created.Version);
    }

    /// <summary>执行Updating Task Replaces Targets And Keeps Definition的具体处理。</summary>
    [Fact]
    public async Task UpdatingTaskReplacesTargetsAndKeepsDefinition()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();

        // created：保存created值。
        var created = await harness.Service.CreateAsync(
            [harness.MappingIds[0], harness.MappingIds[1]],
            "一键上课",
            true,
            CancellationToken.None);

        Assert.Equal(2, created.Targets.Count);
        Assert.Equal("上课", created.JoinName);
        Assert.True(created.ConfirmBeforeRun);

        // updated：保存updated值。
        var updated = await harness.Service.UpdateAsync(
            created.Id,
            [harness.MappingIds[1]],
            "一键上课（已调整）",
            false,
            CancellationToken.None);

        Assert.Single(updated.Targets);
        Assert.Equal("一键上课（已调整）", updated.Name);
        Assert.False(updated.ConfirmBeforeRun);

        await using (var db = await harness.ContextFactory.CreateDbContextAsync())
        {
            Assert.Equal(1, await db.ManualTaskTargets.CountAsync());
        }

        await harness.Service.DeleteAsync(created.Id, CancellationToken.None);

        await using (var db = await harness.ContextFactory.CreateDbContextAsync())
        {
            Assert.False(await db.ManualTasks.AnyAsync());
            Assert.False(await db.ManualTaskTargets.AnyAsync());
        }
    }

    /// <summary>执行Task Names Must Be Unique When Creating And Updating的具体处理。</summary>
    [Fact]
    public async Task TaskNamesMustBeUniqueWhenCreatingAndUpdating()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();
        // first：保存first值。
        var first = await harness.Service.CreateAsync(
            [harness.MappingIds[0]],
            "一键上课",
            true,
            CancellationToken.None);
        // second：保存second值。
        var second = await harness.Service.CreateAsync(
            [harness.MappingIds[1]],
            "一键下课",
            true,
            CancellationToken.None);

        // duplicate：保存duplicate值。
        var duplicate = await Assert.ThrowsAsync<ConflictException>(() =>
            harness.Service.CreateAsync(
                [harness.MappingIds[2]],
                " 一键上课 ",
                false,
                CancellationToken.None));
        Assert.Contains("已存在", duplicate.Message);

        // renameConflict：保存rename Conflict值。
        var renameConflict = await Assert.ThrowsAsync<ConflictException>(() =>
            harness.Service.UpdateAsync(
                second.Id,
                [harness.MappingIds[1]],
                "一键上课",
                true,
                CancellationToken.None));
        Assert.Contains("已存在", renameConflict.Message);

        // 保存时沿用自身名称不受唯一性限制。
        var updated = await harness.Service.UpdateAsync(
            first.Id,
            [harness.MappingIds[0]],
            "一键上课",
            false,
            CancellationToken.None);
        Assert.Equal("一键上课", updated.Name);

        // tasks：保存tasks值。
        var tasks = await harness.Service.GetAllAsync(CancellationToken.None);
        Assert.Equal(2, tasks.Count);
    }

    /// <summary>运行Sends Pulse To Every Target And Stores Execution Summary。</summary>
    [Fact]
    public async Task RunSendsPulseToEveryTargetAndStoresExecutionSummary()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();
        // task：异步操作返回的 当前待执行或正在执行的任务。
        var task = await harness.Service.CreateAsync(
            [harness.MappingIds[0], harness.MappingIds[1]],
            "一键上课",
            false,
            CancellationToken.None);

        // result：异步操作返回的 本次操作产生的结果。
        var result = await harness.Service.RunAsync(task.Id, "operator1", CancellationToken.None);

        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(2, harness.Sender.MappingIds.Count);
        Assert.All(harness.Sender.MappingIds, id => Assert.Contains(id, harness.MappingIds));

        // executions：保存executions值。
        var executions = await harness.Service.GetExecutionsAsync(task.Id, CancellationToken.None);
        // execution：保存execution值。
        var execution = Assert.Single(executions);
        Assert.Equal("Succeeded", execution.Status);
        Assert.Equal(2, execution.SucceededCount);
        Assert.Null(execution.Error);

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await harness.ContextFactory.CreateDbContextAsync();
        // logs：保存logs值。
        var logs = await db.AuditLogs.ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, log =>
        {
            Assert.Equal(AuditLogCategories.Control, log.Category);
            Assert.Equal("执行手动任务 Join 1", log.Action);
            Assert.Equal("operator1", log.Actor);
            Assert.Equal(202, log.StatusCode);
            Assert.Contains("手动任务「一键上课」", log.Target, StringComparison.Ordinal);
        });
        Assert.Equal(
            new[]
            {
                "教室「A101」· 控制点「上课」· 手动任务「一键上课」",
                "教室「A102」· 控制点「上课」· 手动任务「一键上课」"
            },
            logs.Select(log => log.Target).OrderBy(target => target, StringComparer.Ordinal).ToArray());
    }

    /// <summary>运行Records Partial Failure With Room And Reason。</summary>
    [Fact]
    public async Task RunRecordsPartialFailureWithRoomAndReason()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();
        // task：异步操作返回的 当前待执行或正在执行的任务。
        var task = await harness.Service.CreateAsync(
            [harness.MappingIds[0], harness.MappingIds[1]],
            "一键上课",
            false,
            CancellationToken.None);
        harness.Sender.Failing.Add(harness.MappingIds[0]);

        // result：异步操作返回的 本次操作产生的结果。
        var result = await harness.Service.RunAsync(task.Id, "operator1", CancellationToken.None);

        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Contains(result.Targets, target => target.Status == "Failed" && target.Error == "中控离线");

        // executions：保存executions值。
        var executions = await harness.Service.GetExecutionsAsync(task.Id, CancellationToken.None);
        // execution：保存execution值。
        var execution = Assert.Single(executions);
        Assert.Equal("Partial", execution.Status);
        Assert.Contains("中控离线", execution.Error);

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await harness.ContextFactory.CreateDbContextAsync();
        // logs：保存logs值。
        var logs = await db.AuditLogs.ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.Equal(
            503,
            logs.Single(log => log.Target.Contains("A101", StringComparison.Ordinal)).StatusCode);
        Assert.Equal(
            202,
            logs.Single(log => log.Target.Contains("A102", StringComparison.Ordinal)).StatusCode);
    }

    /// <summary>执行Deleting Join Mapping Removes Target And Deletes Empty Task的具体处理。</summary>
    [Fact]
    public async Task DeletingJoinMappingRemovesTargetAndDeletesEmptyTask()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();
        // task：异步操作返回的 当前待执行或正在执行的任务。
        var task = await harness.Service.CreateAsync(
            [harness.MappingIds[0]],
            "一键上课",
            true,
            CancellationToken.None);

        await harness.Service.DeleteForJoinMappingAsync(harness.MappingIds[0], CancellationToken.None);

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await harness.ContextFactory.CreateDbContextAsync();
        Assert.False(await db.ManualTasks.AnyAsync(item => item.Id == task.Id));
        Assert.False(await db.ManualTaskTargets.AnyAsync());
    }

    /// <summary>执行Reordering Tasks Persists Submitted Order的具体处理。</summary>
    [Fact]
    public async Task ReorderingTasksPersistsSubmittedOrder()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();
        // first：保存first值。
        var first = await harness.Service.CreateAsync(
            [harness.MappingIds[0]],
            "一键上课",
            true,
            CancellationToken.None);
        // second：保存second值。
        var second = await harness.Service.CreateAsync(
            [harness.MappingIds[1]],
            "一键下课",
            true,
            CancellationToken.None);

        await harness.Service.ReorderAsync([second.Id, first.Id], CancellationToken.None);

        // tasks：保存tasks值。
        var tasks = await harness.Service.GetAllAsync(CancellationToken.None);
        Assert.Equal(new[] { second.Id, first.Id }, tasks.Select(task => task.Id).ToArray());
        Assert.Equal(new[] { 0, 1 }, tasks.Select(task => task.SortOrder).ToArray());
    }

    /// <summary>执行Reordering Requires Every Task Exactly Once的具体处理。</summary>
    [Fact]
    public async Task ReorderingRequiresEveryTaskExactlyOnce()
    {
        // harness：保存harness值。
        await using var harness = await Harness.CreateAsync();
        // task：异步操作返回的 当前待执行或正在执行的任务。
        var task = await harness.Service.CreateAsync(
            [harness.MappingIds[0]],
            "一键上课",
            true,
            CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.ReorderAsync([], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.ReorderAsync([task.Id, task.Id], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Service.ReorderAsync([task.Id, Guid.NewGuid()], CancellationToken.None));

        // tasks：保存tasks值。
        var tasks = await harness.Service.GetAllAsync(CancellationToken.None);
        Assert.Equal(task.Id, Assert.Single(tasks).Id);
    }

    /// <summary>表示Harness相关的数据和职责。</summary>
    private sealed class Harness : IAsyncDisposable
    {
        /// <summary>保存所属实例的connection状态。</summary>
        private readonly SqliteConnection _connection;

        /// <summary>执行Harness的具体处理。</summary>
        private Harness(
            SqliteConnection connection,
            IDbContextFactory<ControlDbContext> contextFactory,
            FakePulseSender sender,
            Guid[] mappingIds)
        {
            _connection = connection;
            ContextFactory = contextFactory;
            Sender = sender;
            MappingIds = mappingIds;
            Service = new ManualTaskService(
                contextFactory,
                sender,
                new AuditLogWriter(contextFactory, TimeProvider.System),
                NullLogger<ManualTaskService>.Instance);
        }

        /// <summary>获取或设置ContextFactory的当前值。</summary>
        public IDbContextFactory<ControlDbContext> ContextFactory { get; }

        /// <summary>获取或设置Sender的当前值。</summary>
        public FakePulseSender Sender { get; }

        /// <summary>获取或设置Service的当前值。</summary>
        public ManualTaskService Service { get; }

        /// <summary>获取或设置MappingIds的当前值。</summary>
        public Guid[] MappingIds { get; }

        /// <summary>创建Create。</summary>
        public static async Task<Harness> CreateAsync()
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
            // sender：保存sender值。
            var sender = new FakePulseSender();
            // mappingIds：保存mapping Ids值。
            Guid[] mappingIds;

            await using (var db = await contextFactory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                // definitions：保存definitions值。
                var definitions = new[]
                {
                    ("A101", "上课"),
                    ("A102", "上课"),
                    ("A103", "下课")
                };
                foreach (var (roomName, joinName) in definitions)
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
                    controller.JoinMappings.Add(new JoinMapping
                    {
                        Controller = controller,
                        Name = joinName,
                        Kind = JoinKind.Digital,
                        SendJoinNumber = 1,
                        StateJoinNumber = 2
                    });
                    db.Rooms.Add(room);
                }

                await db.SaveChangesAsync();
                mappingIds = await db.JoinMappings
                    .OrderBy(item => item.Controller.Room.Name)
                    .Select(item => item.Id)
                    .ToArrayAsync();
            }

            return new Harness(connection, contextFactory, sender, mappingIds);
        }

        /// <summary>释放Dispose。</summary>
        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
        }
    }

    /// <summary>表示Fake Pulse Sender相关的数据和职责。</summary>
    private sealed class FakePulseSender : IControlCommandSender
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
