using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>中控、控制点及其复制/删除操作的端点共用逻辑。</summary>
internal static class ControllerEndpointSupport
{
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
}
