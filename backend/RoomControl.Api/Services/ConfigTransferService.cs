using Microsoft.EntityFrameworkCore;
using Quartz;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>
/// 以 JSON 备份站点配置，并在导入时整体替换现有配置。
/// 账号、操作日志与任务执行记录不属于配置，始终不参与导入导出。
/// </summary>
public sealed class ConfigTransferService(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>计划任务服务。</summary>
    ScheduleService scheduleService,
    /// <summary>Quartz 调度器工厂。</summary>
    ISchedulerFactory schedulerFactory,
    /// <summary>站点时区。</summary>
    SiteTimeZone siteTimeZone,
    /// <summary>摄像头密码加密器。</summary>
    ICameraSecretProtector secretProtector,
    /// <summary>MediaMTX 动态流配置客户端。</summary>
    MediaMtxClient mediaMtx,
    /// <summary>录像回收站与并发保护。</summary>
    CameraRecordingService recordings,
    /// <summary>中控配置变更通知。</summary>
    ControllerConfigNotifier configNotifier,
    /// <summary>日志记录器。</summary>
    ILogger<ConfigTransferService> logger)
{
    /// <summary>读取全部业务配置并整理成可移植文档。</summary>
    /// <param name="includeSecrets">是否包含摄像头密码；默认脱敏，避免备份文件泄露凭据。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>可导出的配置文档。</returns>
    public async Task<ConfigDocument> ExportAsync(bool includeSecrets, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.SiteSettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);

        var buildings = await db.Buildings.AsNoTracking()
            .Include(building => building.Floors)
            .OrderBy(building => building.SortOrder)
            .ThenBy(building => building.Name)
            .ToListAsync(cancellationToken);

        var rooms = await db.Rooms.AsNoTracking()
            .Include(room => room.Controller)
            .ThenInclude(controller => controller!.JoinMappings)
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
                .Select(room => new ConfigRoom(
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
                    // 未接入摄像头的教室导出 null；密码仅在显式请求时解密导出，默认保持脱敏。
                    room.CameraRtspUrl.Length == 0 && room.CameraHost.Length == 0
                        ? null
                        : new ConfigCamera(
                            room.CameraHost,
                            room.CameraPort,
                            room.CameraChannel,
                            room.CameraStream,
                            room.CameraUsername,
                            includeSecrets && room.CameraPassword.Length > 0
                                ? secretProtector.Unprotect(room.CameraPassword)
                                : null,
                            room.CameraRtspUrl.Length > 0 ? room.CameraRtspUrl : null)))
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

    /// <summary>用文件内容整体替换现有配置；失败时不修改数据库。</summary>
    /// <param name="document">要导入的配置文档。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>导入结果汇总。</returns>
    public async Task<ConfigImportSummary> ReplaceAsync(ConfigDocument? document, CancellationToken cancellationToken)
        => await recordings.RunExclusiveAsync(() => ReplaceCoreAsync(document, cancellationToken), cancellationToken);

    private async Task<ConfigImportSummary> ReplaceCoreAsync(ConfigDocument? document, CancellationToken cancellationToken)
    {
        var plan = BuildPlan(document, secretProtector, siteTimeZone);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 旧任务删除后 Quartz Job 仍会按原计划触发，先记下 ID 供导入完成后清理。
        var previousScheduleIds = await db.Schedules.AsNoTracking()
            .Select(schedule => schedule.Id)
            .ToListAsync(cancellationToken);
        var previousCameraRoomIds = await db.Rooms.AsNoTracking()
            .Where(room => room.CameraRtspUrl != string.Empty || room.CameraHost != string.Empty)
            .Select(room => room.Id)
            .ToListAsync(cancellationToken);
        var allRoomIds = await db.Rooms.AsNoTracking().Select(room => room.Id).ToArrayAsync(cancellationToken);
        await recordings.TrashRoomsAsync(db, allRoomIds, cancellationToken);
        foreach (var roomId in previousCameraRoomIds)
        {
            await mediaMtx.RemovePathAsync(roomId, cancellationToken);
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.SaveChangesAsync(cancellationToken);
            // 从子表到父表依次清空，兼容开启外键约束的 SQLite 与 PostgreSQL。
            await db.ScheduleExecutions.ExecuteDeleteAsync(cancellationToken);
            await db.Schedules.ExecuteDeleteAsync(cancellationToken);
            await db.ManualTaskExecutions.ExecuteDeleteAsync(cancellationToken);
            await db.ManualTaskTargets.ExecuteDeleteAsync(cancellationToken);
            await db.ManualTasks.ExecuteDeleteAsync(cancellationToken);
            await db.JoinSnapshots.ExecuteDeleteAsync(cancellationToken);
            await db.JoinMappings.ExecuteDeleteAsync(cancellationToken);
            await db.Controllers.ExecuteDeleteAsync(cancellationToken);
            await db.Rooms.ExecuteDeleteAsync(cancellationToken);
            await db.Floors.ExecuteDeleteAsync(cancellationToken);
            await db.Buildings.ExecuteDeleteAsync(cancellationToken);

            db.Buildings.AddRange(plan.Buildings);
            db.Floors.AddRange(plan.Floors);
            db.Rooms.AddRange(plan.Rooms);
            db.Controllers.AddRange(plan.Controllers);
            db.JoinMappings.AddRange(plan.Joins);
            db.Schedules.AddRange(plan.Schedules);
            db.ManualTasks.AddRange(plan.ManualTasks);
            db.ManualTaskTargets.AddRange(plan.ManualTargets);

            var settings = await db.SiteSettings
                .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
            if (settings is null)
            {
                db.SiteSettings.Add(plan.Settings);
            }
            else
            {
                // 保留日志保留天数等非配置字段，仅覆盖品牌信息。
                settings.DisplayName = plan.Settings.DisplayName;
                settings.Subtitle = plan.Settings.Subtitle;
                settings.LogoDataUrl = plan.Settings.LogoDataUrl;
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        // 导入会整体替换中控连接，提交后立即让连接管理器按新配置对齐。
        configNotifier.Notify();

        // 配置已提交；调度重建失败时保留新配置并记录日志，避免向界面返回误导性的失败。
        try
        {
            var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
            foreach (var scheduleId in previousScheduleIds)
            {
                await scheduler.DeleteJob(new JobKey(scheduleId.ToString()), cancellationToken);
            }
            // 按导入后的定义重建调度；过期的一次性任务已在导入时停用，不会补发。
            await scheduleService.RestoreAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Failed to rebuild schedule jobs after configuration import.");
        }

        var summary = new ConfigImportSummary(
            plan.Buildings.Count,
            plan.Rooms.Count,
            plan.Controllers.Count,
            plan.Joins.Count,
            plan.Schedules.Count,
            plan.ManualTasks.Count);
        logger.LogInformation(
            "Configuration imported: {Buildings} buildings, {Rooms} rooms, {Controllers} controllers, {Joins} joins, {Schedules} schedules, {ManualTasks} manual tasks.",
            summary.BuildingCount,
            summary.RoomCount,
            summary.ControllerCount,
            summary.JoinCount,
            summary.ScheduleCount,
            summary.ManualTaskCount);
        return summary;
    }

    private static IReadOnlyList<ConfigSchedule> ExportSchedules(IReadOnlyList<ControlSchedule> schedules)
    {
        var result = new List<ConfigSchedule>();
        // 同一计划任务的多间教室共享 GroupId，导出时合并回一个任务。
        foreach (var group in schedules.GroupBy(schedule => schedule.GroupId ?? schedule.Id))
        {
            var rows = group
                .Select(schedule => (Schedule: schedule, Target: ToTarget(schedule.JoinMapping)))
                .Where(row => row.Target is not null)
                .ToList();
            if (rows.Count == 0)
            {
                continue;
            }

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

    private static ConfigTarget? ToTarget(JoinMapping? mapping)
    {
        var room = mapping?.Controller?.Room;
        return mapping is null || room is null
            ? null
            : new ConfigTarget(room.Building, room.Floor, room.Name, mapping.Name);
    }

    private static ImportPlan BuildPlan(
        ConfigDocument? document,
        ICameraSecretProtector secretProtector,
        SiteTimeZone siteTimeZone)
    {
        if (document is null)
        {
            throw new ArgumentException("导入文件为空或不是有效的配置 JSON。");
        }
        if (document.Version != ConfigDocumentVersion.Current)
        {
            throw new ArgumentException($"不支持的配置文件版本（{document.Version}），请使用当前版本导出的文件。");
        }

        var buildings = new List<Building>();
        var floors = new List<Floor>();
        var buildingNames = new HashSet<string>(StringComparer.Ordinal);
        var locationKeys = new HashSet<(string Building, string Floor)>();
        foreach (var entry in document.Buildings ?? [])
        {
            var buildingName = DefinitionValidation.RequiredName(entry?.Name, Limits.MaxLocationNameLength, "楼栋");
            if (!buildingNames.Add(buildingName))
            {
                throw new ArgumentException($"楼栋「{buildingName}」重复出现。");
            }

            var building = new Building
            {
                Name = buildingName,
                SortOrder = entry?.SortOrder ?? buildings.Count
            };
            buildings.Add(building);
            var floorNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var floorEntry in entry?.Floors ?? [])
            {
                var floorName = DefinitionValidation.RequiredName(floorEntry, Limits.MaxLocationNameLength, "楼层");
                if (!floorNames.Add(floorName))
                {
                    throw new ArgumentException($"楼栋「{buildingName}」下的楼层「{floorName}」重复出现。");
                }

                locationKeys.Add((buildingName, floorName));
                floors.Add(new Floor { BuildingId = building.Id, Name = floorName });
            }
        }

        var rooms = new List<Room>();
        var controllers = new List<Controller>();
        var joins = new List<JoinMapping>();
        var mappingsByTarget = new Dictionary<
            (string Building, string Floor, string Room, string Join),
            (JoinMapping Mapping, string RoomName)>();
        var roomKeys = new HashSet<(string Building, string Floor, string Room)>();
        foreach (var entry in document.Rooms ?? [])
        {
            var roomName = DefinitionValidation.RequiredName(entry?.Name, Limits.MaxNameLength, "教室");
            var buildingName = entry?.Building?.Trim() ?? string.Empty;
            var floorName = entry?.Floor?.Trim() ?? string.Empty;
            if (buildingName.Length > Limits.MaxLocationNameLength || floorName.Length > Limits.MaxLocationNameLength)
            {
                throw new ArgumentException(
                    $"教室「{roomName}」的楼栋与楼层不能超过 {Limits.MaxLocationNameLength} 个字符。");
            }
            if ((buildingName.Length == 0) != (floorName.Length == 0))
            {
                throw new ArgumentException($"教室「{roomName}」的楼栋与楼层需要同时填写或同时留空。");
            }
            if (buildingName.Length > 0 && !locationKeys.Contains((buildingName, floorName)))
            {
                throw new ArgumentException(
                    $"教室「{roomName}」引用的位置「{buildingName} · {floorName}」未在配置文件的楼栋与楼层中定义。");
            }
            if (!roomKeys.Add((buildingName, floorName, roomName)))
            {
                throw new ArgumentException($"教室「{roomName}」在「{buildingName} · {floorName}」中重复出现。");
            }

            var room = new Room { Name = roomName, Building = buildingName, Floor = floorName };
            if (entry?.Camera is { } cameraEntry)
            {
                if (!string.IsNullOrWhiteSpace(cameraEntry.RtspUrl))
                {
                    RoomCameraConfig.ApplyRtsp(
                        room,
                        cameraEntry.RtspUrl,
                        cameraEntry.Username,
                        cameraEntry.Password,
                        secretProtector,
                        subject: $"教室「{roomName}」");
                }
                else
                {
                    RoomCameraConfig.ApplyLegacy(
                        room,
                        cameraEntry.Host,
                        cameraEntry.Port,
                        cameraEntry.Channel,
                        cameraEntry.Stream,
                        cameraEntry.Username,
                        cameraEntry.Password,
                        secretProtector,
                        subject: $"教室「{roomName}」");
                }

            }
            rooms.Add(room);

            if (entry?.Controller is not { } controllerEntry)
            {
                continue;
            }

            var adapterType = DefinitionValidation.ValidateController(
                controllerEntry.AdapterType,
                controllerEntry.Host,
                controllerEntry.Port,
                controllerEntry.Ipid,
                subject: $"教室「{roomName}」");

            var controller = new Controller
            {
                RoomId = room.Id,
                AdapterType = adapterType.Key,
                Name = adapterType.DisplayName,
                Host = controllerEntry.Host?.Trim() ?? string.Empty,
                Port = controllerEntry.Port,
                Ipid = controllerEntry.Ipid,
                Framing = CipFraming.Raw,
                Enabled = controllerEntry.Enabled,
            };
            controllers.Add(controller);

            var joinNames = new HashSet<string>(StringComparer.Ordinal);
            var sendJoinNumbers = new HashSet<(JoinKind Kind, int Number)>();
            var sortOrder = 0;
            foreach (var joinEntry in controllerEntry.Joins ?? [])
            {
                var joinName = DefinitionValidation.ValidateJoin(
                    joinEntry?.Name,
                    joinEntry?.SendJoinNumber ?? 0,
                    joinEntry?.StateJoinNumber ?? 0,
                    joinEntry?.EnableJoinNumber,
                    subject: $"教室「{roomName}」",
                    kind: joinEntry?.Kind ?? JoinKind.Digital);
                var joinKind = joinEntry!.Kind;
                if (!joinNames.Add(joinName))
                {
                    throw new ArgumentException($"教室「{roomName}」的控制点「{joinName}」重复出现。");
                }
                if (!sendJoinNumbers.Add((joinKind, joinEntry.SendJoinNumber)))
                {
                    throw new ArgumentException(
                        $"教室「{roomName}」的 {joinKind} 发送 Join {joinEntry.SendJoinNumber} 被多个控制点重复使用。");
                }

                var mapping = new JoinMapping
                {
                    ControllerId = controller.Id,
                    Name = joinName,
                    Kind = joinKind,
                    SendJoinNumber = joinEntry.SendJoinNumber,
                    StateJoinNumber = joinEntry.StateJoinNumber,
                    EnableJoinNumber = joinEntry.EnableJoinNumber,
                    ShowConfirmationPopup = joinEntry.ShowConfirmationPopup,
                    // 文件中的控制点顺序即控制台按钮顺序。
                    SortOrder = sortOrder++,
                };
                joins.Add(mapping);
                mappingsByTarget[(buildingName, floorName, roomName, joinName)] = (mapping, roomName);
            }
        }

        var now = DateTimeOffset.UtcNow;
        var schedules = new List<ControlSchedule>();
        var scheduleNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in document.Schedules ?? [])
        {
            var name = DefinitionValidation.RequiredName(entry?.Name, Limits.MaxNameLength, "定时任务");
            if (!scheduleNames.Add(name))
            {
                throw new ArgumentException($"定时任务「{name}」重复出现。");
            }
            if (entry is null || !Enum.IsDefined(entry.Kind))
            {
                throw new ArgumentException($"定时任务「{name}」的类型不受支持。");
            }

            DateTimeOffset? runAtUtc = null;
            if (entry.Kind == ScheduleKind.Once)
            {
                runAtUtc = entry.RunAtUtc
                    ?? throw new ArgumentException($"一次性任务「{name}」缺少执行时间。");
            }
            else if (entry.WeekdayMask is < 1 or > 127 ||
                     entry.LocalTime < TimeSpan.Zero ||
                     entry.LocalTime >= TimeSpan.FromDays(1))
            {
                throw new ArgumentException($"每周任务「{name}」需要选择重复日与执行时间。");
            }

            var targets = ResolveTargets(entry.Targets, mappingsByTarget, $"定时任务「{name}」");
            // 已过期的一次性任务在导入时停用，避免恢复配置后立即补发。
            var enabled = entry.Enabled && (entry.Kind != ScheduleKind.Once || runAtUtc > now);
            var groupId = Guid.NewGuid();
            foreach (var target in targets)
            {
                var schedule = new ControlSchedule
                {
                    GroupId = groupId,
                    JoinMappingId = target.Mapping.Id,
                    RoomName = target.RoomName,
                    JoinName = target.Mapping.Name,
                    Enabled = enabled,
                };
                ScheduleService.ApplyDefinition(
                    schedule,
                    name,
                    entry.Kind,
                    runAtUtc,
                    entry.WeekdayMask,
                    entry.LocalTime,
                    siteTimeZone.TimeZone,
                    now,
                    enabled);
                schedules.Add(schedule);
            }
        }

        var manualTasks = new List<ManualTask>();
        var manualTargets = new List<ManualTaskTarget>();
        var manualTaskNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in document.ManualTasks ?? [])
        {
            var name = DefinitionValidation.RequiredName(entry?.Name, Limits.MaxNameLength, "手动任务");
            if (!manualTaskNames.Add(name))
            {
                throw new ArgumentException($"手动任务「{name}」重复出现。");
            }

            var targets = ResolveTargets(entry?.Targets, mappingsByTarget, $"手动任务「{name}」");
            var joinName = targets[0].Mapping.Name;
            if (targets.Any(target => !string.Equals(target.Mapping.Name, joinName, StringComparison.Ordinal)))
            {
                throw new ArgumentException($"手动任务「{name}」的目标必须使用同名控制点。");
            }

            var task = new ManualTask
            {
                Name = name,
                JoinName = joinName,
                ConfirmBeforeRun = entry!.ConfirmBeforeRun,
                SortOrder = manualTasks.Count,
            };
            manualTasks.Add(task);
            foreach (var target in targets)
            {
                manualTargets.Add(new ManualTaskTarget
                {
                    ManualTaskId = task.Id,
                    JoinMappingId = target.Mapping.Id,
                    RoomName = target.RoomName,
                    JoinName = target.Mapping.Name,
                });
            }
        }

        return new ImportPlan(
            BuildSettings(document.Branding),
            buildings,
            floors,
            rooms,
            controllers,
            joins,
            schedules,
            manualTasks,
            manualTargets);
    }

    private static SiteSettings BuildSettings(ConfigBranding? branding)
    {
        var (displayName, subtitle, logo) = DefinitionValidation.NormalizeBranding(
            branding?.DisplayName, branding?.Subtitle, branding?.LogoDataUrl);
        return new SiteSettings
        {
            Id = SiteSettings.SingletonId,
            DisplayName = displayName,
            Subtitle = subtitle,
            LogoDataUrl = logo,
        };
    }

    private static IReadOnlyList<(JoinMapping Mapping, string RoomName)> ResolveTargets(
        IReadOnlyList<ConfigTarget>? targets,
        IReadOnlyDictionary<
            (string Building, string Floor, string Room, string Join),
            (JoinMapping Mapping, string RoomName)> mappings,
        string owner)
    {
        if (targets is null || targets.Count == 0)
        {
            throw new ArgumentException($"{owner}至少需要一个控制点。");
        }

        var resolved = new List<(JoinMapping Mapping, string RoomName)>(targets.Count);
        var seen = new HashSet<Guid>();
        foreach (var target in targets)
        {
            if (target is null)
            {
                throw new ArgumentException($"{owner}包含无效的控制点。");
            }

            var key = (
                Building: target.Building?.Trim() ?? string.Empty,
                Floor: target.Floor?.Trim() ?? string.Empty,
                Room: target.Room?.Trim() ?? string.Empty,
                Join: target.Join?.Trim() ?? string.Empty);
            if (!mappings.TryGetValue(key, out var found))
            {
                throw new ArgumentException(
                    $"{owner}引用的控制点「{key.Building} · {key.Floor} · {key.Room} · {key.Join}」不在配置文件的教室配置中。");
            }
            if (seen.Add(found.Mapping.Id))
            {
                resolved.Add(found);
            }
        }

        return resolved;
    }

    private sealed record ImportPlan(
        SiteSettings Settings,
        IReadOnlyList<Building> Buildings,
        IReadOnlyList<Floor> Floors,
        IReadOnlyList<Room> Rooms,
        IReadOnlyList<Controller> Controllers,
        IReadOnlyList<JoinMapping> Joins,
        IReadOnlyList<ControlSchedule> Schedules,
        IReadOnlyList<ManualTask> ManualTasks,
        IReadOnlyList<ManualTaskTarget> ManualTargets);
}
