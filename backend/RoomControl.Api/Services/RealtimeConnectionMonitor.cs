using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>
/// 定期复核活动 SignalR 连接对应的账号状态和权限，断开失效连接。
/// 账号变更接口会立即断开相关连接，这里作为兜底防线。
/// </summary>
public sealed class RealtimeConnectionMonitor(
    RealtimeConnectionRegistry connections,
    IServiceScopeFactory scopeFactory,
    ILogger<RealtimeConnectionMonitor> logger) : BackgroundService
{
    /// <summary>复核间隔。</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    /// <summary>后台循环：按固定间隔复核活动连接，收到停止信号时正常退出。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 周期计时器；每次触发时全量复核一遍活动连接。
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (connections.Count == 0)
                {
                    continue;
                }

                try
                {
                    Revalidate();
                }
                // 单轮复核失败只记录告警，不中断后台服务，下一周期继续重试。
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "Failed to revalidate SignalR connections.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>加载当前活动账号状态，批量清理失效或权限不足的连接。</summary>
    private void Revalidate()
    {
        // 显式创建作用域，确保在后台线程中解析到独立的 UserService 与数据库上下文。
        using var scope = scopeFactory.CreateScope();
        // 从新作用域取得用户服务，以读取数据库中的最新会话状态。
        var userService = scope.ServiceProvider.GetRequiredService<UserService>();
        // 同一次复核内按用户名缓存结果，避免同一账号的多条连接重复查询数据库。
        var sessions = new Dictionary<string, (bool IsValid, bool IsAdmin)>(StringComparer.Ordinal);
        connections.RemoveInvalid((username, securityStamp) =>
        {
            if (sessions.TryGetValue(username, out var cached))
            {
                // 命中缓存时直接复用该账号本轮已确定的校验结论。
                return cached;
            }

            // 查询账号当前启用会话；账号停用或删除时返回 null。
            var session = userService.GetActiveSession(username);
            var valid = false;
            var isAdmin = false;
            if (session is { } active)
            {
                valid = string.IsNullOrEmpty(securityStamp) ||
                    string.Equals(securityStamp, active.SecurityStamp, StringComparison.Ordinal);
                // 仅当会话仍有效且角色为管理员时，才允许维持管理员专属订阅。
                isAdmin = valid && active.Role == UserRole.Admin;
            }

            // 缓存本账号的校验结果，供同账号其他连接复用。
            var result = (valid, isAdmin);
            sessions[username] = result;
            // 返回结果，RemoveInvalid 据此决定是否断开对应连接。
            return result;
        });
    }
}
