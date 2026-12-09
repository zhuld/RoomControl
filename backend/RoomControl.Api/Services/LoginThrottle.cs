using System.Collections.Concurrent;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>
/// 按账号限制连续登录失败。登录页会公开列出用户名，仅靠按 IP 限流无法阻止针对已知账号的爆破。
/// 不存在的用户名同样计数，避免通过锁定行为判断账号是否存在。
/// </summary>
public sealed class LoginThrottle
{
    /// <summary>连续失败达到该次数后触发锁定。</summary>
    public const int MaxFailures = 5;
    /// <summary>失败计数的滑动时间窗口。</summary>
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    /// <summary>触发锁定后的锁定时长。</summary>
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);
    /// <summary>字典条目数超过该阈值时执行过期清理。</summary>
    private const int PruneThreshold = 10_000;

    /// <summary>按账号存储的失败尝试记录。</summary>
    private readonly ConcurrentDictionary<string, Attempts> _attempts = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>时间提供器，用于获取当前 UTC 时间。</summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>创建登录失败限流器。</summary>
    /// <param name="timeProvider">时间提供器。</param>
    public LoginThrottle(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    /// <summary>判断指定账号当前是否处于锁定状态。</summary>
    /// <param name="username">账号名。</param>
    /// <returns>若被锁定返回 <c>true</c>。</returns>
    public bool IsBlocked(string? username)
    {
        // 查询不创建记录，避免探测任意用户名就持续扩大字典。
        var key = Normalize(username);
        if (key.Length == 0 || !_attempts.TryGetValue(key, out var attempts))
        {
            return false;
        }

        lock (attempts)
        {
            return attempts.LockedUntil > _timeProvider.GetUtcNow();
        }
    }

    /// <summary>记录一次登录失败，达到阈值后锁定账号。</summary>
    /// <param name="username">账号名。</param>
    public void RecordFailure(string? username)
    {
        var key = Normalize(username);
        if (key.Length == 0)
        {
            return;
        }

        // 每个账号单独加锁，保证并发失败请求不会绕过阈值。
        var now = _timeProvider.GetUtcNow();
        var attempts = _attempts.GetOrAdd(key, _ => new Attempts());
        lock (attempts)
        {
            if (now - attempts.LastFailure > FailureWindow)
            {
                attempts.Count = 0;
            }

            attempts.Count++;
            attempts.LastFailure = now;
            if (attempts.Count >= MaxFailures)
            {
                attempts.Count = 0;
                attempts.LockedUntil = now + LockoutDuration;
            }
        }

        PruneIfNeeded(now);
    }

    /// <summary>认证成功后重置指定账号的失败计数与锁定状态。</summary>
    /// <param name="username">账号名。</param>
    public void Reset(string? username)
    {
        var key = Normalize(username);
        // 认证成功后清除失败计数与锁定状态。
        if (key.Length > 0)
        {
            _attempts.TryRemove(key, out _);
        }
    }

    /// <summary>在字典过大时清理过期的失败记录。</summary>
    /// <param name="now">当前 UTC 时间。</param>
    private void PruneIfNeeded(DateTimeOffset now)
    {
        if (_attempts.Count < PruneThreshold)
        {
            return;
        }

        // 仅在字典较大时清理过期项，避免每次失败都扫描全部账号。
        foreach (var pair in _attempts)
        {
            lock (pair.Value)
            {
                if (pair.Value.LockedUntil <= now && now - pair.Value.LastFailure > FailureWindow)
                {
                    _attempts.TryRemove(pair.Key, out _);
                }
            }
        }
    }

    /// <summary>规范化账号名并限制长度，避免超长用户名占用内存。</summary>
    /// <param name="username">原始账号名。</param>
    /// <returns>规范化后的键名。</returns>
    private static string Normalize(string? username)
    {
        var trimmed = username?.Trim() ?? string.Empty;
        // 词典键来自请求体，限制长度避免超长用户名占用内存。
        return trimmed.Length > Limits.MaxUsernameLength
            ? trimmed[..Limits.MaxUsernameLength]
            : trimmed;
    }

    /// <summary>单个账号的失败尝试状态。</summary>
    private sealed class Attempts
    {
        /// <summary>当前窗口内的失败次数。</summary>
        public int Count;
        /// <summary>最近一次失败的时间。</summary>
        public DateTimeOffset LastFailure;
        /// <summary>锁定截止时间。</summary>
        public DateTimeOffset LockedUntil;
    }
}
