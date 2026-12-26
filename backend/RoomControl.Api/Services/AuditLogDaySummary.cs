using System.Globalization;

namespace RoomControl.Api.Services;

/// <summary>按调用方时区把日志时间戳归并到自然日，供日期选择器标记有记录的日期。</summary>
public static class AuditLogDaySummary
{
    /// <summary>
    /// 流式汇总日志记录数；内存中只保留每天的计数，适合长保留周期的日志表。
    /// </summary>
    /// <param name="occurredAtUtc">日志发生的 UTC 时间序列。</param>
    /// <param name="offset">调用方时区偏移。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>按日期降序排列的每日记录数。</returns>
    public static async Task<IReadOnlyList<AuditLogDayCount>> BuildAsync(
        IAsyncEnumerable<DateTimeOffset> occurredAtUtc,
        TimeSpan offset,
        CancellationToken cancellationToken)
    {
        // counts：保存counts值。
        var counts = new Dictionary<DateOnly, int>();
        await foreach (var timestamp in occurredAtUtc.WithCancellation(cancellationToken))
        {
            // date：保存date值。
            var date = DateOnly.FromDateTime(timestamp.ToOffset(offset).DateTime);
            counts[date] = counts.GetValueOrDefault(date) + 1;
        }

        return counts
            .OrderByDescending(pair => pair.Key)
            .Select(pair => new AuditLogDayCount(
                pair.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                pair.Value))
            .ToArray();
    }

    /// <summary>按自然日汇总日志记录数。</summary>
    /// <param name="occurredAtUtc">日志发生的 UTC 时间序列。</param>
    /// <param name="offset">调用方时区偏移。</param>
    /// <returns>按日期降序排列的每日记录数。</returns>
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
