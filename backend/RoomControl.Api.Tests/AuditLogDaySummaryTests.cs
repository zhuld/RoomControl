using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证有记录日期的汇总按调用方时区归并自然日。</summary>
public sealed class AuditLogDaySummaryTests
{
    /// <summary>执行Groups Timestamps By Caller Time Zone的具体处理。</summary>
    [Fact]
    public void GroupsTimestampsByCallerTimeZone()
    {
        // baseUtc：新创建的 base Utc UTC 时间。
        var baseUtc = new DateTimeOffset(2026, 11, 23, 16, 30, 0, TimeSpan.Zero);

        // summary：保存summary值。
        var summary = AuditLogDaySummary.Build(
            [
                // 东八区已是次日 00:30。
                baseUtc,
                baseUtc.AddHours(9),
                baseUtc.AddDays(-1),
                new DateTimeOffset(2026, 11, 23, 3, 0, 0, TimeSpan.Zero),
            ],
            TimeSpan.FromHours(8));

        Assert.Equal(2, summary.Count);
        Assert.Equal(new AuditLogDayCount("2026-11-24", 2), summary[0]);
        Assert.Equal(new AuditLogDayCount("2026-11-23", 2), summary[1]);
    }

    /// <summary>执行Negative Offset Moves Early Morning Log To Previous Day的具体处理。</summary>
    [Fact]
    public void NegativeOffsetMovesEarlyMorningLogToPreviousDay()
    {
        // timestamp：保存timestamp值。
        var timestamp = new DateTimeOffset(2026, 11, 23, 2, 0, 0, TimeSpan.Zero);

        // summary：保存summary值。
        var summary = AuditLogDaySummary.Build([timestamp], TimeSpan.FromHours(-5));

        Assert.Equal([new AuditLogDayCount("2026-11-22", 1)], summary);
    }

    /// <summary>执行Returns Empty When No Logs的具体处理。</summary>
    [Fact]
    public void ReturnsEmptyWhenNoLogs()
    {
        Assert.Empty(AuditLogDaySummary.Build([], TimeSpan.Zero));
    }
}
