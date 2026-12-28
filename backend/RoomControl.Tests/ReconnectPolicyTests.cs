using RoomControl.Gateway;

namespace RoomControl.Api.Tests;

/// <summary>验证重连退避的指数增长、上限以及配置错误的分钟级重试。</summary>
public sealed class ReconnectPolicyTests
{
    /// <summary>执行Next_Transient Failure_Grows Exponentially Within Jitter Range的具体处理。</summary>
    [Fact]
    public void Next_TransientFailure_GrowsExponentiallyWithinJitterRange()
    {
        // current：保存current值。
        var current = TimeSpan.FromSeconds(2);
        // attempt：循环使用的局部状态或迭代变量。
        for (var attempt = 0; attempt < 8; attempt++)
        {
            // expectedBase：保存expected Base值。
            var expectedBase = Math.Min(current.TotalSeconds * 2, 30);
            // next：保存next值。
            var next = ReconnectPolicy.Next(current, configurationError: false);

            Assert.InRange(next.TotalSeconds, expectedBase * 0.85, expectedBase * 1.15);
            current = TimeSpan.FromSeconds(expectedBase);
        }

        Assert.InRange(
            ReconnectPolicy.Next(TimeSpan.FromSeconds(30), configurationError: false).TotalSeconds,
            25.5,
            34.5);
    }

    /// <summary>执行Next_Configuration Failure_Uses Minute Scale Retry的具体处理。</summary>
    [Fact]
    public void Next_ConfigurationFailure_UsesMinuteScaleRetry()
    {
        // next：保存next值。
        var next = ReconnectPolicy.Next(TimeSpan.FromSeconds(2), configurationError: true);

        Assert.InRange(next.TotalSeconds, 51, 69);
    }
}
