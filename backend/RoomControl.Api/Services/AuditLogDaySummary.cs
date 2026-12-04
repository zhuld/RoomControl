namespace RoomControl.Api.Services;

/// <summary>按调用方时区把日志时间戳归并到自然日，供日期选择器标记有记录的日期。</summary>
public static class AuditLogDaySummary
{
    public static IReadOnlyList<AuditLogDayCount> Build(IEnumerable<DateTimeOffset> occurredAtUtc, TimeSpan offset)
    {
        return occurredAtUtc
            .Select(timestamp => timestamp.ToOffset(offset).Date)
            .GroupBy(date => date)
            .OrderByDescending(group => group.Key)
            .Select(group => new AuditLogDayCount(group.Key.ToString("yyyy-MM-dd"), group.Count()))
            .ToArray();
    }
}

/// <param name="Date">调用方时区的日期，格式 <c>yyyy-MM-dd</c>。</param>
/// <param name="Count">当天的记录条数。</param>
public sealed record AuditLogDayCount(string Date, int Count);
