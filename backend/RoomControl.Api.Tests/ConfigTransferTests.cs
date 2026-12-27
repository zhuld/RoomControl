using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证配置导出内容完整、导入整体替换配置，并保留账号与操作日志。</summary>
/// <summary>验证Config Transfer Tests相关行为及约束。</summary>
/// <summary>验证Config Transfer Tests对应的测试场景及约束。</summary>
/// <summary>验证Config Transfer Tests相关行为及约束。</summary>
/// <summary>验证Config Transfer Tests对应的测试场景及约束。</summary>
[Collection(QuartzCollection.Name)]
public sealed class ConfigTransferTests(QuartzSchedulerFixture quartz)
{
    /// <summary>执行Export Then Import Replaces Configuration And Keeps Users And Logs的具体处理。</summary>
    [Fact]
    public async Task ExportThenImportReplacesConfigurationAndKeepsUsersAndLogs()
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
        var mediaContextFactory = quartz.CreateMediaContextFactory();

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.SiteSettings.Add(new SiteSettings { DisplayName = "主楼站点", Subtitle = "备份测试" });
            db.Users.Add(new User { Username = "operator", Role = UserRole.Operator });
            db.AuditLogs.Add(new AuditLog
            {
                Category = AuditLogCategories.Configuration,
                Action = "测试日志",
                Actor = "tester"
            });

            // building：保存building值。
            var building = new Building { Name = "A 栋" };
            building.Floors.Add(new Floor { Name = "1F" });
            db.Buildings.Add(building);

            // roomName：当前循环迭代出的元素。
            foreach (var roomName in new[] { "A101", "A102" })
            {
                // room：新创建的 当前关联的教室。
                var room = new Room { Name = roomName, Building = "A 栋", Floor = "1F" };
                // controller：新创建的 当前控制器对象。
                var controller = new Controller
                {
                    Room = room,
                    Host = $"10.0.0.{roomName[^1]}",
                    Port = 41794,
                    Ipid = 3
                };
                controller.JoinMappings.Add(new JoinMapping
                {
                    Name = "开机",
                    Kind = JoinKind.Digital,
                    SendJoinNumber = 1,
                    StateJoinNumber = 2,
                    EnableJoinNumber = 0,
                    SortOrder = 0
                });
                room.Controller = controller;
                if (roomName == "A101")
                {
                    room.CameraHost = "192.168.1.64";
                    room.CameraPort = 8000;
                    room.CameraChannel = 2;
                    room.CameraStream = 1;
                    room.CameraUsername = "admin";
                    room.CameraPassword = "Camera#2024";
                }
                db.Rooms.Add(room);
            }

            await db.SaveChangesAsync();
            // mappingIds：保存mapping Ids值。
            var mappingIds = await db.JoinMappings.OrderBy(item => item.Name)
                .Select(item => item.Id)
                .ToListAsync();
            // manualTask：保存manual Task值。
            var manualTask = new ManualTask { Name = "一键开机", JoinName = "开机", SortOrder = 0 };
            manualTask.Targets.Add(new ManualTaskTarget
            {
                JoinMappingId = mappingIds[0],
                RoomName = "A101",
                JoinName = "开机"
            });
            manualTask.Targets.Add(new ManualTaskTarget
            {
                JoinMappingId = mappingIds[1],
                RoomName = "A102",
                JoinName = "开机"
            });
            db.ManualTasks.Add(manualTask);
            await db.SaveChangesAsync();
        }

        // scheduleService：schedule Service业务服务。
        var scheduleService = quartz.CreateService(contextFactory);
        // transfer：保存transfer值。
        var transfer = quartz.CreateConfigTransferService(contextFactory, mediaContextFactory, scheduleService);
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await scheduleService.CreateGroupAsync(
                await db.JoinMappings.Select(item => item.Id).ToListAsync(),
                "工作日开机",
                ScheduleKind.Weekly,
                null,
                0b0011111,
                new TimeSpan(8, 0, 0),
                CancellationToken.None);
        }

        // 默认导出必须脱敏，避免备份文件泄露摄像头凭据。
        var redacted = await transfer.ExportAsync(includeSecrets: false, CancellationToken.None);
        Assert.Null(redacted.Rooms!.Single(room => room.Name == "A101").Camera?.Password);

        // 显式请求时才解密导出，用于完整恢复。
        var document = await transfer.ExportAsync(includeSecrets: true, CancellationToken.None);
        Assert.Equal(ConfigDocumentVersion.Current, document.Version);
        Assert.Equal("主楼站点", document.Branding?.DisplayName);
        Assert.Equal(2, document.Rooms!.Count);
        Assert.All(document.Rooms, room => Assert.Single(room.Controller!.Joins!));
        // cameraRoom：保存camera Room值。
        var cameraRoom = document.Rooms!.Single(room => room.Name == "A101");
        Assert.Equal("192.168.1.64", cameraRoom.Camera?.Host);
        Assert.Equal(8000, cameraRoom.Camera?.Port);
        Assert.Equal(2, cameraRoom.Camera?.Channel);
        Assert.Equal(1, cameraRoom.Camera?.Stream);
        Assert.Equal("admin", cameraRoom.Camera?.Username);
        Assert.Equal("Camera#2024", cameraRoom.Camera?.Password);
        Assert.Null(document.Rooms!.Single(room => room.Name == "A102").Camera);
        Assert.Single(document.Schedules!);
        Assert.Equal(2, document.Schedules![0].Targets!.Count);
        Assert.Single(document.ManualTasks!);
        Assert.Equal(2, document.ManualTasks![0].Targets!.Count);

        // 导入前改动数据，确认导出的文件内容会覆盖这些改动。
        Guid recordingRoomId;
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            db.Rooms.Add(new Room { Name = "临时教室", Building = "A 栋", Floor = "1F" });
            // oldRoom：保存old Room值。
            var oldRoom = await db.Rooms.SingleAsync(room => room.Name == "A101");
            recordingRoomId = oldRoom.Id;
            // settings：异步操作返回的 当前加载或待保存的设置。
            var settings = await db.SiteSettings.SingleAsync();
            settings.DisplayName = "被覆盖的名称";
            db.AuditLogs.Add(new AuditLog
            {
                Category = AuditLogCategories.Configuration,
                Action = "导入后的日志",
                Actor = "tester"
            });
            await db.SaveChangesAsync();
        }
        await using (var db = await mediaContextFactory.CreateDbContextAsync())
        {
            // recording：新创建的 当前录像对象。
            var recording = new CameraRecording
            {
                RoomId = recordingRoomId, Actor = "admin", Status = CameraRecordingStatus.Completed,
                StorageRoot = Path.GetTempPath(), DirectoryName = Guid.NewGuid().ToString("N")
            };
            db.CameraRecordings.Add(recording);
            db.CameraRecordingSegments.Add(new CameraRecordingSegment
                { RecordingId = recording.Id, FileName = "video.mp4", SizeBytes = 2 });
            await db.SaveChangesAsync();
        }

        await using (var db = await mediaContextFactory.CreateDbContextAsync())
        {
            await db.CameraRecordings.ExecuteUpdateAsync(
                setters => setters.SetProperty(item => item.Status, CameraRecordingStatus.Recording));
        }
        await Assert.ThrowsAsync<ConflictException>(() => transfer.ReplaceAsync(document, CancellationToken.None));
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            Assert.True(await db.Rooms.AnyAsync(room => room.Name == "临时教室"));
        }
        await using (var db = await mediaContextFactory.CreateDbContextAsync())
        {
            await db.CameraRecordings.ExecuteUpdateAsync(
                setters => setters.SetProperty(item => item.Status, CameraRecordingStatus.Completed));
        }
        // summary：保存summary值。
        var summary = await transfer.ReplaceAsync(document, CancellationToken.None);
        Assert.Equal(2, summary.RoomCount);
        Assert.Equal(2, summary.ControllerCount);
        Assert.Equal(2, summary.JoinCount);
        Assert.Equal(2, summary.ScheduleCount);
        Assert.Equal(1, summary.ManualTaskCount);

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // rooms：保存rooms值。
            var rooms = await db.Rooms.Include(room => room.Controller)
                .ThenInclude(controller => controller!.JoinMappings)
                .OrderBy(room => room.Name)
                .ToListAsync();
            Assert.Equal(["A101", "A102"], rooms.Select(room => room.Name));
            Assert.All(rooms, room => Assert.Single(room.Controller!.JoinMappings));
            Assert.Equal("10.0.0.1", rooms[0].Controller!.Host);
            // 摄像头参数随备份整体恢复（含密码）；未配置摄像头的教室保持为空。
            Assert.Equal("192.168.1.64", rooms[0].CameraHost);
            Assert.Equal(8000, rooms[0].CameraPort);
            Assert.Equal(2, rooms[0].CameraChannel);
            Assert.Equal(1, rooms[0].CameraStream);
            Assert.Equal("admin", rooms[0].CameraUsername);
            // 导入后密码以密文落库，可通过同一密钥环还原。
            Assert.NotEqual("Camera#2024", rooms[0].CameraPassword);
            Assert.Equal("Camera#2024", TestSecrets.Protector.Unprotect(rooms[0].CameraPassword));
            Assert.Equal(string.Empty, rooms[1].CameraHost);

            // schedules：保存schedules值。
            var schedules = await db.Schedules.ToListAsync();
            Assert.Equal(2, schedules.Count);
            Assert.All(schedules, schedule => Assert.Equal("工作日开机", schedule.Name));
            Assert.Single(schedules.Select(schedule => schedule.GroupId).Distinct());

            // manualTask：保存manual Task值。
            var manualTask = await db.ManualTasks.Include(task => task.Targets).SingleAsync();
            Assert.Equal("一键开机", manualTask.Name);
            Assert.Equal(2, manualTask.Targets.Count);

            Assert.Equal("主楼站点", (await db.SiteSettings.SingleAsync()).DisplayName);
            // 账号与操作日志不参与导入，导入前后的记录都保留。
            Assert.Equal("operator", (await db.Users.SingleAsync()).Username);
            Assert.Equal(2, await db.AuditLogs.CountAsync());
        }
        await using (var db = await mediaContextFactory.CreateDbContextAsync())
        {
            // trashed：保存trashed值。
            var trashed = await db.TrashedRecordingSegments.SingleAsync();
            Assert.Equal("A101", trashed.RoomName);
            Assert.Equal("video.mp4", trashed.FileName);
        }
    }

    /// <summary>执行Import Rejects Unknown Control Point Without Changing Data的具体处理。</summary>
    [Fact]
    public async Task ImportRejectsUnknownControlPointWithoutChangingData()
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
        var mediaContextFactory = quartz.CreateMediaContextFactory();

        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // room：新创建的 当前关联的教室。
            var room = new Room { Name = "A101", Building = "A 栋", Floor = "1F" };
            room.Controller = new Controller { Room = room, Host = "10.0.0.1" };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
        }

        // transfer：保存transfer值。
        var transfer = quartz.CreateConfigTransferService(
            contextFactory,
            mediaContextFactory,
            quartz.CreateService(contextFactory));
        // document：新创建的 已解析的结构化文档。
        var document = new ConfigDocument(
            ConfigDocumentVersion.Current,
            DateTimeOffset.UtcNow,
            new ConfigBranding("站点", string.Empty, null),
            [new ConfigBuilding("A 栋", ["1F"])],
            [new ConfigRoom("A101", "A 栋", "1F", null, null)],
            [
                new ConfigSchedule(
                    "坏任务",
                    ScheduleKind.Weekly,
                    null,
                    0b0000001,
                    new TimeSpan(8, 0, 0),
                    true,
                    [new ConfigTarget("A 栋", "1F", "不存在的教室", "开机")])
            ],
            []);

        // error：异步操作返回的 本次捕获或需报告的错误。
        var error = await Assert.ThrowsAsync<ArgumentException>(
            () => transfer.ReplaceAsync(document, CancellationToken.None));

        Assert.Contains("不存在的教室", error.Message);
        await using (var db = await contextFactory.CreateDbContextAsync())
        {
            // 校验失败发生在写库前，原配置保持不变。
            Assert.Equal("A101", (await db.Rooms.SingleAsync()).Name);
            Assert.Empty(await db.Schedules.ToListAsync());
        }
    }

    /// <summary>执行Import Rejects Unsupported Document Version的具体处理。</summary>
    [Fact]
    public async Task ImportRejectsUnsupportedDocumentVersion()
    {
        // transfer：保存transfer值。
        var transfer = quartz.CreateConfigTransferService(
            new StubDbContextFactory(),
            quartz.CreateMediaContextFactory(),
            quartz.CreateService(new StubDbContextFactory()));

        // document：新创建的 已解析的结构化文档。
        var document = new ConfigDocument(
            99,
            DateTimeOffset.UtcNow,
            new ConfigBranding("站点", string.Empty, null),
            [],
            [],
            [],
            []);

        await Assert.ThrowsAsync<ArgumentException>(
            () => transfer.ReplaceAsync(document, CancellationToken.None));
    }

    /// <summary>创建并配置Stub Db Context Factory所需的实例。</summary>
    private sealed class StubDbContextFactory : IDbContextFactory<ControlDbContext>
    {
        /// <summary>创建Db Context。</summary>
        public ControlDbContext CreateDbContext() =>
            throw new InvalidOperationException("版本校验应先于数据库访问。");

        /// <summary>创建Db Context。</summary>
        public Task<ControlDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("版本校验应先于数据库访问。");
    }
}
