namespace RoomControl.Api.Services;

/// <summary>依据星期位掩码和本地时间计算下一次任务执行时刻。</summary>
public static class WeeklyScheduleCalculator
{
    /// <summary>
    /// 以站点时区从给定时刻之后搜索下一个匹配日期；未指定时区时沿用服务器本地时区。
    /// </summary>
    public static DateTimeOffset GetNextOccurrence(
        DateTimeOffset after,
        int weekdayMask,
        TimeSpan localTime,
        // timeZone：保存time Zone值。
        TimeZoneInfo? timeZone = null)
    {
        // zone：保存zone值。
        var zone = timeZone ?? TimeZoneInfo.Local;
        if (weekdayMask is < 1 or > 127)
        {
            throw new ArgumentOutOfRangeException(nameof(weekdayMask));
        }

        if (localTime < TimeSpan.Zero || localTime >= TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(nameof(localTime));
        }

        // afterLocal：保存after Local值。
        var afterLocal = TimeZoneInfo.ConvertTime(after, zone);
        // daysAhead：循环使用的局部状态或迭代变量。
        for (var daysAhead = 0; daysAhead < 8; daysAhead++)
        {
            // date：保存date值。
            var date = afterLocal.Date.AddDays(daysAhead);
            // localDateTime：保存local Date Time值。
            var localDateTime = DateTime.SpecifyKind(date.Add(localTime), DateTimeKind.Unspecified);
            // dayBit：保存day Bit值。
            var dayBit = 1 << (int)localDateTime.DayOfWeek;
            if ((weekdayMask & dayBit) == 0 || zone.IsInvalidTime(localDateTime))
            {
                continue;
            }

            // next：保存next值。
            var next = new DateTimeOffset(localDateTime, zone.GetUtcOffset(localDateTime));
            if (next > after)
            {
                return next.ToUniversalTime();
            }
        }

        throw new InvalidOperationException("无法计算下一次每周任务执行时间。");
    }
}
