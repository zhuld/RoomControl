using RoomControl.Api.Models;

namespace RoomControl.Api.Data;

/// <summary>计划任务的共用查询条件。</summary>
public static class ScheduleQueryExtensions
{
    /// <summary>
    /// 按组筛选任务目标；旧版单目标任务没有 GroupId，用目标自身 ID 作为组标识。
    /// </summary>
    /// <param name="schedules">待筛选的定时任务查询。</param>
    /// <param name="groupId">计划组 ID，或旧版单目标任务的记录 ID。</param>
    /// <returns>属于该组的任务目标查询。</returns>
    public static IQueryable<ControlSchedule> WhereGroup(this IQueryable<ControlSchedule> schedules, Guid groupId) =>
        schedules.Where(item => item.GroupId == groupId || (item.GroupId == null && item.Id == groupId));
}
