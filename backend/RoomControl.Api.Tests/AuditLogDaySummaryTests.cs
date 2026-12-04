using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证有记录日期的汇总按调用方时区归并自然日。</summary>
public sealed class AuditLogDaySummaryTests
{
    [Fact]
    public void GroupsTimestampsByCallerTimeZone()
    {
        var baseUtc = new DateTimeOffset(2026, 11, 23, 16, 30, 0, TimeSpan.Zero);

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

    [Fact]
    public void NegativeOffsetMovesEarlyMorningLogToPreviousDay()
    {
        var timestamp = new DateTimeOffset(2026, 11, 23, 2, 0, 0, TimeSpan.Zero);

        var summary = AuditLogDaySummary.Build([timestamp], TimeSpan.FromHours(-5));

        Assert.Equal([new AuditLogDayCount("2026-11-22", 1)], summary);
    }

    [Fact]
    public void ReturnsEmptyWhenNoLogs()
    {
        Assert.Empty(AuditLogDaySummary.Build([], TimeSpan.Zero));
    }
}
