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

    /// <summary>执行执行Execute处理。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // timer：保存timer值。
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
                // exception：当前捕获并用于诊断的异常对象。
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

    /// <summary>执行Revalidate的具体处理。</summary>
    private void Revalidate()
    {
        // scope：保存scope值。
        using var scope = scopeFactory.CreateScope();
        // userService：user Service业务服务。
        var userService = scope.ServiceProvider.GetRequiredService<UserService>();
        // sessions：保存sessions值。
        var sessions = new Dictionary<string, (bool IsValid, bool IsAdmin)>(StringComparer.Ordinal);
        connections.RemoveInvalid((username, securityStamp) =>
        {
            if (sessions.TryGetValue(username, out var cached))
            {
                // cached：保存cached值。
                return cached;
            }

            // session：保存session值。
            var session = userService.GetActiveSession(username);
            // valid：保存布尔控制状态。
            var valid = false;
            // isAdmin：保存布尔控制状态。
            var isAdmin = false;
            if (session is { } active)
            {
                valid = string.IsNullOrEmpty(securityStamp) ||
                    string.Equals(securityStamp, active.SecurityStamp, StringComparison.Ordinal);
                isAdmin = valid && active.Role == UserRole.Admin;
            }

            // result：本次操作产生的结果。
            var result = (valid, isAdmin);
            sessions[username] = result;
            // result：本次操作产生的结果。
            return result;
        });
    }
}
