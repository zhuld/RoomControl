using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>定时任务后台留痕：自动执行按每条下发指令记录，停机错过的一次性任务按任务组记录一条。</summary>
internal static class ScheduleAudit
{
    /// <summary>自动执行动作的文本前缀。</summary>
    public const string ExecutedAction = "自动执行定时任务";
    /// <summary>平台停机期间错过的一次性任务动作文本。</summary>
    public const string MissedAction = "定时任务未自动执行（平台停机期间到期）";

    /// <summary>每条下发指令的动作文本，带上发送 Join 编号，便于与人工发送记录对照。</summary>
    /// <param name="sendJoinNumber">实际下发的发送 Join 编号。</param>
    /// <returns>带 Join 编号的审计动作文本。</returns>
    public static string FormatCommandAction(int sendJoinNumber) => $"{ExecutedAction} Join {sendJoinNumber}";

    /// <summary>逐教室的命令记录对象：教室、控制点与任务名称，任务删除后仍可识别来源。</summary>
    /// <param name="schedule">定时任务目标，包含名称快照。</param>
    /// <returns>用于命令审计日志的对象描述。</returns>
    public static string FormatCommandTarget(ControlSchedule schedule) =>
        $"教室「{schedule.RoomName}」· 控制点「{schedule.JoinName}」· 定时任务「{schedule.Name}」";

    /// <summary>判断当前目标是否为组内首个目标，并生成整组的可读对象名称。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="schedule">当前处理的任务目标。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>当前目标是否为组内负责写审计的最小 Id 目标，以及整组对象描述。</returns>
    public static async Task<(bool IsLeader, string Target)> ResolveGroupAsync(
        ControlDbContext db,
        ControlSchedule schedule,
        CancellationToken cancellationToken)
    {
        // 旧版单目标任务没有 GroupId，以自身 Id 视为独立组。
        var groupId = schedule.GroupId ?? schedule.Id;
        // 只投影组内任务 Id 与教室名，用于确定组长并生成组级描述。
        var group = await db.Schedules.AsNoTracking()
            .WhereGroup(groupId)
            .Select(item => new { item.Id, item.RoomName })
            .ToListAsync(cancellationToken);

        // 取组内最小任务 Id 作为唯一代表，同组其他任务不重复写审计。
        var leaderId = group.Count == 0 ? schedule.Id : group.Min(item => item.Id);
        // 过滤空名称并按序数排序，保证同组描述稳定一致。
        var roomNames = group
            .Select(item => item.RoomName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        // 按教室数量生成单间、多间或名称未知的可读范围描述。
        var scope = roomNames.Length switch
        {
            0 => "教室（名称未知）",
            1 => $"教室「{roomNames[0]}」",
            _ => $"教室「{roomNames[0]}」等 {roomNames.Length} 间",
        };
        return (leaderId == schedule.Id, $"{scope} · 定时任务「{schedule.Name}」");
    }
}
