namespace RoomControl.Api.Models;

/// <summary>按用户名持久化的登录失败记录；重启后锁定仍然有效。</summary>
public sealed class LoginAttempt
{
    /// <summary>用户名（主键，已规范化并限制长度）。</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>当前失败窗口内的连续失败次数。</summary>
    public int FailureCount { get; set; }

    /// <summary>最近一次登录失败时间（UTC）。</summary>
    public DateTimeOffset LastFailureAtUtc { get; set; }

    /// <summary>锁定截止时间（UTC）；未锁定时为默认值。</summary>
    public DateTimeOffset LockedUntilUtc { get; set; }

    /// <summary>记录最后更新时间（UTC）。</summary>
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
