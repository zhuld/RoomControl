using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证删除控制点时任务与执行记录一并删除，以及暂停、恢复与删除任务组的行为。</summary>
/// <summary>验证Schedule Delete Tests相关行为及约束。</summary>
/// <summary>验证Schedule Delete Tests对应的测试场景及约束。</summary>
/// <summary>验证Schedule Delete Tests相关行为及约束。</summary>
/// <summary>验证Schedule Delete Tests对应的测试场景及约束。</summary>
[Collection(QuartzCollection.Name)]
public sealed class ScheduleDeleteTests(QuartzSchedulerFixture quartz)
{
    /// <summary>执行Deleting Join Removes Schedule And Executions的具体处理。</summary>
    [Fact]
    public async Task DeletingJoinRemovesScheduleAndExecutions()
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
        // scheduleId：schedule Id唯一标识。
        Guid scheduleId;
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
                Kind = JoinKind.Digital,
                SendJoinNumber = 1,
                StateJoinNumber = 2,
                EnableJoinNumber = 3
            };
            controller.JoinMappings.Add(mapping);

            // schedule：新创建的 当前计划或计划项。
            var schedule = new ControlSchedule
            {
                JoinMapping = mapping,
                JoinMappingId = mapping.Id,
                RoomName = room.Name,
                JoinName = mapping.Name,
                Name = "Turn light on",
                Kind = ScheduleKind.Weekly
            };
            db.Rooms.Add(room);
            db.Schedules.Add(schedule);
            db.ScheduleExecutions.Add(new ScheduleExecution
            {
                Schedule = schedule,
                ScheduledAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                Status = "Succeeded"
            });

            await db.SaveChangesAsync();
            mappingId = mapping.Id;
            scheduleId = schedule.Id;
        }

        // service：本次调用的业务服务。
        var service = quartz.CreateService(contextFactory);
        await service.DeleteForJoinMappingAsync(mappingId, CancellationToken.None);

        Assert.Empty(await service.GetAllAsync(CancellationToken.None));

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            Assert.False(await db.Schedules.AnyAsync(item => item.Id == scheduleId));
            Assert.False(await db.ScheduleExecutions.AnyAsync(item => item.ScheduleId == scheduleId));

            // mapping：保存mapping值。
            var mapping = await db.JoinMappings.SingleAsync(item => item.Id == mappingId);
            db.JoinMappings.Remove(mapping);
            await db.SaveChangesAsync();
        }
    }

    /// <summary>执行Pausing And Resuming Group Toggles Enabled And Next Run的具体处理。</summary>
    [Fact]
    public async Task PausingAndResumingGroupTogglesEnabledAndNextRun()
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
        // created：保存created值。
        var created = await service.CreateGroupAsync(
            [mappingId],
            "工作日开机",
            ScheduleKind.Weekly,
            null,
            0b0011111,
            new TimeSpan(8, 30, 0),
            CancellationToken.None);
        // groupId：group Id唯一标识。
        var groupId = created[0].GroupId!.Value;
        Assert.True(created[0].Enabled);

        await service.SetGroupEnabledAsync(groupId, false, CancellationToken.None);
        // paused：保存paused值。
        var paused = Assert.Single(await service.GetAllAsync(CancellationToken.None));
        Assert.False(paused.Enabled);
        Assert.Null(paused.NextRunAtUtc);

        await service.SetGroupEnabledAsync(groupId, true, CancellationToken.None);
        // resumed：保存resumed值。
        var resumed = Assert.Single(await service.GetAllAsync(CancellationToken.None));
        Assert.True(resumed.Enabled);
        Assert.NotNull(resumed.NextRunAtUtc);

        await service.DeleteGroupAsync(groupId, CancellationToken.None);
        Assert.Empty(await service.GetAllAsync(CancellationToken.None));
    }

    /// <summary>执行Updating Paused Group Keeps It Paused的具体处理。</summary>
    [Fact]
    public async Task UpdatingPausedGroupKeepsItPaused()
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
        // created：保存created值。
        var created = await service.CreateGroupAsync(
            [mappingId],
            "工作日开机",
            ScheduleKind.Weekly,
            null,
            0b0011111,
            new TimeSpan(8, 30, 0),
            CancellationToken.None);
        // groupId：group Id唯一标识。
        var groupId = created[0].GroupId!.Value;
        await service.SetGroupEnabledAsync(groupId, false, CancellationToken.None);

        // updated：保存updated值。
        var updated = await service.UpdateGroupAsync(
            groupId,
            [mappingId],
            "工作日开机（已调整）",
            ScheduleKind.Weekly,
            null,
            0b0011111,
            new TimeSpan(9, 0, 0),
            CancellationToken.None);

        // schedule：当前计划或计划项。
        var schedule = Assert.Single(updated);
        Assert.Equal("工作日开机（已调整）", schedule.Name);
        Assert.False(schedule.Enabled);
        Assert.Null(schedule.NextRunAtUtc);
    }

    /// <summary>执行Resuming Expired One Time Schedule Is Rejected的具体处理。</summary>
    [Fact]
    public async Task ResumingExpiredOneTimeScheduleIsRejected()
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
        Guid groupId;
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
                Name = "开机",
                Kind = JoinKind.Digital,
                SendJoinNumber = 1,
                StateJoinNumber = 2
            };
            controller.JoinMappings.Add(mapping);
            groupId = Guid.NewGuid();
            db.Rooms.Add(room);
            db.Schedules.Add(new ControlSchedule
            {
                GroupId = groupId,
                JoinMapping = mapping,
                JoinMappingId = mapping.Id,
                RoomName = room.Name,
                JoinName = mapping.Name,
                Name = "一次性开机",
                Kind = ScheduleKind.Once,
                Enabled = false,
                RunAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5)
            });
            await db.SaveChangesAsync();
        }

        // service：本次调用的业务服务。
        var service = quartz.CreateService(contextFactory);
        // error：异步操作返回的 本次捕获或需报告的错误。
        var error = await Assert.ThrowsAsync<ConflictException>(
            () => service.SetGroupEnabledAsync(groupId, true, CancellationToken.None));
        Assert.Contains("一次性执行时间已过", error.Message);
    }
}
