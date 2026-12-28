using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证审计日志能把路由中的对象 ID 转成可读名称。</summary>
public sealed class AuditLogTargetResolverTests
{
    /// <summary>执行解析或确定Async_Returns Join Name For Mapping Route Value处理。</summary>
    [Fact]
    public async Task ResolveAsync_ReturnsJoinNameForMappingRouteValue()
    {
        // connection：新创建的 已建立或待关闭的连接。
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // options：新创建的 方法或连接使用的配置选项。
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        // joinId：join Id唯一标识。
        var joinId = Guid.NewGuid();
        await using (var db = new ControlDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            // room：新创建的 当前关联的教室。
            var room = new Room { Name = "测试教室", Building = "A楼", Floor = "1F" };
            // 控制点日志需要带上所属教室，避免只显示控制点名称。
            var controller = new Controller { Room = room, Host = "127.0.0.1", Port = 41794, Ipid = 3 };
            db.Rooms.Add(room);
            db.Controllers.Add(controller);
            db.JoinMappings.Add(new JoinMapping
            {
                Id = joinId,
                Controller = controller,
                Name = "上课",
                SendJoinNumber = 1,
                StateJoinNumber = 2,
            });
            await db.SaveChangesAsync();
        }

        // resolver：保存resolver值。
        var resolver = new AuditLogTargetResolver(new TestDbContextFactory(options));
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        context.Request.RouteValues["mappingId"] = joinId.ToString();

        // target：保存target值。
        var target = await resolver.ResolveAsync(context);

        Assert.Equal("教室「A楼 · 1F · 测试教室」· 控制点「上课」", target?.Label);
        Assert.Equal("Join 1", target?.Detail);
    }

    /// <summary>执行解析或确定Async_Falls Back To Guid When Entity Is Missing处理。</summary>
    [Fact]
    public async Task ResolveAsync_FallsBackToGuidWhenEntityIsMissing()
    {
        // connection：新创建的 已建立或待关闭的连接。
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // options：新创建的 方法或连接使用的配置选项。
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        await using (var db = new ControlDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
        }

        // resolver：保存resolver值。
        var resolver = new AuditLogTargetResolver(new TestDbContextFactory(options));
        // context：新创建的 封装当前操作所需的上下文。
        var context = new DefaultHttpContext();
        // roomId：当前教室的唯一标识。
        var roomId = Guid.NewGuid();
        context.Request.RouteValues["roomId"] = roomId.ToString();

        Assert.Equal($"教室 {roomId}", (await resolver.ResolveAsync(context))?.Label);
    }

    /// <summary>执行解析或确定Location Async_Returns Name Of Created Room处理。</summary>
    [Fact]
    public async Task ResolveLocationAsync_ReturnsNameOfCreatedRoom()
    {
        // connection：新创建的 已建立或待关闭的连接。
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // options：新创建的 方法或连接使用的配置选项。
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        // roomId：当前教室的唯一标识。
        var roomId = Guid.NewGuid();
        await using (var db = new ControlDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.Rooms.Add(new Room { Id = roomId, Name = "A101", Building = "A楼", Floor = "1F" });
            await db.SaveChangesAsync();
        }

        // resolver：保存resolver值。
        var resolver = new AuditLogTargetResolver(new TestDbContextFactory(options));

        Assert.Equal("教室「A楼 · 1F · A101」", (await resolver.ResolveLocationAsync($"/api/rooms/{roomId}"))?.Label);
        Assert.Equal("教室「A楼 · 1F · A101」", (await resolver.ResolveLocationAsync($"http://localhost/api/rooms/{roomId}"))?.Label);
        Assert.Null(await resolver.ResolveLocationAsync("/api/rooms"));
    }

    /// <summary>执行解析或确定Location Async_Returns Schedule Group Target处理。</summary>
    [Fact]
    public async Task ResolveLocationAsync_ReturnsScheduleGroupTarget()
    {
        // connection：新创建的 已建立或待关闭的连接。
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // options：新创建的 方法或连接使用的配置选项。
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connection)
            .Options;
        // groupId：group Id唯一标识。
        var groupId = Guid.NewGuid();
        await using (var db = new ControlDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.Schedules.Add(new ControlSchedule
            {
                GroupId = groupId,
                Name = "上课铃",
                RoomName = "A101",
                Kind = ScheduleKind.Weekly,
                WeekdayMask = 127,
                LocalTime = TimeSpan.FromHours(8),
            });
            await db.SaveChangesAsync();
        }

        // resolver：保存resolver值。
        var resolver = new AuditLogTargetResolver(new TestDbContextFactory(options));

        Assert.Equal(
            "教室「A101」 · 定时任务「上课铃」",
            (await resolver.ResolveLocationAsync($"/api/schedules/groups/{groupId}"))?.Label);
    }

    [Theory]
    [InlineData("POST", "/api/joins/{mappingId:guid}/pulse", "Join 5", "发送 Join 5")]
    [InlineData("POST", "/api/joins/{mappingId:guid}/copy", "Join 3", "复制控制点到教室 Join 3")]
    [InlineData("POST", "/api/controllers/{controllerId:guid}/joins/copy-all", null, "复制全部控制点到教室")]
    [InlineData("PUT", "/api/joins/{mappingId}", "Join 3", "更新控制点 Join 3")]
    [InlineData("POST", "/api/users", null, "创建账号")]
    /// <summary>执行解析或确定Action_Uses Readable Label And Join Number处理。</summary>
    [InlineData("DELETE", "/api/rooms/{roomId:guid}/camera/recordings/{recordingId:guid}/{segmentId:guid}", null, "删除摄像头录像片段")]
    /// <summary>执行解析或确定Action_Uses Readable Label And Join Number处理。</summary>
    [InlineData("DELETE", "/api/unknown/{id:guid}", null, "DELETE /api/unknown/{id}")]
    public void ResolveAction_UsesReadableLabelAndJoinNumber(
        string method,
        string route,
        string? detail,
        string expected) =>
        Assert.Equal(expected, AuditLogActions.Resolve(method, route, detail));

    [Theory]
    [InlineData("/api/rooms/{roomId}/camera/ptz", "Up", true, null, "开始摄像头向上移动")]
    [InlineData("/api/rooms/{roomId}/camera/ptz", "Left", false, null, "停止摄像头向左移动")]
    [InlineData("/api/rooms/{roomId}/camera/ptz", "ZoomIn", true, null, "开始摄像头放大")]
    /// <summary>执行解析或确定Ptz Action_Uses Specific Operation处理。</summary>
    [InlineData("/api/rooms/{roomId}/camera/ptz/presets/{presetId}", null, null, 3, "保存摄像头预置位 3")]
    /// <summary>执行解析或确定Ptz Action_Uses Specific Operation处理。</summary>
    [InlineData("/api/rooms/{roomId}/camera/ptz/presets/{presetId}/recall", null, null, 5, "调用摄像头预置位 5")]
    public void ResolvePtzAction_UsesSpecificOperation(
        string route,
        string? direction,
        bool? moving,
        int? presetId,
        string expected) =>
        Assert.Equal(expected, AuditLogActions.ResolvePtz(route, direction, moving, presetId));

    [Theory]
    [InlineData("POST /api/auth/login", "登录")]
    [InlineData("POST /api/joins/{mappingId:guid}/pulse", "发送")]
    /// <summary>执行Localize_Translates Legacy Route Templates的具体处理。</summary>
    [InlineData("POST /api/unknown/{id:guid}", "POST /api/unknown/{id}")]
    /// <summary>执行Localize_Translates Legacy Route Templates的具体处理。</summary>
    [InlineData("执行手动任务", "执行手动任务")]
    public void Localize_TranslatesLegacyRouteTemplates(string action, string expected) =>
        Assert.Equal(expected, AuditLogActions.Localize(action));

    /// <summary>创建并配置Test Db Context Factory所需的实例。</summary>
    /// <summary>验证Test Db Context Factory对应的测试场景及约束。</summary>
    private sealed class TestDbContextFactory(DbContextOptions<ControlDbContext> options)
        : IDbContextFactory<ControlDbContext>
    {
        /// <summary>创建Db Context。</summary>
        public ControlDbContext CreateDbContext() => new(options);
    }
}
