using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Tests;

[Collection(QuartzCollection.Name)]
public sealed class ScheduleReconciliationTests(QuartzSchedulerFixture quartz)
{
    [Fact]
    public async Task Reconcile_RestoresMissingQuartzJobFromDatabase()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<ControlDbContext>(options => options.UseSqlite(connection));
        using var provider = services.BuildServiceProvider();
        var contextFactory = provider.GetRequiredService<IDbContextFactory<ControlDbContext>>();
        Guid mappingId;

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var room = new Room { Name = "A101" };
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

        var service = quartz.CreateService(contextFactory);
        var schedules = await service.CreateGroupAsync(
            [mappingId],
            "明日开机",
            ScheduleKind.Once,
            DateTimeOffset.UtcNow.AddDays(1),
            0,
            TimeSpan.Zero,
            CancellationToken.None);
        var schedule = Assert.Single(schedules);
        var scheduler = await quartz.SchedulerFactory.GetScheduler();
        var jobKey = new JobKey(schedule.Id.ToString());
        await scheduler.DeleteJob(jobKey);

        Assert.Equal(1, await service.ReconcileAsync(CancellationToken.None));
        Assert.NotNull(await scheduler.GetJobDetail(jobKey));
        Assert.Equal(0, await service.ReconcileAsync(CancellationToken.None));

        await scheduler.DeleteJob(jobKey);
        var blockingJob = JobBuilder.Create<BlockingJob>().WithIdentity(jobKey).StoreDurably().Build();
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
            var persisted = await db.Schedules.SingleAsync(item => item.Id == schedule.Id);
            db.Schedules.Remove(persisted);
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await service.ReconcileAsync(CancellationToken.None));
        Assert.Null(await scheduler.GetJobDetail(jobKey));
    }

    public sealed class BlockingJob : IJob
    {
        public static TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            Finished.TrySetResult();
        }
    }
}
