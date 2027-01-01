using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>读取业务配置并整理成可导出、可移植的配置文档。</summary>
internal sealed class ConfigExporter(
    IDbContextFactory<ControlDbContext> contextFactory,
    ICameraSecretProtector secretProtector)
{
    /// <summary>读取全部业务配置并整理成可移植文档。</summary>
    /// <param name="includeSecrets">是否包含摄像头密码；默认脱敏，避免备份文件泄露凭据。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>可导出的配置文档。</returns>
    /// <remarks>输出顺序固定（楼栋按排序号、楼层按名称规则、教室按位置、控制点按排序号），保证同一配置导出的文件稳定可比。</remarks>
    public async Task<ConfigDocument> ExportAsync(bool includeSecrets, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.SiteSettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);

        // 楼栋、教室、定时任务与手动任务分别带出关联数据，转换成可移植的引用结构（位置/控制点名称）。
        var buildings = await db.Buildings.AsNoTracking()
            .Include(building => building.Floors)
            .OrderBy(building => building.SortOrder)
            .ThenBy(building => building.Name)
            .ToListAsync(cancellationToken);

        var rooms = await db.Rooms.AsNoTracking()
            .Include(room => room.Controller)
            .ThenInclude(controller => controller!.JoinMappings)
            .Include(room => room.Cameras)
            .OrderBy(room => room.Building)
            .ThenBy(room => room.Floor)
            .ThenBy(room => room.Name)
            .ToListAsync(cancellationToken);

        var schedules = await db.Schedules.AsNoTracking()
            .Include(schedule => schedule.JoinMapping)
            .ThenInclude(mapping => mapping!.Controller)
            .ThenInclude(controller => controller.Room)
            .OrderBy(schedule => schedule.Name)
            .ThenBy(schedule => schedule.RoomName)
            .ToListAsync(cancellationToken);

        var manualTasks = await db.ManualTasks.AsNoTracking()
            .Include(task => task.Targets)
            .ThenInclude(target => target.JoinMapping)
            .ThenInclude(mapping => mapping!.Controller)
            .ThenInclude(controller => controller.Room)
            .OrderBy(task => task.SortOrder)
            .ThenBy(task => task.Name)
            .ToListAsync(cancellationToken);

        return new ConfigDocument(
            ConfigDocumentVersion.Current,
            DateTimeOffset.UtcNow,
            new ConfigBranding(
                settings?.DisplayName ?? SiteSettings.DefaultDisplayName,
                settings?.Subtitle ?? SiteSettings.DefaultSubtitle,
                settings?.LogoDataUrl),
            buildings
                .Select(building => new ConfigBuilding(
                    building.Name,
                    building.Floors
                        .OrderBy(floor => floor.Name, FloorOrdering.NameComparer)
                        .Select(floor => floor.Name)
                        .ToList(),
                    building.SortOrder))
                .ToList(),
            rooms
                .Select(room =>
                {
                    // 多摄像头列表按排序号导出；仅有旧字段的教室回退为单路兼容摄像头。
                    var cameras = RoomCameraResolver.Ordered(room)
                        .Select(camera => ToConfigCamera(camera, includeSecrets))
                        .ToList();
                    if (cameras.Count == 0 && (room.CameraRtspUrl.Length > 0 || room.CameraHost.Length > 0))
                    {
                        cameras.Add(LegacyCamera(room, includeSecrets));
                    }
                    return new ConfigRoom(
                        room.Name,
                        room.Building,
                        room.Floor,
                        room.Controller is null
                            ? null
                            : new ConfigController(
                                room.Controller.AdapterType,
                                room.Controller.Host,
                                room.Controller.Port,
                                room.Controller.Ipid,
                                room.Controller.Enabled,
                                room.Controller.JoinMappings
                                    .OrderBy(join => join.SortOrder)
                                    .ThenBy(join => join.Name)
                                    .Select(join => new ConfigJoin(
                                        join.Name,
                                        join.SendJoinNumber,
                                        join.StateJoinNumber,
                                        join.EnableJoinNumber,
                                        join.ShowConfirmationPopup,
                                        join.Kind))
                                    .ToList()),
                        // Camera 保留首选摄像头兼容旧版；Cameras 导出全部摄像头。
                        cameras.Count == 0 ? null : cameras[0],
                        cameras.Count == 0 ? null : cameras);
                })
                .ToList(),
            ExportSchedules(schedules),
            manualTasks
                .Select(task => new ConfigManualTask(
                    task.Name,
                    task.ConfirmBeforeRun,
                    task.Targets
                        .Select(target => ToTarget(target.JoinMapping))
                        .OfType<ConfigTarget>()
                        .ToList()))
                .Where(task => task.Targets is { Count: > 0 })
                .ToList());
    }

    /// <summary>把多摄像头实体转换为可导出配置；密码仅在显式请求时解密导出。</summary>
    private ConfigCamera ToConfigCamera(RoomCamera camera, bool includeSecrets) =>
        new(
            camera.Host,
            camera.Port,
            camera.Channel,
            camera.Stream,
            camera.Username,
            includeSecrets && camera.Password.Length > 0 ? secretProtector.Unprotect(camera.Password) : null,
            camera.RtspUrl.Length > 0 ? camera.RtspUrl : null,
            camera.Name);

    /// <summary>把仅存在旧字段中的教室摄像头转换为单路配置，保证旧备份兼容。</summary>
    private ConfigCamera LegacyCamera(Room room, bool includeSecrets) =>
        new(
            room.CameraHost,
            room.CameraPort,
            room.CameraChannel,
            room.CameraStream,
            room.CameraUsername,
            includeSecrets && room.CameraPassword.Length > 0 ? secretProtector.Unprotect(room.CameraPassword) : null,
            room.CameraRtspUrl.Length > 0 ? room.CameraRtspUrl : null,
            "摄像头 1");

    /// <summary>把按教室拆分的定时任务记录按 GroupId 合并回导出结构；任一目标停用则整体视为停用。</summary>
    /// <param name="schedules">已加载目标控制点与教室的定时任务记录。</param>
    /// <returns>导出用的定时任务定义列表。</returns>
    private static IReadOnlyList<ConfigSchedule> ExportSchedules(IReadOnlyList<ControlSchedule> schedules)
    {
        var result = new List<ConfigSchedule>();
        // 同一计划任务的多间教室共享 GroupId，导出时合并回一个任务。
        foreach (var group in schedules.GroupBy(schedule => schedule.GroupId ?? schedule.Id))
        {
            // 目标控制点已被删除的记录无法导出引用，直接忽略。
            var rows = group
                .Select(schedule => (Schedule: schedule, Target: ToTarget(schedule.JoinMapping)))
                .Where(row => row.Target is not null)
                .ToList();
            if (rows.Count == 0)
            {
                continue;
            }

            // 同组记录共享任务名称、类型与时间，取首条作为代表。
            var first = rows[0].Schedule;
            result.Add(new ConfigSchedule(
                first.Name,
                first.Kind,
                first.RunAtUtc,
                first.WeekdayMask,
                first.LocalTime,
                rows.All(row => row.Schedule.Enabled),
                rows.Select(row => row.Target!).ToList()));
        }

        return result;
    }

    /// <summary>把控制点映射转换为配置文件中「楼栋/楼层/教室/控制点」形式的位置引用。</summary>
    /// <param name="mapping">控制点映射，需已加载 Controller.Room。</param>
    /// <returns>目标引用；映射或其所属教室缺失时返回 null。</returns>
    private static ConfigTarget? ToTarget(JoinMapping? mapping)
    {
        var room = mapping?.Controller?.Room;
        return mapping is null || room is null
            ? null
            : new ConfigTarget(room.Building, room.Floor, room.Name, mapping.Name);
    }
}
