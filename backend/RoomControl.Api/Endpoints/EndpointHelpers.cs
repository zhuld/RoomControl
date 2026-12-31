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
    /// <summary>校验定时任务定义并规范化名称；一次性任务会把站点本地时间转换为 UTC。</summary>
    /// <param name="request">任务定义表单。</param>
    /// <param name="siteTimeZone">站点时区，用于把 <see cref="ScheduleDefinitionRequest.RunAtLocal"/> 转为 UTC。</param>
    /// <returns>去除首尾空白后的任务名称，以及一次性任务的 UTC 执行时间（每周任务为 <c>null</c>）。</returns>
    /// <exception cref="ArgumentException">名称为空/过长、任务类型无效、未选择控制点、一次性任务时间缺失或已过期，或每周任务掩码/时间非法。</exception>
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
        // WeekdayMask 使用 7 位掩码（bit0 周一 … bit6 周日），LocalTime 限定在一天内。
        if (request.Kind == ScheduleKind.Weekly &&
            (request.WeekdayMask is < 1 or > 127 ||
             request.LocalTime < TimeSpan.Zero ||
             request.LocalTime >= TimeSpan.FromDays(1)))
        {
            throw new ArgumentException("每周任务需要选择重复日与执行时间。");
        }

        return (request.Name.Trim(), runAtUtc);
    }

    /// <summary>乐观并发校验：客户端携带的版本必须等于当前版本，否则拒绝覆盖并抛出冲突异常。</summary>
    /// <param name="requestedVersion">客户端提交的版本；为 <c>null</c> 表示旧客户端未携带版本，保持兼容不做校验。</param>
    /// <exception cref="ConflictException">携带的版本与当前版本不一致，对应 HTTP 409。</exception>
    internal static void EnsureVersion(int currentVersion, int? requestedVersion)
    {
        // 未携带版本视为旧客户端，保持兼容；携带旧版本时拒绝覆盖他人修改。
        if (requestedVersion is { } version && version != currentVersion)
        {
            throw new ConflictException("数据已被其他用户修改，请刷新后重试。");
        }
    }

    /// <summary>规范化创建/更新教室请求中的名称、楼栋与楼层，缺少楼栋或楼层时保留为空串。</summary>
    /// <exception cref="ArgumentException">教室名称为空/过长，或楼栋/楼层名称超过长度限制。</exception>
    internal static (string Name, string Building, string Floor) NormalizeRoom(CreateRoomRequest request)
    {
        var name = DefinitionValidation.RequiredName(request.Name, Limits.MaxNameLength, "教室");
        var building = request.Building?.Trim() ?? string.Empty;
        var floor = request.Floor?.Trim() ?? string.Empty;
        if (building.Length > Limits.MaxLocationNameLength || floor.Length > Limits.MaxLocationNameLength)
        {
            throw new ArgumentException($"楼栋与楼层名称不能超过 {Limits.MaxLocationNameLength} 个字符。");
        }

        return (name, building, floor);
    }

    /// <summary>校验教室所选的楼栋与楼层已存在于位置配置中，否则拒绝保存。</summary>
    /// <exception cref="ArgumentException">楼栋或楼层为空，或在配置页中找不到对应组合。</exception>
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

        // 楼栋与楼层按名称关联教室，因此同时按二者名称校验存在性。
        var exists = await db.Floors.AnyAsync(
            item => item.Name == floor && item.Building.Name == building,
            cancellationToken);
        if (!exists)
        {
            throw new ArgumentException("所选楼栋或楼层未在配置页中定义，请重新选择。");
        }
    }

    /// <summary>校验并规范化楼栋或楼层名称（必填、去除首尾空白、限制最大长度）。</summary>
    internal static string NormalizeLocationName(string? name, string label) =>
        DefinitionValidation.RequiredName(name, Limits.MaxLocationNameLength, label);

    /// <summary>创建与更新中控共用同一套字段写入：名称固定取适配器展示名，主机地址会去除首尾空白。</summary>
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

    /// <summary>创建与更新控制点共用的冲突检查：检查同一中控内控制点名称唯一，以及同类型发送 Join 未被占用。</summary>
    /// <param name="excludeMappingId">更新时排除自身记录；新建时传 <c>null</c>。</param>
    /// <param name="kind">控制点类型；发送 Join 仅在相同类型内判重。</param>
    /// <returns>存在冲突时返回可直接作为端点结果的 409 Problem，否则返回 <c>null</c>。</returns>
    internal static async Task<IResult?> FindJoinConflictAsync(
        ControlDbContext db,
        Guid controllerId,
        Guid? excludeMappingId,
        string name,
        int sendJoinNumber,
        CancellationToken cancellationToken,
        JoinKind kind = JoinKind.Digital)
    {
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

        // 发送 Join 冲突按类型隔离（数字/模拟/串口各自独立编号空间）。
        IQueryable<JoinMapping> sendQuery = db.JoinMappings.AsNoTracking().Where(item =>
            item.ControllerId == controllerId &&
            item.Kind == kind &&
            item.SendJoinNumber == sendJoinNumber);
        if (excludeMappingId is { } sendExcludeId)
        {
            sendQuery = sendQuery.Where(item => item.Id != sendExcludeId);
        }
        var conflictingName = await sendQuery
            .Select(item => item.Name)
            .FirstOrDefaultAsync(cancellationToken);
        return conflictingName is null ? null : SendJoinConflict(sendJoinNumber, conflictingName);
    }

    /// <summary>创建与更新控制点共用的字段写入：类型缺省时保留原类型，使能 Join 缺省时置为 0。</summary>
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

    /// <summary>构造发送 Join 已被占用的 409 响应，直接作为端点结果返回而不抛出异常。</summary>
    internal static IResult SendJoinConflict(int sendJoinNumber, string existingName) =>
        Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Operation cannot be completed",
            detail: $"发送 Join {sendJoinNumber} 已被控制点「{existingName}」占用，请改用其他发送 Join。");

    /// <summary>构造同一中控内控制点重名的 409 响应。</summary>
    internal static IResult JoinNameConflict(string existingName) =>
        Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Operation cannot be completed",
            detail: $"控制点「{existingName}」已存在，请使用其他名称。");

    /// <summary>构造用户不存在或已删除的 404 响应，附带中文 detail 供界面直接展示。</summary>
    internal static IResult UserNotFound() =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Not found",
            detail: "用户不存在，可能已被删除。");

    /// <summary>删除教室或中控前统一清理关联的定时任务、手动任务及控制点状态快照；不负责保存上下文。</summary>
    internal static async Task DeleteControllerDependentsAsync(
        ControlDbContext db,
        ScheduleService scheduleService,
        ManualTaskService manualTaskService,
        Guid controllerId,
        CancellationToken cancellationToken)
    {
        await scheduleService.DeleteForControllerAsync(controllerId, cancellationToken);
        await manualTaskService.DeleteForControllerAsync(controllerId, cancellationToken);
        var snapshots = await db.JoinSnapshots
            .Where(item => item.ControllerId == controllerId)
            .ToListAsync(cancellationToken);
        db.JoinSnapshots.RemoveRange(snapshots);
    }

    /// <summary>复制控制点前清理目标教室中被覆盖的控制点：先解除其关联的定时/手动任务，再从上下文移除映射。</summary>
    internal static async Task RemoveJoinMappingsAsync(
        ControlDbContext db,
        ScheduleService scheduleService,
        ManualTaskService manualTaskService,
        IReadOnlyCollection<JoinMapping> mappings,
        CancellationToken cancellationToken)
    {
        foreach (var mapping in mappings)
        {
            await scheduleService.DeleteForJoinMappingAsync(mapping.Id, cancellationToken);
            await manualTaskService.DeleteForJoinMappingAsync(mapping.Id, cancellationToken);
            db.JoinMappings.Remove(mapping);
        }
    }

    /// <summary>复制控制点定义到目标中控的新映射（不复制 Id、版本与状态快照），名称和 Join 编号保持不变。</summary>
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

    /// <summary>单点复制与整组复制共用的目标校验：排除来源中控、去重，并要求全部目标中控存在。</summary>
    /// <returns>按请求去重后的目标中控列表（顺序不保证与请求一致）。</returns>
    /// <exception cref="ArgumentException">没有选择除来源外的任何目标教室。</exception>
    /// <exception cref="KeyNotFoundException">部分目标中控不存在。</exception>
    internal static async Task<IReadOnlyList<Controller>> LoadCopyTargetControllersAsync(
        ControlDbContext db,
        IReadOnlyList<Guid>? controllerIds,
        Guid sourceControllerId,
        CancellationToken cancellationToken)
    {
        var targetIds = (controllerIds ?? [])
            .Distinct()
            .Where(id => id != sourceControllerId)
            .ToList();
        if (targetIds.Count == 0)
        {
            throw new ArgumentException("请至少选择一间其他教室。");
        }

        var targets = await db.Controllers
            .Where(controller => targetIds.Contains(controller.Id))
            .ToListAsync(cancellationToken);
        if (targets.Count != targetIds.Count)
        {
            throw new KeyNotFoundException("目标中控不存在，可能已被删除。");
        }

        return targets;
    }

    /// <summary>构造定时任务组创建/更新后的响应体，组内各目标共享名称、类型与下次执行时间。</summary>
    internal static object ScheduleGroupPayload(Guid groupId, IReadOnlyList<ControlSchedule> schedules) => new
    {
        GroupId = groupId,
        TargetIds = schedules.Select(schedule => schedule.Id).ToArray(),
        schedules[0].Name,
        schedules[0].Kind,
        schedules[0].NextRunAtUtc
    };

    /// <summary>构造手动任务响应体，目标按教室名称排序并附带教室、中控及在线状态信息。</summary>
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

    /// <summary>升级旧库时依据已有教室的楼栋/楼层字段补建位置选项；仅在尚未配置任何楼栋时执行。</summary>
    internal static async Task SeedLocationsAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        // 升级旧数据库时，从已有教室字段补建楼栋/楼层选项；新库不预置空数据。
        if (await db.Buildings.AnyAsync(cancellationToken))
        {
            return;
        }

        var pairs = await db.Rooms.AsNoTracking()
            .Where(room => room.Building != "" && room.Floor != "")
            .Select(room => new { room.Building, room.Floor })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (pairs.Count == 0)
        {
            return;
        }

        var buildings = new Dictionary<string, Building>();
        var sortIndex = 0;
        // 按名称排序生成稳定的初始顺序，同一楼栋只创建一次，楼层按去重后加入。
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
