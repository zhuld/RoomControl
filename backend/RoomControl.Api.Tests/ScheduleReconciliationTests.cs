using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Tests;

/// <summary>验证Schedule Reconciliation Tests相关行为及约束。</summary>
/// <summary>验证Schedule Reconciliation Tests对应的测试场景及约束。</summary>
/// <summary>验证Schedule Reconciliation Tests相关行为及约束。</summary>
/// <summary>验证Schedule Reconciliation Tests对应的测试场景及约束。</summary>
[Collection(QuartzCollection.Name)]
public sealed class ScheduleReconciliationTests(QuartzSchedulerFixture quartz)
{
    /// <summary>执行Reconcile_Restores Missing Quartz Job From Database的具体处理。</summary>
    [Fact]
    public async Task Reconcile_RestoresMissingQuartzJobFromDatabase()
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
        // mappingId：mapping Id唯一标识。
        Guid mappingId;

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
                Name = "开机",
                Kind = JoinKind.Digital,
                SendJoinNumber = 1,
                StateJoinNumber = 2
            });
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            mappingId = await db.JoinMappings.Select(item => item.Id).SingleAsync();
        }

        // service：本次调用的业务服务。
        var service = quartz.CreateService(contextFactory);
        // schedules：保存schedules值。
        var schedules = await service.CreateGroupAsync(
            [mappingId],
            "明日开机",
            ScheduleKind.Once,
            DateTimeOffset.UtcNow.AddDays(1),
            0,
            TimeSpan.Zero,
            CancellationToken.None);
        // schedule：当前计划或计划项。
        var schedule = Assert.Single(schedules);
        // scheduler：保存scheduler值。
        var scheduler = await quartz.SchedulerFactory.GetScheduler();
        // jobKey：保存键值。
        var jobKey = new JobKey(schedule.Id.ToString());
        await scheduler.DeleteJob(jobKey);

        Assert.Equal(1, await service.ReconcileAsync(CancellationToken.None));
        Assert.NotNull(await scheduler.GetJobDetail(jobKey));
        Assert.Equal(0, await service.ReconcileAsync(CancellationToken.None));

        await scheduler.DeleteJob(jobKey);
        // blockingJob：保存blocking Job值。
        var blockingJob = JobBuilder.Create<BlockingJob>().WithIdentity(jobKey).StoreDurably().Build();
        // trigger：保存trigger值。
        var trigger = TriggerBuilder.Create().ForJob(blockingJob).StartNow().Build();
        await scheduler.ScheduleJob(blockingJob, trigger);
        try
        {
            await scheduler.Start();
            await BlockingJob.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, await service.ReconcileAsync(CancellationToken.None));
            Assert.Equal(typeof(BlockingJob), (await scheduler.GetJobDetail(jobKey))?.JobType);
        }
        finally
        {
            BlockingJob.Release.TrySetResult();
            await BlockingJob.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await scheduler.Standby();
        }

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // persisted：保存persisted值。
            var persisted = await db.Schedules.SingleAsync(item => item.Id == schedule.Id);
            db.Schedules.Remove(persisted);
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await service.ReconcileAsync(CancellationToken.None));
        Assert.Null(await scheduler.GetJobDetail(jobKey));
    }

    /// <summary>执行Blocking Job的定时或后台任务。</summary>
    public sealed class BlockingJob : IJob
    {
        /// <summary>获取或设置Started的当前值。</summary>
        public static TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>获取或设置Release的当前值。</summary>
        public static TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>获取或设置Finished的当前值。</summary>
        public static TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>执行执行Execute处理。</summary>
        public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            Finished.TrySetResult();
        }
    }
}
