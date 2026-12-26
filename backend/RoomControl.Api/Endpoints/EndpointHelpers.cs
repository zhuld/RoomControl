using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>端点共用的校验、映射与级联清理逻辑。</summary>
internal static class EndpointHelpers
{
    /// <summary>执行static的具体处理。</summary>
    internal static (string Name, DateTimeOffset? RunAtUtc) ValidateScheduleDefinition(
        ScheduleDefinitionRequest request,
        SiteTimeZone siteTimeZone)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > Limits.MaxNameLength)
        {
            throw new ArgumentException($"任务名称必填且不能超过 {Limits.MaxNameLength} 个字符。");
        }
        if (!Enum.IsDefined(request.Kind))
        {
            throw new ArgumentException("不支持的任务类型。");
        }
        if (request.JoinMappingIds is null || request.JoinMappingIds.Count == 0)
        {
            throw new ArgumentException("至少需要选择一个控制点。");
        }

        // runAtUtc：run At Utc UTC 时间。
        DateTimeOffset? runAtUtc = null;
        if (request.Kind == ScheduleKind.Once)
        {
            if (request.RunAtLocal is null)
            {
                throw new ArgumentException("一次性任务需要填写执行时间。");
            }

            // 界面上填写的是站点本地墙上时间，按 Site:TimeZoneId 转换为 UTC 后存储与调度。
            runAtUtc = siteTimeZone.ToUtc(request.RunAtLocal.Value);
            if (runAtUtc <= DateTimeOffset.UtcNow)
            {
                throw new ArgumentException("一次性任务的执行时间必须晚于当前时间。");
            }
        }
        if (request.Kind == ScheduleKind.Weekly &&
            (request.WeekdayMask is < 1 or > 127 ||
             request.LocalTime < TimeSpan.Zero ||
             request.LocalTime >= TimeSpan.FromDays(1)))
        {
            throw new ArgumentException("每周任务需要选择重复日与执行时间。");
        }

        return (request.Name.Trim(), runAtUtc);
    }

    /// <summary>执行Ensure Version的具体处理。</summary>
    internal static void EnsureVersion(int currentVersion, int? requestedVersion)
    {
        // 未携带版本视为旧客户端，保持兼容；携带旧版本时拒绝覆盖他人修改。
        if (requestedVersion is { } version && version != currentVersion)
        {
            throw new ConflictException("数据已被其他用户修改，请刷新后重试。");
        }
    }

    /// <summary>执行static的具体处理。</summary>
    internal static (string Name, string Building, string Floor) NormalizeRoom(CreateRoomRequest request)
    {
        // name：用于匹配或展示的名称。
        var name = DefinitionValidation.RequiredName(request.Name, Limits.MaxNameLength, "教室");
        // building：保存building值。
        var building = request.Building?.Trim() ?? string.Empty;
        // floor：保存floor值。
        var floor = request.Floor?.Trim() ?? string.Empty;
        if (building.Length > Limits.MaxLocationNameLength || floor.Length > Limits.MaxLocationNameLength)
        {
            throw new ArgumentException($"楼栋与楼层名称不能超过 {Limits.MaxLocationNameLength} 个字符。");
        }

        return (name, building, floor);
    }

    /// <summary>执行Ensure Location的具体处理。</summary>
    internal static async Task EnsureLocationAsync(
        ControlDbContext db,
        string building,
        string floor,
        CancellationToken cancellationToken)
    {
        if (building.Length == 0 || floor.Length == 0)
        {
            throw new ArgumentException("请先在配置页选择楼栋与楼层。");
        }

        // exists：保存exists值。
        var exists = await db.Floors.AnyAsync(
            item => item.Name == floor && item.Building.Name == building,
            cancellationToken);
        if (!exists)
        {
            throw new ArgumentException("所选楼栋或楼层未在配置页中定义，请重新选择。");
        }
    }

    /// <summary>规范化Location Name并更新对象状态。</summary>
    internal static string NormalizeLocationName(string? name, string label) =>
        DefinitionValidation.RequiredName(name, Limits.MaxLocationNameLength, label);

    // 创建与更新中控共用同一套字段写入。
    internal static void ApplyControllerDefinition(
        Controller controller,
        ControllerAdapterOption adapterType,
        string host,
        int port,
        int ipid)
    {
        controller.AdapterType = adapterType.Key;
        controller.Name = adapterType.DisplayName;
        controller.Host = host.Trim();
        controller.Port = port;
        controller.Ipid = ipid;
    }

    // 创建与更新控制点共用同一套名称和发送 Join 冲突检查。
    internal static async Task<IResult?> FindJoinConflictAsync(
        ControlDbContext db,
        Guid controllerId,
        Guid? excludeMappingId,
        string name,
        int sendJoinNumber,
        CancellationToken cancellationToken,
        // kind：保存kind值。
        JoinKind kind = JoinKind.Digital)
    {
        // nameQuery：保存name Query值。
        IQueryable<JoinMapping> nameQuery = db.JoinMappings.Where(item =>
            item.ControllerId == controllerId &&
            item.Name == name);
        if (excludeMappingId is { } nameExcludeId)
        {
            nameQuery = nameQuery.Where(item => item.Id != nameExcludeId);
        }
        if (await nameQuery.AnyAsync(cancellationToken))
        {
            return JoinNameConflict(name);
        }

        // sendQuery：保存send Query值。
        IQueryable<JoinMapping> sendQuery = db.JoinMappings.AsNoTracking().Where(item =>
            item.ControllerId == controllerId &&
            item.Kind == kind &&
            item.SendJoinNumber == sendJoinNumber);
        if (excludeMappingId is { } sendExcludeId)
        {
            sendQuery = sendQuery.Where(item => item.Id != sendExcludeId);
        }
        // conflictingName：保存名称。
        var conflictingName = await sendQuery
            .Select(item => item.Name)
            .FirstOrDefaultAsync(cancellationToken);
        return conflictingName is null ? null : SendJoinConflict(sendJoinNumber, conflictingName);
    }

    // 创建与更新控制点共用同一套字段写入。
    internal static void ApplyJoinDefinition(
        JoinMapping mapping,
        string name,
        JoinMappingDefinitionRequest request)
    {
        mapping.Name = name;
        mapping.Kind = request.Kind ?? mapping.Kind;
        mapping.SendJoinNumber = request.SendJoinNumber;
        mapping.StateJoinNumber = request.StateJoinNumber;
        mapping.EnableJoinNumber = request.EnableJoinNumber ?? 0;
        mapping.ShowConfirmationPopup = request.ShowConfirmationPopup;
    }

    // 发送 Join 冲突属于表单输入错误，直接返回 409，避免以异常形式穿过请求管道。
    internal static IResult SendJoinConflict(int sendJoinNumber, string existingName) =>
        Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Operation cannot be completed",
            detail: $"发送 Join {sendJoinNumber} 已被控制点「{existingName}」占用，请改用其他发送 Join。");

    // 同一中控内控制点名称唯一，冲突时同样直接返回 409。
    internal static IResult JoinNameConflict(string existingName) =>
        Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Operation cannot be completed",
            detail: $"控制点「{existingName}」已存在，请使用其他名称。");

    // 用户不存在时返回带中文 detail 的 404，避免界面只能展示通用状态文案。
    internal static IResult UserNotFound() =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Not found",
            detail: "用户不存在，可能已被删除。");

    // 删除教室或中控前统一清理关联任务与状态快照。
    internal static async Task DeleteControllerDependentsAsync(
        ControlDbContext db,
        ScheduleService scheduleService,
        ManualTaskService manualTaskService,
        Guid controllerId,
        CancellationToken cancellationToken)
    {
        await scheduleService.DeleteForControllerAsync(controllerId, cancellationToken);
        await manualTaskService.DeleteForControllerAsync(controllerId, cancellationToken);
        // snapshots：保存snapshots值。
        var snapshots = await db.JoinSnapshots
            .Where(item => item.ControllerId == controllerId)
            .ToListAsync(cancellationToken);
        db.JoinSnapshots.RemoveRange(snapshots);
    }

    // 复制控制点前先清理目标教室中被覆盖的控制点及其任务，单点与整组复制共用。
    internal static async Task RemoveJoinMappingsAsync(
        ControlDbContext db,
        ScheduleService scheduleService,
        ManualTaskService manualTaskService,
        IReadOnlyCollection<JoinMapping> mappings,
        CancellationToken cancellationToken)
    {
        // mapping：当前循环迭代出的元素。
        foreach (var mapping in mappings)
        {
            await scheduleService.DeleteForJoinMappingAsync(mapping.Id, cancellationToken);
            await manualTaskService.DeleteForJoinMappingAsync(mapping.Id, cancellationToken);
            db.JoinMappings.Remove(mapping);
        }
    }

    /// <summary>执行Clone Mapping的具体处理。</summary>
    internal static JoinMapping CloneMapping(JoinMapping source, Guid targetControllerId, int sortOrder) =>
        new()
        {
            ControllerId = targetControllerId,
            Name = source.Name,
            Kind = source.Kind,
            SendJoinNumber = source.SendJoinNumber,
            StateJoinNumber = source.StateJoinNumber,
            EnableJoinNumber = source.EnableJoinNumber,
            ShowConfirmationPopup = source.ShowConfirmationPopup,
            SortOrder = sortOrder
        };

    // 单点复制与整组复制共用目标校验：排除来源、去重，并要求全部目标存在。
    internal static async Task<IReadOnlyList<Controller>> LoadCopyTargetControllersAsync(
        ControlDbContext db,
        IReadOnlyList<Guid>? controllerIds,
        Guid sourceControllerId,
        CancellationToken cancellationToken)
    {
        // targetIds：保存target Ids值。
        var targetIds = (controllerIds ?? [])
            .Distinct()
            .Where(id => id != sourceControllerId)
            .ToList();
        if (targetIds.Count == 0)
        {
            throw new ArgumentException("请至少选择一间其他教室。");
        }

        // targets：保存targets值。
        var targets = await db.Controllers
            .Where(controller => targetIds.Contains(controller.Id))
            .ToListAsync(cancellationToken);
        if (targets.Count != targetIds.Count)
        {
            throw new KeyNotFoundException("目标中控不存在，可能已被删除。");
        }

        // targets：保存targets值。
        return targets;
    }

    /// <summary>执行Schedule Group Payload的具体处理。</summary>
    internal static object ScheduleGroupPayload(Guid groupId, IReadOnlyList<ControlSchedule> schedules) => new
    {
        GroupId = groupId,
        TargetIds = schedules.Select(schedule => schedule.Id).ToArray(),
        schedules[0].Name,
        schedules[0].Kind,
        schedules[0].NextRunAtUtc
    };

    /// <summary>执行Manual Task Payload的具体处理。</summary>
    internal static object ManualTaskPayload(ManualTask task) => new
    {
        task.Id,
        task.Name,
        task.JoinName,
        task.ConfirmBeforeRun,
        task.SortOrder,
        task.Version,
        Targets = task.Targets
            .OrderBy(target => target.RoomName, StringComparer.Ordinal)
            .Select(target => new
            {
                target.Id,
                target.JoinMappingId,
                RoomId = target.JoinMapping?.Controller?.RoomId,
                target.RoomName,
                target.JoinName,
                ControllerId = target.JoinMapping?.ControllerId,
                IsOnline = target.JoinMapping?.Controller?.IsOnline ?? false
            })
    };

    /// <summary>执行Seed Locations的具体处理。</summary>
    internal static async Task SeedLocationsAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        // 升级旧数据库时，从已有教室字段补建楼栋/楼层选项；新库不预置空数据。
        if (await db.Buildings.AnyAsync(cancellationToken))
        {
            return;
        }

        // pairs：保存pairs值。
        var pairs = await db.Rooms.AsNoTracking()
            .Where(room => room.Building != "" && room.Floor != "")
            .Select(room => new { room.Building, room.Floor })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (pairs.Count == 0)
        {
            return;
        }

        // buildings：保存buildings值。
        var buildings = new Dictionary<string, Building>();
        // sortIndex：保存索引。
        var sortIndex = 0;
        // pair：当前循环迭代出的元素。
        foreach (var pair in pairs.OrderBy(item => item.Building).ThenBy(item => item.Floor))
        {
            if (!buildings.TryGetValue(pair.Building, out var building))
            {
                building = new Building { Name = pair.Building, SortOrder = sortIndex++ };
                buildings[pair.Building] = building;
                db.Buildings.Add(building);
            }

            if (building.Floors.All(floor => floor.Name != pair.Floor))
            {
                building.Floors.Add(new Floor { Name = pair.Floor });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

}
