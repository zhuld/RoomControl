namespace RoomControl.Gateway;

/// <summary>连接失败后的指数退避；随机抖动避免大量设备在同一时刻集中重连。</summary>
internal static class ReconnectPolicy
{
    /// <summary>网络重连指数退避允许的最长等待时间，为 30 秒。</summary>
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);
    /// <summary>配置错误时采用的固定重试等待时间，为 60 秒。</summary>
    private static readonly TimeSpan ConfigurationDelay = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 计算下一次重试延迟：配置错误使用 60 秒基准等待（防止无效配置高频重试），
    /// 网络错误将当前延迟翻倍并封顶 30 秒，最终统一叠加 ±15% 随机抖动。
    /// </summary>
    /// <param name="current">当前重试延迟；仅在网络错误时参与翻倍计算。</param>
    /// <param name="configurationError">本次失败是否属于重试无法自愈的配置错误。</param>
    /// <returns>下一次重试前应等待的时长。</returns>
    public static TimeSpan Next(TimeSpan current, bool configurationError)
    {
        // 配置类错误重试不会自愈，放慢到分钟级等待管理员修正；网络错误按指数退避。
        var baseDelay = configurationError
            ? ConfigurationDelay
            : TimeSpan.FromSeconds(Math.Min(current.TotalSeconds * 2, MaxDelay.TotalSeconds));
        return Jitter(baseDelay);
    }

    /// <summary>在基础延迟上施加 ±15% 随机抖动，以分散设备重连时刻。</summary>
    private static TimeSpan Jitter(TimeSpan value)
    {
        // ±15% 抖动足够打散同一批设备的同步重连，又不会明显拉长恢复时间。
        var factor = 0.85 + Random.Shared.NextDouble() * 0.3;
        return TimeSpan.FromSeconds(value.TotalSeconds * factor);
    }
}
