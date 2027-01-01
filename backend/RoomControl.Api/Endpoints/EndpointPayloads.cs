using RoomControl.Api.Models;

namespace RoomControl.Api.Endpoints;

/// <summary>构造任务相关端点响应体。</summary>
internal static class EndpointPayloads
{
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
}
