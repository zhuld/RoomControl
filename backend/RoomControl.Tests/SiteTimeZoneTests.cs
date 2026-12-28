using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证站点时区解析与墙上时间到 UTC 的转换。</summary>
public sealed class SiteTimeZoneTests
{
    /// <summary>保存用于Plus Eight的类型级状态。</summary>
    private static readonly TimeZoneInfo PlusEight =
        TimeZoneInfo.CreateCustomTimeZone("Test+08", TimeSpan.FromHours(8), "Test+08", "Test+08");

    /// <summary>执行To Utc_Converts Site Wall Time To Utc的具体处理。</summary>
    [Fact]
    public void ToUtc_ConvertsSiteWallTimeToUtc()
    {
        // siteTimeZone：保存site Time Zone值。
        var siteTimeZone = SiteTimeZone.ForTimeZone(PlusEight);

        // utc：保存utc值。
        var utc = siteTimeZone.ToUtc(new DateTime(2026, 11, 18, 8, 30, 0));

        Assert.Equal(new DateTimeOffset(2026, 11, 18, 0, 30, 0, TimeSpan.Zero), utc);
    }

    /// <summary>执行Constructor_Uses Server Local Zone When Not Configured的具体处理。</summary>
    [Fact]
    public void Constructor_UsesServerLocalZoneWhenNotConfigured()
    {
        // configuration：保存configuration值。
        var configuration = new ConfigurationBuilder().Build();

        // siteTimeZone：保存site Time Zone值。
        var siteTimeZone = new SiteTimeZone(configuration);

        Assert.Equal(TimeZoneInfo.Local.Id, siteTimeZone.Id);
    }

    /// <summary>执行Constructor_Rejects Unknown Zone的具体处理。</summary>
    [Fact]
    public void Constructor_RejectsUnknownZone()
    {
        // configuration：保存configuration值。
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:TimeZoneId"] = "Not/A-TimeZone"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => new SiteTimeZone(configuration));
    }
}
