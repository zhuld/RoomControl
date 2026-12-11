using Microsoft.Extensions.Configuration;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证站点时区解析与墙上时间到 UTC 的转换。</summary>
public sealed class SiteTimeZoneTests
{
    private static readonly TimeZoneInfo PlusEight =
        TimeZoneInfo.CreateCustomTimeZone("Test+08", TimeSpan.FromHours(8), "Test+08", "Test+08");

    [Fact]
    public void ToUtc_ConvertsSiteWallTimeToUtc()
    {
        var siteTimeZone = SiteTimeZone.ForTimeZone(PlusEight);

        var utc = siteTimeZone.ToUtc(new DateTime(2026, 11, 18, 8, 30, 0));

        Assert.Equal(new DateTimeOffset(2026, 11, 18, 0, 30, 0, TimeSpan.Zero), utc);
    }

    [Fact]
    public void Constructor_UsesServerLocalZoneWhenNotConfigured()
    {
        var configuration = new ConfigurationBuilder().Build();

        var siteTimeZone = new SiteTimeZone(configuration);

        Assert.Equal(TimeZoneInfo.Local.Id, siteTimeZone.Id);
    }

    [Fact]
    public void Constructor_RejectsUnknownZone()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Site:TimeZoneId"] = "Not/A-TimeZone"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => new SiteTimeZone(configuration));
    }
}
