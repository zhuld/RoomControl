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
    IMediaService recordings,
    MediaOperationCoordinator mediaCoordinator,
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
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // settings：异步操作返回的 当前加载或待保存的设置。
        var settings = await db.SiteSettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);

        // buildings：保存buildings值。
        var buildings = await db.Buildings.AsNoTracking()
            .Include(building => building.Floors)
            .OrderBy(building => building.SortOrder)
            .ThenBy(building => building.Name)
            .ToListAsync(cancellationToken);

        // rooms：保存rooms值。
        var rooms = await db.Rooms.AsNoTracking()
            .Include(room => room.Controller)
            .ThenInclude(controller => controller!.JoinMappings)
            .OrderBy(room => room.Building)
            .ThenBy(room => room.Floor)
            .ThenBy(room => room.Name)
            .ToListAsync(cancellationToken);

        // schedules：保存schedules值。
        var schedules = await db.Schedules.AsNoTracking()
            .Include(schedule => schedule.JoinMapping)
            .ThenInclude(mapping => mapping!.Controller)
            .ThenInclude(controller => controller.Room)
            .OrderBy(schedule => schedule.Name)
            .ThenBy(schedule => schedule.RoomName)
            .ToListAsync(cancellationToken);

        // manualTasks：保存manual Tasks值。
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
        => await mediaCoordinator.RunExclusiveAsync(() => ReplaceCoreAsync(document, cancellationToken), cancellationToken);

    /// <summary>执行Replace Core的具体处理。</summary>
    private async Task<ConfigImportSummary> ReplaceCoreAsync(ConfigDocument? document, CancellationToken cancellationToken)
    {
        // plan：保存plan值。
        var plan = BuildPlan(document, secretProtector, siteTimeZone);

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 旧任务删除后 Quartz Job 仍会按原计划触发，先记下 ID 供导入完成后清理。
        var previousScheduleIds = await db.Schedules.AsNoTracking()
            .Select(schedule => schedule.Id)
            .ToListAsync(cancellationToken);
        // previousCameraRoomIds：保存previous Camera Room Ids值。
        var previousCameraRoomIds = await db.Rooms.AsNoTracking()
            .Where(room => room.CameraRtspUrl != string.Empty || room.CameraHost != string.Empty)
            .Select(room => room.Id)
            .ToListAsync(cancellationToken);
        // allRoomIds：保存all Room Ids值。
        var allRoomIds = await db.Rooms.AsNoTracking().Select(room => room.Id).ToArrayAsync(cancellationToken);
        await recordings.TrashRoomsAsync(allRoomIds, cancellationToken);
        // roomId：当前循环迭代出的元素。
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

            // settings：异步操作返回的 当前加载或待保存的设置。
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
            // scheduler：保存scheduler值。
            var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
            // scheduleId：当前循环迭代出的元素。
            foreach (var scheduleId in previousScheduleIds)
            {
                await scheduler.DeleteJob(new JobKey(scheduleId.ToString()), cancellationToken);
            }
            // 按导入后的定义重建调度；过期的一次性任务已在导入时停用，不会补发。
            await scheduleService.RestoreAsync(cancellationToken);
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Failed to rebuild schedule jobs after configuration import.");
        }

        // summary：保存summary值。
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
        // summary：保存summary值。
        return summary;
    }

    /// <summary>执行Export Schedules的具体处理。</summary>
    private static IReadOnlyList<ConfigSchedule> ExportSchedules(IReadOnlyList<ControlSchedule> schedules)
    {
        // result：新创建的 本次操作产生的结果。
        var result = new List<ConfigSchedule>();
        // 同一计划任务的多间教室共享 GroupId，导出时合并回一个任务。
        foreach (var group in schedules.GroupBy(schedule => schedule.GroupId ?? schedule.Id))
        {
            // rows：保存rows值。
            var rows = group
                .Select(schedule => (Schedule: schedule, Target: ToTarget(schedule.JoinMapping)))
                .Where(row => row.Target is not null)
                .ToList();
            if (rows.Count == 0)
            {
                continue;
            }

            // first：保存first值。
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

        // result：本次操作产生的结果。
        return result;
    }

    /// <summary>执行To Target的具体处理。</summary>
    private static ConfigTarget? ToTarget(JoinMapping? mapping)
    {
        // room：当前关联的教室。
        var room = mapping?.Controller?.Room;
        return mapping is null || room is null
            ? null
            : new ConfigTarget(room.Building, room.Floor, room.Name, mapping.Name);
    }

    /// <summary>执行构造Plan处理。</summary>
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

        // buildings：保存buildings值。
        var buildings = new List<Building>();
        // floors：保存floors值。
        var floors = new List<Floor>();
        // buildingNames：保存building Names值。
        var buildingNames = new HashSet<string>(StringComparer.Ordinal);
        // locationKeys：保存location Keys值。
        var locationKeys = new HashSet<(string Building, string Floor)>();
        // entry：当前循环迭代出的元素。
        foreach (var entry in document.Buildings ?? [])
        {
            // buildingName：保存名称。
            var buildingName = DefinitionValidation.RequiredName(entry?.Name, Limits.MaxLocationNameLength, "楼栋");
            if (!buildingNames.Add(buildingName))
            {
                throw new ArgumentException($"楼栋「{buildingName}」重复出现。");
            }

            // building：保存building值。
            var building = new Building
            {
                Name = buildingName,
                SortOrder = entry?.SortOrder ?? buildings.Count
            };
            buildings.Add(building);
            // floorNames：保存floor Names值。
            var floorNames = new HashSet<string>(StringComparer.Ordinal);
            // floorEntry：当前循环迭代出的元素。
            foreach (var floorEntry in entry?.Floors ?? [])
            {
                // floorName：保存名称。
                var floorName = DefinitionValidation.RequiredName(floorEntry, Limits.MaxLocationNameLength, "楼层");
                if (!floorNames.Add(floorName))
                {
                    throw new ArgumentException($"楼栋「{buildingName}」下的楼层「{floorName}」重复出现。");
                }

                locationKeys.Add((buildingName, floorName));
                floors.Add(new Floor { BuildingId = building.Id, Name = floorName });
            }
        }

        // rooms：保存rooms值。
        var rooms = new List<Room>();
        // controllers：保存controllers值。
        var controllers = new List<Controller>();
        // joins：保存joins值。
        var joins = new List<JoinMapping>();
        // mappingsByTarget：保存mappings By Target值。
        var mappingsByTarget = new Dictionary<
            (string Building, string Floor, string Room, string Join),
            (JoinMapping Mapping, string RoomName)>();
        // roomKeys：保存room Keys值。
        var roomKeys = new HashSet<(string Building, string Floor, string Room)>();
        // entry：当前循环迭代出的元素。
        foreach (var entry in document.Rooms ?? [])
        {
            // roomName：保存名称。
            var roomName = DefinitionValidation.RequiredName(entry?.Name, Limits.MaxNameLength, "教室");
            // buildingName：保存名称。
            var buildingName = entry?.Building?.Trim() ?? string.Empty;
            // floorName：保存名称。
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

            // room：新创建的 当前关联的教室。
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

            // adapterType：保存adapter Type值。
            var adapterType = DefinitionValidation.ValidateController(
                controllerEntry.AdapterType,
                controllerEntry.Host,
                controllerEntry.Port,
                controllerEntry.Ipid,
                subject: $"教室「{roomName}」");

            // controller：新创建的 当前控制器对象。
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

            // joinNames：保存join Names值。
            var joinNames = new HashSet<string>(StringComparer.Ordinal);
            // sendJoinNumbers：保存send Join Numbers值。
            var sendJoinNumbers = new HashSet<(JoinKind Kind, int Number)>();
            // sortOrder：保存sort Order值。
            var sortOrder = 0;
            // joinEntry：当前循环迭代出的元素。
            foreach (var joinEntry in controllerEntry.Joins ?? [])
            {
                // joinName：保存名称。
                var joinName = DefinitionValidation.ValidateJoin(
                    joinEntry?.Name,
                    joinEntry?.SendJoinNumber ?? 0,
                    joinEntry?.StateJoinNumber ?? 0,
                    joinEntry?.EnableJoinNumber,
                    subject: $"教室「{roomName}」",
                    kind: joinEntry?.Kind ?? JoinKind.Digital);
                // joinKind：保存join Kind值。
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

                // mapping：保存mapping值。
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

        // now：保存now值。
        var now = DateTimeOffset.UtcNow;
        // schedules：保存schedules值。
        var schedules = new List<ControlSchedule>();
        // scheduleNames：保存schedule Names值。
        var scheduleNames = new HashSet<string>(StringComparer.Ordinal);
        // entry：当前循环迭代出的元素。
        foreach (var entry in document.Schedules ?? [])
        {
            // name：用于匹配或展示的名称。
            var name = DefinitionValidation.RequiredName(entry?.Name, Limits.MaxNameLength, "定时任务");
            if (!scheduleNames.Add(name))
            {
                throw new ArgumentException($"定时任务「{name}」重复出现。");
            }
            if (entry is null || !Enum.IsDefined(entry.Kind))
            {
                throw new ArgumentException($"定时任务「{name}」的类型不受支持。");
            }

            // runAtUtc：run At Utc UTC 时间。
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

            // targets：保存targets值。
            var targets = ResolveTargets(entry.Targets, mappingsByTarget, $"定时任务「{name}」");
            // 已过期的一次性任务在导入时停用，避免恢复配置后立即补发。
            var enabled = entry.Enabled && (entry.Kind != ScheduleKind.Once || runAtUtc > now);
            // groupId：group Id唯一标识。
            var groupId = Guid.NewGuid();
            // target：当前循环迭代出的元素。
            foreach (var target in targets)
            {
                // schedule：新创建的 当前计划或计划项。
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

        // manualTasks：保存manual Tasks值。
        var manualTasks = new List<ManualTask>();
        // manualTargets：保存manual Targets值。
        var manualTargets = new List<ManualTaskTarget>();
        // manualTaskNames：保存manual Task Names值。
        var manualTaskNames = new HashSet<string>(StringComparer.Ordinal);
        // entry：当前循环迭代出的元素。
        foreach (var entry in document.ManualTasks ?? [])
        {
            // name：用于匹配或展示的名称。
            var name = DefinitionValidation.RequiredName(entry?.Name, Limits.MaxNameLength, "手动任务");
            if (!manualTaskNames.Add(name))
            {
                throw new ArgumentException($"手动任务「{name}」重复出现。");
            }

            // targets：保存targets值。
            var targets = ResolveTargets(entry?.Targets, mappingsByTarget, $"手动任务「{name}」");
            // joinName：保存名称。
            var joinName = targets[0].Mapping.Name;
            if (targets.Any(target => !string.Equals(target.Mapping.Name, joinName, StringComparison.Ordinal)))
            {
                throw new ArgumentException($"手动任务「{name}」的目标必须使用同名控制点。");
            }

            // task：新创建的 当前待执行或正在执行的任务。
            var task = new ManualTask
            {
                Name = name,
                JoinName = joinName,
                ConfirmBeforeRun = entry!.ConfirmBeforeRun,
                SortOrder = manualTasks.Count,
            };
            manualTasks.Add(task);
            // target：当前循环迭代出的元素。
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

    /// <summary>执行构造Settings处理。</summary>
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

        // resolved：保存resolved值。
        var resolved = new List<(JoinMapping Mapping, string RoomName)>(targets.Count);
        // seen：保存seen值。
        var seen = new HashSet<Guid>();
        // target：当前循环迭代出的元素。
        foreach (var target in targets)
        {
            if (target is null)
            {
                throw new ArgumentException($"{owner}包含无效的控制点。");
            }

            // key：用于查找、加密或签名的键。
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

        // resolved：保存resolved值。
        return resolved;
    }

    /// <summary>表示Import Plan相关的数据和职责。</summary>
    /// <summary>执行Import Plan的具体处理。</summary>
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
