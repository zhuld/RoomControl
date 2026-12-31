using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>
/// 按账号限制连续登录失败。登录页会公开列出用户名，仅靠按 IP 限流无法阻止针对已知账号的爆破。
/// 失败记录持久化到数据库，服务重启后锁定仍然有效；不存在的用户名同样计数，避免通过锁定行为判断账号是否存在。
/// </summary>
public sealed class LoginThrottle(
    IDbContextFactory<ControlDbContext> contextFactory,
    TimeProvider timeProvider)
{
    /// <summary>连续失败达到该次数后触发锁定。</summary>
    public const int MaxFailures = 5;
    /// <summary>失败计数的滑动时间窗口。</summary>
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    /// <summary>触发锁定后的锁定时长。</summary>
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);
    /// <summary>单进程内串行化写入，避免并发失败请求绕过阈值。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>失败写入计数；定期清理长期未再失败的账号，避免表无限增长。</summary>
    private long _writes;

    /// <summary>判断指定账号当前是否处于锁定状态。</summary>
    /// <param name="username">待检查的原始账号名，内部会规范化并截断。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>账号存在锁定记录且锁定截止时间晚于当前 UTC 时间时返回 true。</returns>
    /// <remarks>只读查询，不存在的账号不会创建记录，避免通过探测行为扩大表或泄露账号是否存在。</remarks>
    public async Task<bool> IsBlockedAsync(string? username, CancellationToken cancellationToken = default)
    {
        var key = Normalize(username);
        if (key.Length == 0)
        {
            return false;
        }

        // 查询不创建记录，避免探测任意用户名就持续扩大表。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var attempt = await db.LoginAttempts.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Username == key, cancellationToken);
        return attempt is not null && attempt.LockedUntilUtc > timeProvider.GetUtcNow();
    }

    /// <summary>记录一次登录失败，达到阈值后锁定账号。</summary>
    /// <param name="username">登录失败的原始账号名，内部会规范化并截断。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// 失败按滑动窗口累计：距上次失败超过 <see cref="FailureWindow"/> 时重新计数；累计达到 <see cref="MaxFailures"/>
    /// 后清零计数并锁定 <see cref="LockoutDuration"/>。进程内信号量串行化写入，多实例并发插入唯一键冲突时忽略本次写入。
    /// </remarks>
    public async Task RecordFailureAsync(string? username, CancellationToken cancellationToken = default)
    {
        var key = Normalize(username);
        if (key.Length == 0)
        {
            return;
        }

        // 串行化同进程内的读-改-写，避免并发失败请求互相覆盖导致绕过阈值。
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // 使用独立上下文执行本次事务，锁仅覆盖数据库读写期间。
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            // 使用注入的 TimeProvider 获取当前时间，便于测试窗口与锁定时长。
            var now = timeProvider.GetUtcNow();
            var attempt = await db.LoginAttempts
                .SingleOrDefaultAsync(item => item.Username == key, cancellationToken);
            if (attempt is null)
            {
                attempt = new LoginAttempt { Username = key };
                db.LoginAttempts.Add(attempt);
            }

            // 超过滑动窗口的旧失败不再累计，从 0 重新开始。
            if (now - attempt.LastFailureAtUtc > FailureWindow)
            {
                attempt.FailureCount = 0;
            }

            attempt.FailureCount++;
            attempt.LastFailureAtUtc = now;
            attempt.UpdatedAtUtc = now;
            // 达到阈值后清零计数并进入锁定期，锁定期满后可重新累计。
            if (attempt.FailureCount >= MaxFailures)
            {
                attempt.FailureCount = 0;
                attempt.LockedUntilUtc = now + LockoutDuration;
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (DatabaseErrorClassifier.IsUniqueConstraintViolation(exception))
            {
                // 极端并发下另一个实例已插入同一用户名；本次失败计数交给下一次请求重新累计。
            }

            // 每 500 次写入清理一次陈旧记录，避免随机枚举用户名导致表无限增长。
            if (Interlocked.Increment(ref _writes) % 500 == 0)
            {
                // 清理一天前且已过锁定期、再无新失败的记录（常见于随机枚举的用户名）。
                await db.LoginAttempts
                    .Where(item => item.LastFailureAtUtc < now.AddDays(-1) && item.LockedUntilUtc < now)
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>认证成功后清除指定账号的失败计数与锁定状态。</summary>
    /// <param name="username">认证成功的原始账号名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task ResetAsync(string? username, CancellationToken cancellationToken = default)
    {
        var key = Normalize(username);
        if (key.Length == 0)
        {
            return;
        }

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await db.LoginAttempts.Where(item => item.Username == key).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>规范化账号名并限制长度，避免超长用户名占用存储。</summary>
    /// <param name="username">原始账号名。</param>
    /// <returns>去除首尾空白并截断到最大长度后的账号键。</returns>
    private static string Normalize(string? username)
    {
        var trimmed = username?.Trim() ?? string.Empty;
        return trimmed.Length > Limits.MaxUsernameLength
            ? trimmed[..Limits.MaxUsernameLength]
            : trimmed;
    }
}