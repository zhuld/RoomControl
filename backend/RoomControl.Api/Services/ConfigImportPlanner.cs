using RoomControl.Api.Contracts;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>校验配置文档并构建待写入数据库的实体计划，不触碰数据库。</summary>
internal sealed class ConfigImportPlanner(
    ICameraSecretProtector secretProtector,
    SiteTimeZone siteTimeZone)
{
    /// <summary>校验配置文档并构建待写入的实体计划；任何格式、重复或引用错误都会抛出 <see cref="ArgumentException"/>。</summary>
    /// <param name="document">导入的配置文档。</param>
    /// <returns>校验通过的导入计划。</returns>
    /// <remarks>
    /// 校验包括：版本匹配、楼栋/楼层/教室/任务/控制点名称唯一、位置定义完整、控制点发送 Join 不冲突、
    /// 定时任务目标与类型有效、手动任务目标同名控制点；摄像头密码在此处加密后再进入实体。
    /// </remarks>
    public ConfigImportPlan BuildPlan(ConfigDocument? document)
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
        // 名称与位置集合用于在导入阶段检测重复定义。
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
        var roomCameras = new List<RoomCamera>();
        var controllers = new List<Controller>();
        var joins = new List<JoinMapping>();
        // 以「楼栋/楼层/教室/控制点名称」为键，供任务目标按位置引用查找已构建的控制点。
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
            // 非空位置必须已在楼栋/楼层定义段中声明，避免教室挂到不存在的位置。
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
            // 摄像头配置统一经由 RoomCameraConfig 校验并加密密码，避免导入绕过路径与地址限制。
            // 新版文件使用 Cameras 列表；旧文件仅有 Camera 时按单路摄像头兼容导入。
            var cameraEntries = (entry?.Cameras ?? [])
                .Where(camera => camera is not null)
                .Cast<ConfigCamera>()
                .ToList();
            if (cameraEntries.Count == 0 && entry?.Camera is { } singleCamera)
                cameraEntries.Add(singleCamera);
            var cameraNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var cameraIndex = 0; cameraIndex < cameraEntries.Count; cameraIndex++)
            {
                var cameraEntry = cameraEntries[cameraIndex];
                var cameraName = string.IsNullOrWhiteSpace(cameraEntry.Name)
                    ? $"摄像头 {cameraIndex + 1}"
                    : cameraEntry.Name.Trim();
                if (cameraName.Length > Limits.MaxNameLength)
                {
                    throw new ArgumentException(
                        $"教室「{roomName}」的摄像头名称不能超过 {Limits.MaxNameLength} 个字符。");
                }
                if (!cameraNames.Add(cameraName))
                {
                    throw new ArgumentException($"教室「{roomName}」的摄像头「{cameraName}」重复出现。");
                }
                var camera = new RoomCamera
                {
                    RoomId = room.Id,
                    Name = cameraName,
                    SortOrder = cameraIndex
                };
                if (!string.IsNullOrWhiteSpace(cameraEntry.RtspUrl))
                {
                    RoomCameraConfig.ApplyRtsp(
                        camera,
                        cameraEntry.RtspUrl,
                        cameraEntry.Username,
                        cameraEntry.Password,
                        secretProtector,
                        subject: $"教室「{roomName}」");
                }
                else
                {
                    RoomCameraConfig.ApplyLegacy(
                        camera,
                        cameraEntry.Host,
                        cameraEntry.Port,
                        cameraEntry.Channel,
                        cameraEntry.Stream,
                        cameraEntry.Username,
                        cameraEntry.Password,
                        secretProtector,
                        subject: $"教室「{roomName}」");
                    if (camera.RtspUrl.Length > 0)
                    {
                        // 保留旧配置中的端口、通道与码流元数据，保证导出可往返。
                        camera.Port = cameraEntry.Port;
                        camera.Channel = cameraEntry.Channel;
                        camera.Stream = cameraEntry.Stream;
                    }
                }
                if (camera.RtspUrl.Length > 0)
                {
                    roomCameras.Add(camera);
                    room.Cameras.Add(camera);
                }
            }
            // 镜像首选摄像头到教室旧字段，兼容旧代码与旧版导出。
            RoomCameraResolver.SyncLegacy(room);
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

            // 同一控制器内控制点名称唯一，且同类型发送 Join 不能重复，否则控制台无法区分指令。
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
        // 定时任务名称全局唯一；每个任务的目标解析为具体控制点后按教室展开成多条记录。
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

            // 一次性任务必须有执行时间；每周任务要求 7 位星期掩码（1–127）与合法的当日时间。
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
            // 同一任务的所有目标共享 GroupId，暂停/恢复/删除时作为一组处理。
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
            // 手动任务跨教室批量执行时，各教室使用的控制点名称必须一致。
            var joinName = targets[0].Mapping.Name;
            if (targets.Any(target => !string.Equals(target.Mapping.Name, joinName, StringComparison.Ordinal)))
            {
                throw new ArgumentException($"手动任务「{name}」的目标必须使用同名控制点。");
            }

            // 文件名中的顺序即导入后的展示顺序，按数组顺序赋 SortOrder。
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

        return new ConfigImportPlan(
            BuildSettings(document.Branding),
            buildings,
            floors,
            rooms,
            roomCameras,
            controllers,
            joins,
            schedules,
            manualTasks,
            manualTargets);
    }

    /// <summary>规范化品牌信息并构造站点设置实体。</summary>
    /// <param name="branding">配置文件中的品牌信息，可为空。</param>
    /// <returns>仅含品牌字段的站点设置实体。</returns>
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

    /// <summary>把任务的目标位置引用解析为已构建的控制点映射，并按映射主键去重。</summary>
    /// <param name="targets">配置文档中的目标引用列表。</param>
    /// <param name="mappings">按位置索引的已构建控制点映射。</param>
    /// <param name="owner">错误信息中的所属任务描述。</param>
    /// <returns>去重后的目标解析结果。</returns>
    /// <exception cref="ArgumentException">目标为空、未定义或引用了不存在的控制点。</exception>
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
        // 同一任务重复引用同一控制点时只保留一次。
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
}

/// <summary>导入计划：一次导入校验通过后待写入的全部实体，只有所有校验通过才会落库。</summary>
internal sealed record ConfigImportPlan(
    SiteSettings Settings,
    IReadOnlyList<Building> Buildings,
    IReadOnlyList<Floor> Floors,
    IReadOnlyList<Room> Rooms,
    IReadOnlyList<RoomCamera> Cameras,
    IReadOnlyList<Controller> Controllers,
    IReadOnlyList<JoinMapping> Joins,
    IReadOnlyList<ControlSchedule> Schedules,
    IReadOnlyList<ManualTask> ManualTasks,
    IReadOnlyList<ManualTaskTarget> ManualTargets);
