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
    public async Task<bool> IsBlockedAsync(string? username, CancellationToken cancellationToken = default)
    {
        // key：用于查找、加密或签名的键。
        var key = Normalize(username);
        if (key.Length == 0)
        {
            return false;
        }

        // 查询不创建记录，避免探测任意用户名就持续扩大表。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // attempt：保存attempt值。
        var attempt = await db.LoginAttempts.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Username == key, cancellationToken);
        return attempt is not null && attempt.LockedUntilUtc > timeProvider.GetUtcNow();
    }

    /// <summary>记录一次登录失败，达到阈值后锁定账号。</summary>
    public async Task RecordFailureAsync(string? username, CancellationToken cancellationToken = default)
    {
        // key：用于查找、加密或签名的键。
        var key = Normalize(username);
        if (key.Length == 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
            await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
            // now：保存now值。
            var now = timeProvider.GetUtcNow();
            // attempt：保存attempt值。
            var attempt = await db.LoginAttempts
                .SingleOrDefaultAsync(item => item.Username == key, cancellationToken);
            if (attempt is null)
            {
                attempt = new LoginAttempt { Username = key };
                db.LoginAttempts.Add(attempt);
            }

            if (now - attempt.LastFailureAtUtc > FailureWindow)
            {
                attempt.FailureCount = 0;
            }

            attempt.FailureCount++;
            attempt.LastFailureAtUtc = now;
            attempt.UpdatedAtUtc = now;
            if (attempt.FailureCount >= MaxFailures)
            {
                attempt.FailureCount = 0;
                attempt.LockedUntilUtc = now + LockoutDuration;
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            // exception：当前捕获并用于诊断的异常对象。
            catch (DbUpdateException exception) when (DatabaseErrorClassifier.IsUniqueConstraintViolation(exception))
            {
                // 极端并发下另一个实例已插入同一用户名；本次失败计数交给下一次请求重新累计。
            }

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
    public async Task ResetAsync(string? username, CancellationToken cancellationToken = default)
    {
        // key：用于查找、加密或签名的键。
        var key = Normalize(username);
        if (key.Length == 0)
        {
            return;
        }

        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await db.LoginAttempts.Where(item => item.Username == key).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>规范化账号名并限制长度，避免超长用户名占用存储。</summary>
    private static string Normalize(string? username)
    {
        // trimmed：保存trimmed值。
        var trimmed = username?.Trim() ?? string.Empty;
        return trimmed.Length > Limits.MaxUsernameLength
            ? trimmed[..Limits.MaxUsernameLength]
            : trimmed;
    }
}