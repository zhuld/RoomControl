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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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

    private void Revalidate()
    {
        using var scope = scopeFactory.CreateScope();
        var userService = scope.ServiceProvider.GetRequiredService<UserService>();
        var sessions = new Dictionary<string, (bool IsValid, bool IsAdmin)>(StringComparer.Ordinal);
        connections.RemoveInvalid((username, securityStamp) =>
        {
            if (sessions.TryGetValue(username, out var cached))
            {
                return cached;
            }

            var session = userService.GetActiveSession(username);
            var valid = false;
            var isAdmin = false;
            if (session is { } active)
            {
                valid = string.IsNullOrEmpty(securityStamp) ||
                    string.Equals(securityStamp, active.SecurityStamp, StringComparison.Ordinal);
                isAdmin = valid && active.Role == UserRole.Admin;
            }

            var result = (valid, isAdmin);
            sessions[username] = result;
            return result;
        });
    }
}
