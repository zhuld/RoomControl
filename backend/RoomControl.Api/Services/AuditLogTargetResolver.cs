using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>日志中的操作对象：可读名称，以及 Join 编号等操作细节。</summary>
public sealed record AuditTarget(string Label, string? Detail = null);

/// <summary>把路由与响应中的对象 ID 解析成可读名称，并带上所属教室与 Join 编号。</summary>
public sealed class AuditLogTargetResolver(IDbContextFactory<ControlDbContext> dbContextFactory)
{
    /// <summary>根据 HTTP 请求的路由值解析操作对象。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>操作对象，无法解析时为 null。</returns>
    public async Task<AuditTarget?> ResolveAsync(HttpContext context)
    {
        // values：保存values值。
        var values = context.Request.RouteValues;
        if (TryGetId(values, "trashId", out var trashId))
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
            // item：异步操作返回的 本次正在处理的集合元素。
            var item = await db.TrashedRecordingSegments.AsNoTracking()
                .SingleOrDefaultAsync(segment => segment.Id == trashId);
            return item is null
                ? new AuditTarget($"回收站录像 {trashId}")
                : new AuditTarget($"教室「{item.Building} · {item.Floor} · {item.RoomName}」· 录像「{Path.GetFileName(item.FileName)}」");
        }
        if (TryGetId(values, "mappingId", out var mappingId))
        {
            return await ResolveAsync("joins", mappingId);
        }
        if (TryGetId(values, "scheduleId", out var scheduleId))
        {
            return await ResolveAsync("schedules", scheduleId);
        }
        if (TryGetId(values, "taskId", out var taskId))
        {
            return await ResolveAsync("manual-tasks", taskId);
        }
        if (TryGetId(values, "groupId", out var groupId))
        {
            return await ResolveScheduleGroupAsync(groupId);
        }
        if (TryGetId(values, "controllerId", out var controllerId))
        {
            return await ResolveAsync("controllers", controllerId);
        }
        if (TryGetId(values, "roomId", out var roomId))
        {
            return await ResolveAsync("rooms", roomId);
        }
        if (TryGetId(values, "buildingId", out var buildingId))
        {
            return await ResolveAsync("buildings", buildingId);
        }
        if (TryGetId(values, "floorId", out var floorId))
        {
            return await ResolveAsync("floors", floorId);
        }
        if (TryGetId(values, "id", out var userId))
        {
            return await ResolveAsync("users", userId);
        }
        return null;
    }

    /// <summary>创建接口通过 Location 头返回新对象地址，据此补全日志对象。</summary>
    public async Task<AuditTarget?> ResolveLocationAsync(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }
        if (!Uri.TryCreate(location, UriKind.RelativeOrAbsolute, out var uri))
        {
            return null;
        }

        // segments：待处理或已查询的录像片段集合。
        var segments = (uri.IsAbsoluteUri ? uri.AbsolutePath : location)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        // 期望形如 /api/{resource}/{id}
        if (segments.Length < 3 || !Guid.TryParse(segments[^1], out var id))
        {
            return null;
        }
        return await ResolveAsync(segments[^2].ToLowerInvariant(), id);
    }

    /// <summary>执行解析或确定Resolve处理。</summary>
    private async Task<AuditTarget?> ResolveAsync(string resource, Guid id)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        switch (resource)
        {
            case "joins":
                {
                    // 控制点日志同时记录所属教室和 Join 编号，便于定位是哪个教室的哪条指令。
                    var join = await db.JoinMappings.AsNoTracking()
                        .Where(item => item.Id == id)
                        .Select(item => new { item.Name, item.SendJoinNumber, Room = item.Controller.Room })
                        .SingleOrDefaultAsync();
                    return join is null
                        ? new AuditTarget($"控制点 {id}")
                        : new AuditTarget(
                            $"{AuditLogFormatting.FormatRoom(join.Room)}· 控制点「{join.Name}」",
                            $"Join {join.SendJoinNumber}");
                }
            case "schedules":
                {
                    // schedule：异步操作返回的 当前计划或计划项。
                    var schedule = await db.Schedules.AsNoTracking()
                        .Where(item => item.Id == id)
                        .Select(item => new { item.Name, item.RoomName })
                        .SingleOrDefaultAsync();
                    return schedule is null
                        ? new AuditTarget($"定时任务 {id}")
                        : new AuditTarget($"教室「{schedule.RoomName}」· 定时任务「{schedule.Name}」");
                }
            case "manual-tasks":
                {
                    // task：异步操作返回的 当前待执行或正在执行的任务。
                    var task = await db.ManualTasks.AsNoTracking()
                        .Where(item => item.Id == id)
                        .Select(item => new
                        {
                            item.Name,
                            RoomNames = item.Targets.Select(target => target.RoomName).ToList()
                        })
                        .SingleOrDefaultAsync();
                    if (task is null)
                    {
                        return new AuditTarget($"手动任务 {id}");
                    }

                    // scope：保存scope值。
                    var scope = task.RoomNames.Count > 1
                        ? $"教室「{task.RoomNames[0]}」等 {task.RoomNames.Count} 间"
                        : $"教室「{task.RoomNames.FirstOrDefault() ?? "—"}」";
                    return new AuditTarget($"{scope} · 手动任务「{task.Name}」");
                }
            case "controllers":
                {
                    // controller：异步操作返回的 当前控制器对象。
                    var controller = await db.Controllers.AsNoTracking()
                        .Where(item => item.Id == id)
                        .Select(item => new { item.Name, Room = item.Room })
                        .SingleOrDefaultAsync();
                    return controller is null
                        ? new AuditTarget($"中控 {id}")
                        : new AuditTarget(
                            $"{AuditLogFormatting.FormatRoom(controller.Room)}· 中控「{controller.Name}」");
                }
            case "groups":
                return await ResolveScheduleGroupAsync(id);
            case "rooms":
                {
                    // room：异步操作返回的 当前关联的教室。
                    var room = await db.Rooms.AsNoTracking()
                        .Where(item => item.Id == id)
                        .SingleOrDefaultAsync();
                    return room is null
                        ? new AuditTarget($"教室 {id}")
                        : new AuditTarget(AuditLogFormatting.FormatRoom(room));
                }
            case "buildings":
                {
                    // name：异步操作返回的 用于匹配或展示的名称。
                    var name = await db.Buildings.AsNoTracking()
                        .Where(item => item.Id == id)
                        .Select(item => item.Name)
                        .SingleOrDefaultAsync();
                    return name is null ? new AuditTarget($"楼栋 {id}") : new AuditTarget($"楼栋「{name}」");
                }
            case "floors":
                {
                    // floor：保存floor值。
                    var floor = await db.Floors.AsNoTracking()
                        .Where(item => item.Id == id)
                        .Select(item => new { item.Name, BuildingName = item.Building.Name })
                        .SingleOrDefaultAsync();
                    return floor is null
                        ? new AuditTarget($"楼层 {id}")
                        : new AuditTarget($"楼层「{floor.BuildingName} · {floor.Name}」");
                }
            case "users":
                {
                    // username：保存username值。
                    var username = await db.Users.AsNoTracking()
                        .Where(item => item.Id == id)
                        .Select(item => item.Username)
                        .SingleOrDefaultAsync();
                    return username is null ? new AuditTarget($"账号 {id}") : new AuditTarget($"账号「{username}」");
                }
            default:
                return null;
        }
    }

    /// <summary>计划任务按组操作时，用组内任一目标拼出任务名与教室范围。</summary>
    private async Task<AuditTarget?> ResolveScheduleGroupAsync(Guid groupId)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        // schedules：保存schedules值。
        var schedules = await db.Schedules.AsNoTracking()
            .WhereGroup(groupId)
            .Select(item => new { item.Name, item.RoomName })
            .ToListAsync();
        if (schedules.Count == 0)
        {
            return new AuditTarget($"定时任务 {groupId}");
        }

        // first：保存first值。
        var first = schedules[0];
        // scope：保存scope值。
        var scope = schedules.Count > 1
            ? $"教室「{first.RoomName}」等 {schedules.Count} 间"
            : $"教室「{first.RoomName}」";
        return new AuditTarget($"{scope} · 定时任务「{first.Name}」");
    }

    /// <summary>从路由值中尝试解析 GUID ID。</summary>
    /// <param name="values">路由值集合。</param>
    /// <param name="key">路由键名。</param>
    /// <param name="id">解析成功时输出的 GUID。</param>
    /// <returns>若解析成功返回 <c>true</c>。</returns>
    private static bool TryGetId(RouteValueDictionary values, string key, out Guid id)
    {
        id = Guid.Empty;
        return values.TryGetValue(key, out var raw) &&
            raw is string text &&
            Guid.TryParse(text, out id);
    }
}
