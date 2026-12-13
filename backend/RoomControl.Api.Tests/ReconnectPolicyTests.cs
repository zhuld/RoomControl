using RoomControl.Gateway;

namespace RoomControl.Api.Tests;

/// <summary>验证重连退避的指数增长、上限以及配置错误的分钟级重试。</summary>
public sealed class ReconnectPolicyTests
{
    [Fact]
    public void Next_TransientFailure_GrowsExponentiallyWithinJitterRange()
    {
        var current = TimeSpan.FromSeconds(2);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var expectedBase = Math.Min(current.TotalSeconds * 2, 30);
            var next = ReconnectPolicy.Next(current, configurationError: false);

            Assert.InRange(next.TotalSeconds, expectedBase * 0.85, expectedBase * 1.15);
            current = TimeSpan.FromSeconds(expectedBase);
        }

        Assert.InRange(
            ReconnectPolicy.Next(TimeSpan.FromSeconds(30), configurationError: false).TotalSeconds,
            25.5,
            34.5);
    }

    [Fact]
    public void Next_ConfigurationFailure_UsesMinuteScaleRetry()
    {
        var next = ReconnectPolicy.Next(TimeSpan.FromSeconds(2), configurationError: true);

        Assert.InRange(next.TotalSeconds, 51, 69);
    }
}
