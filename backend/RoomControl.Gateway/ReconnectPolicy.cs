namespace RoomControl.Gateway;

/// <summary>连接失败后的指数退避；随机抖动避免大量设备在同一时刻集中重连。</summary>
internal static class ReconnectPolicy
{
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConfigurationDelay = TimeSpan.FromSeconds(60);

    public static TimeSpan Next(TimeSpan current, bool configurationError)
    {
        // 配置类错误重试不会自愈，放慢到分钟级等待管理员修正；网络错误按指数退避。
        var baseDelay = configurationError
            ? ConfigurationDelay
            : TimeSpan.FromSeconds(Math.Min(current.TotalSeconds * 2, MaxDelay.TotalSeconds));
        return Jitter(baseDelay);
    }

    private static TimeSpan Jitter(TimeSpan value)
    {
        // ±15% 抖动足够打散同一批设备的同步重连，又不会明显拉长恢复时间。
        var factor = 0.85 + Random.Shared.NextDouble() * 0.3;
        return TimeSpan.FromSeconds(value.TotalSeconds * factor);
    }
}
