namespace RoomControl.Api.Services;

/// <summary>依据星期位掩码和本地时间计算下一次任务执行时刻。</summary>
/// <remarks>位掩码低 7 位对应 DayOfWeek（周日为最低位）；每周时间按站点本地墙上时间解释。</remarks>
public static class WeeklyScheduleCalculator
{
    /// <summary>
    /// 以站点时区从给定时刻之后搜索下一个匹配日期；未指定时区时沿用服务器本地时区。
    /// </summary>
    /// <param name="after">基准 UTC 时刻；返回结果严格晚于该时刻。</param>
    /// <param name="weekdayMask">星期位掩码，范围 1–127，位号与 DayOfWeek 一致。</param>
    /// <param name="localTime">站点本地执行时间，必须落在一天内。</param>
    /// <param name="timeZone">目标站点时区；为空时使用服务器本地时区。</param>
    /// <returns>下一次执行的 UTC 时刻。</returns>
    /// <exception cref="ArgumentOutOfRangeException">位掩码或本地时间超出合法范围时抛出。</exception>
    /// <exception cref="InvalidOperationException">一周内找不到合法候选时刻时抛出。</exception>
    public static DateTimeOffset GetNextOccurrence(
        DateTimeOffset after,
        int weekdayMask,
        TimeSpan localTime,
        // 目标站点时区；为空时回退服务器本地时区。
        TimeZoneInfo? timeZone = null)
    {
        var zone = timeZone ?? TimeZoneInfo.Local;
        if (weekdayMask is < 1 or > 127)
        {
            throw new ArgumentOutOfRangeException(nameof(weekdayMask));
        }

        if (localTime < TimeSpan.Zero || localTime >= TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(nameof(localTime));
        }

        // 将基准时刻转换到目标时区，从当天起最多搜索 8 个日期以覆盖跨周。
        var afterLocal = TimeZoneInfo.ConvertTime(after, zone);
        for (var daysAhead = 0; daysAhead < 8; daysAhead++)
        {
            var date = afterLocal.Date.AddDays(daysAhead);
            // 构造不带时区的候选本地时间，按位掩码判断星期几。
            var localDateTime = DateTime.SpecifyKind(date.Add(localTime), DateTimeKind.Unspecified);
            // 跳过未选中的星期以及夏令时切换中被跳过的本地时间。
            var dayBit = 1 << (int)localDateTime.DayOfWeek;
            if ((weekdayMask & dayBit) == 0 || zone.IsInvalidTime(localDateTime))
            {
                continue;
            }

            // 候选时刻必须严格晚于 after，再转换为 UTC 返回。
            var next = new DateTimeOffset(localDateTime, zone.GetUtcOffset(localDateTime));
            if (next > after)
            {
                return next.ToUniversalTime();
            }
        }

        throw new InvalidOperationException("无法计算下一次每周任务执行时间。");
    }
}
