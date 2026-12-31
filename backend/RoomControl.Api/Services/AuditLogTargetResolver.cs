using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>日志中的操作对象：可读名称，以及 Join 编号等操作细节。</summary>
public sealed record AuditTarget(string Label, string? Detail = null);

/// <summary>把路由与响应中的对象 ID 解析成可读名称，并带上所属教室与 Join 编号。</summary>
public sealed class AuditLogTargetResolver(
    IDbContextFactory<ControlDbContext> dbContextFactory,
    IMediaService? mediaService = null)
{
    /// <summary>根据 HTTP 请求的路由值解析操作对象。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <returns>操作对象，无法解析时为 null。</returns>
    public async Task<AuditTarget?> ResolveAsync(HttpContext context)
    {
        var values = context.Request.RouteValues;
        // 回收站片段在媒体库中，需要额外查询所属教室与原始文件名。
        if (TryGetId(values, "trashId", out var trashId))
        {
            if (mediaService is null)
                return new AuditTarget($"回收站录像 {trashId}");
            var item = await mediaService.GetTrashAuditInfoAsync(trashId, CancellationToken.None);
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

        // 取路径各段，期望形如 /api/{resource}/{id}。
        var segments = (uri.IsAbsoluteUri ? uri.AbsolutePath : location)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 || !Guid.TryParse(segments[^1], out var id))
        {
            return null;
        }
        return await ResolveAsync(segments[^2].ToLowerInvariant(), id);
    }

    /// <summary>按资源类型与对象主键查询数据库，拼出可读的审计对象标签。</summary>
    /// <param name="resource">资源名（路由中的复数段，如 joins、rooms）。</param>
    /// <param name="id">对象主键。</param>
    /// <returns>可读标签；资源类型未知时返回 null，对象已不存在时退化为“类型 + ID”。</returns>
    private async Task<AuditTarget?> ResolveAsync(string resource, Guid id)
    {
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

                    // 多间教室时概括为“首间教室等 N 间”，单间直接显示教室名。
                    var scope = task.RoomNames.Count > 1
                        ? $"教室「{task.RoomNames[0]}」等 {task.RoomNames.Count} 间"
                        : $"教室「{task.RoomNames.FirstOrDefault() ?? "—"}」";
                    return new AuditTarget($"{scope} · 手动任务「{task.Name}」");
                }
            case "controllers":
                {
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
                    var room = await db.Rooms.AsNoTracking()
                        .Where(item => item.Id == id)
                        .SingleOrDefaultAsync();
                    return room is null
                        ? new AuditTarget($"教室 {id}")
                        : new AuditTarget(AuditLogFormatting.FormatRoom(room));
                }
            case "buildings":
                {
                    var name = await db.Buildings.AsNoTracking()
                        .Where(item => item.Id == id)
                        .Select(item => item.Name)
                        .SingleOrDefaultAsync();
                    return name is null ? new AuditTarget($"楼栋 {id}") : new AuditTarget($"楼栋「{name}」");
                }
            case "floors":
                {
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
    /// <param name="groupId">计划任务分组标识。</param>
    /// <returns>任务标签；组内无记录时退化为“定时任务 + 分组 ID”。</returns>
    private async Task<AuditTarget?> ResolveScheduleGroupAsync(Guid groupId)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(CancellationToken.None);
        var schedules = await db.Schedules.AsNoTracking()
            .WhereGroup(groupId)
            .Select(item => new { item.Name, item.RoomName })
            .ToListAsync();
        if (schedules.Count == 0)
        {
            return new AuditTarget($"定时任务 {groupId}");
        }

        // 同一任务按教室拆成多条记录；条目数即覆盖的教室数。
        var first = schedules[0];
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
