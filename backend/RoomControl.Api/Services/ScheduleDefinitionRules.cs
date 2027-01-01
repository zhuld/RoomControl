using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>定时任务定义的纯规则：字段写入、下一次执行时间、恢复校验与 Quartz 触发表达式。</summary>
internal static class ScheduleDefinitionRules
{
    /// <summary>写入任务定义并按启停状态重算下一次执行时间；配置导入复用同一套规则。</summary>
    public static void ApplyDefinition(
        ControlSchedule schedule,
        string name,
        ScheduleKind kind,
        DateTimeOffset? runAtUtc,
        int weekdayMask,
        TimeSpan localTime,
        TimeZoneInfo timeZone,
        DateTimeOffset now,
        bool enabled)
    {
        schedule.Name = name;
        schedule.Kind = kind;
        schedule.RunAtUtc = kind == ScheduleKind.Once ? runAtUtc : null;
        schedule.WeekdayMask = kind == ScheduleKind.Weekly ? weekdayMask : 0;
        schedule.LocalTime = kind == ScheduleKind.Weekly ? localTime : TimeSpan.Zero;
        schedule.NextRunAtUtc = !enabled
            ? null
            : kind == ScheduleKind.Once
                ? runAtUtc
                : WeeklyScheduleCalculator.GetNextOccurrence(now, weekdayMask, localTime, timeZone);
    }

    /// <summary>按映射创建启用状态的新任务目标；保留教室与 Join 名称快照。</summary>
    public static ControlSchedule NewSchedule(
        Guid groupId,
        JoinMapping mapping,
        string name,
        ScheduleKind kind,
        DateTimeOffset? runAtUtc,
        int weekdayMask,
        TimeSpan localTime,
        TimeZoneInfo timeZone)
    {
        // 保留教室和 Join 名称快照，使映射删除后历史任务仍可识别。
        var schedule = new ControlSchedule
        {
            GroupId = groupId,
            JoinMappingId = mapping.Id,
            JoinName = mapping.Name,
            RoomName = mapping.Controller.Room.Name,
            Enabled = true,
        };
        ApplyDefinition(
            schedule, name, kind, runAtUtc, weekdayMask, localTime, timeZone, DateTimeOffset.UtcNow, enabled: true);
        return schedule;
    }

    /// <summary>恢复任务时重算下一次执行时间；一次性任务的时间已过则拒绝恢复。</summary>
    public static void Resume(ControlSchedule schedule, TimeZoneInfo timeZone)
    {
        if (schedule.Kind == ScheduleKind.Once)
        {
            if (schedule.RunAtUtc is not { } runAt || runAt <= DateTimeOffset.UtcNow)
            {
                throw new ConflictException($"任务「{schedule.Name}」的一次性执行时间已过，请先修改执行时间再恢复。");
            }

            schedule.NextRunAtUtc = runAt;
        }
        else
        {
            schedule.NextRunAtUtc = WeeklyScheduleCalculator.GetNextOccurrence(
                DateTimeOffset.UtcNow,
                schedule.WeekdayMask,
                schedule.LocalTime,
                timeZone);
        }

        schedule.Enabled = true;
    }

    /// <summary>生成任务定义签名，用于判断数据库中的触发参数是否相对 Quartz Job 发生变化。</summary>
    public static string GetDefinitionSignature(ControlSchedule schedule) =>
        $"{(int)schedule.Kind}:{schedule.RunAtUtc?.UtcDateTime.Ticks}:{schedule.WeekdayMask}:{schedule.LocalTime.Ticks}";

    /// <summary>把星期位掩码与本地时间转换为 Quartz 的每周 Cron 表达式。</summary>
    public static string BuildWeeklyCron(int weekdayMask, TimeSpan localTime)
    {
        // Quartz 的星期编号从 1（周日）开始，而应用位掩码从 DayOfWeek 的 0 开始。
        var days = Enumerable.Range(0, 7)
            .Where(day => (weekdayMask & (1 << day)) != 0)
            .Select(day => (day + 1).ToString())
            .ToArray();
        return $"{localTime.Seconds} {localTime.Minutes} {localTime.Hours} ? * {string.Join(",", days)}";
    }
}
