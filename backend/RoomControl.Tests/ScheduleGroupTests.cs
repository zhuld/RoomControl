using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证多教室计划任务的创建、修改，以及目标减少后的删除行为。</summary>
/// <summary>验证Schedule Group Tests相关行为及约束。</summary>
/// <summary>验证Schedule Group Tests对应的测试场景及约束。</summary>
/// <summary>验证Schedule Group Tests相关行为及约束。</summary>
/// <summary>验证Schedule Group Tests对应的测试场景及约束。</summary>
[Collection(QuartzCollection.Name)]
public sealed class ScheduleGroupTests(QuartzSchedulerFixture quartz)
{
    /// <summary>执行Creating And Updating Group Keeps One Target Per Room的具体处理。</summary>
    [Fact]
    public async Task CreatingAndUpdatingGroupKeepsOneTargetPerRoom()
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
        // firstMappingId：first Mapping Id唯一标识。
        Guid firstMappingId;
        // secondMappingId：second Mapping Id唯一标识。
        Guid secondMappingId;
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // roomName：当前循环迭代出的元素。
            foreach (var roomName in new[] { "A101", "A102" })
            {
                // room：新创建的 当前关联的教室。
                var room = new Room { Name = roomName };
                // controller：新创建的 当前控制器对象。
                var controller = new Controller { Room = room, Name = $"{roomName}-CIP", Host = "localhost" };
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
            }

            await db.SaveChangesAsync();
            // mappings：保存mappings值。
            var mappings = await db.JoinMappings.OrderBy(item => item.Id).ToListAsync();
            firstMappingId = mappings[0].Id;
            secondMappingId = mappings[1].Id;
        }

        // service：本次调用的业务服务。
        var service = quartz.CreateService(contextFactory);

        // created：保存created值。
        var created = await service.CreateGroupAsync(
            [firstMappingId, secondMappingId],
            "工作日开机",
            ScheduleKind.Weekly,
            null,
            0b0011111,
            new TimeSpan(8, 30, 0),
            CancellationToken.None);

        Assert.Equal(2, created.Count);
        Assert.NotNull(created[0].GroupId);
        Assert.All(created, schedule => Assert.Equal(created[0].GroupId, schedule.GroupId));
        Assert.Equal(2, created.Select(schedule => schedule.JoinMappingId).Distinct().Count());

        // groupId：group Id唯一标识。
        var groupId = created[0].GroupId!.Value;
        // droppedId：dropped Id唯一标识。
        var droppedId = created.Single(schedule => schedule.JoinMappingId == firstMappingId).Id;
        // keptId：kept Id唯一标识。
        var keptId = created.Single(schedule => schedule.JoinMappingId == secondMappingId).Id;

        // updated：保存updated值。
        var updated = await service.UpdateGroupAsync(
            groupId,
            [secondMappingId],
            "工作日开机（已调整）",
            ScheduleKind.Weekly,
            null,
            0b0000011,
            new TimeSpan(9, 0, 0),
            CancellationToken.None);

        Assert.Single(updated);
        Assert.Equal(keptId, updated[0].Id);
        Assert.Equal("工作日开机（已调整）", updated[0].Name);
        Assert.Equal(new TimeSpan(9, 0, 0), updated[0].LocalTime);
        Assert.Equal(0b0000011, updated[0].WeekdayMask);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            Assert.False(await db.Schedules.AnyAsync(item => item.Id == droppedId));

            // kept：保存kept值。
            var kept = await db.Schedules.SingleAsync(item => item.Id == keptId);
            Assert.True(kept.Enabled);
            Assert.Equal(secondMappingId, kept.JoinMappingId);
            Assert.Equal(1, await db.Schedules.CountAsync(item => item.GroupId == groupId));
        }
    }

    /// <summary>执行Task Names Must Be Unique Across Groups的具体处理。</summary>
    [Fact]
    public async Task TaskNamesMustBeUniqueAcrossGroups()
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
        // mappingIds：保存mapping Ids值。
        Guid[] mappingIds;
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // roomName：当前循环迭代出的元素。
            foreach (var roomName in new[] { "A101", "A102" })
            {
                // room：新创建的 当前关联的教室。
                var room = new Room { Name = roomName };
                // controller：新创建的 当前控制器对象。
                var controller = new Controller { Room = room, Name = $"{roomName}-CIP", Host = "localhost" };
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
            }

            await db.SaveChangesAsync();
            mappingIds = await db.JoinMappings
                .OrderBy(item => item.Id)
                .Select(item => item.Id)
                .ToArrayAsync();
        }

        // service：本次调用的业务服务。
        var service = quartz.CreateService(contextFactory);
        await service.CreateGroupAsync(
            [mappingIds[0]],
            "工作日开机",
            ScheduleKind.Weekly,
            null,
            0b0011111,
            new TimeSpan(8, 30, 0),
            CancellationToken.None);

        // duplicate：保存duplicate值。
        var duplicate = await Assert.ThrowsAsync<ConflictException>(() =>
            service.CreateGroupAsync(
                [mappingIds[1]],
                " 工作日开机 ",
                ScheduleKind.Weekly,
                null,
                0b0011111,
                new TimeSpan(8, 30, 0),
                CancellationToken.None));
        Assert.Contains("已存在", duplicate.Message);

        // second：保存second值。
        var second = await service.CreateGroupAsync(
            [mappingIds[1]],
            "周末开机",
            ScheduleKind.Weekly,
            null,
            0b0110000,
            new TimeSpan(9, 0, 0),
            CancellationToken.None);
        // groupId：group Id唯一标识。
        var groupId = second[0].GroupId!.Value;

        // renameConflict：保存rename Conflict值。
        var renameConflict = await Assert.ThrowsAsync<ConflictException>(() =>
            service.UpdateGroupAsync(
                groupId,
                [mappingIds[1]],
                "工作日开机",
                ScheduleKind.Weekly,
                null,
                0b0110000,
                new TimeSpan(9, 0, 0),
                CancellationToken.None));
        Assert.Contains("已存在", renameConflict.Message);

        // 保存时沿用自身名称不受唯一性限制。
        var renamed = await service.UpdateGroupAsync(
            groupId,
            [mappingIds[1]],
            "周末开机",
            ScheduleKind.Weekly,
            null,
            0b0110000,
            new TimeSpan(10, 0, 0),
            CancellationToken.None);
        Assert.Equal("周末开机", Assert.Single(renamed).Name);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            Assert.Equal(2, await db.Schedules.Select(item => item.GroupId).Distinct().CountAsync());
        }
    }
}
