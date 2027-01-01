namespace RoomControl.Api.Realtime;

/// <summary>
/// 单条连接的客户端消息配额：固定窗口内限制入站消息数量，
/// 防止已认证连接高速刷订阅或 ping 消耗数据库查询与 CPU。每条连接独立计数，只由接收循环单线程调用。
/// </summary>
public sealed class RealtimeMessageBudget
{
    /// <summary>统计窗口长度（秒）。</summary>
    public const int WindowSeconds = 10;

    /// <summary>单个窗口内允许的最大客户端消息数；心跳 pong 与订阅请求都计入。</summary>
    public const int MaxMessagesPerWindow = 60;

    private readonly long _windowTicks = TimeSpan.FromSeconds(WindowSeconds).Ticks;
    private long _windowStartTicks;
    private int _count;

    /// <summary>尝试为当前消息消耗一个配额。</summary>
    /// <param name="now">当前 UTC 时间。</param>
    /// <returns>本窗口仍有配额时返回 true；超出配额时返回 false。</returns>
    public bool TryConsume(DateTimeOffset now)
    {
        var ticks = now.UtcTicks;
        if (_windowStartTicks == 0 || ticks - _windowStartTicks >= _windowTicks)
        {
            _windowStartTicks = ticks;
            _count = 1;
            return true;
        }

        if (_count >= MaxMessagesPerWindow)
        {
            return false;
        }

        _count++;
        return true;
    }
}
