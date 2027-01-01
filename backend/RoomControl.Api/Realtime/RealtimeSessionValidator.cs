using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Realtime;

/// <summary>按数据库当前会话状态校验实时连接：账号启用、安全戳一致且未超过绝对会话寿命。</summary>
public sealed class RealtimeSessionValidator(IServiceScopeFactory scopeFactory, IConfiguration configuration)
{
    /// <summary>校验连接对应的账号当前是否仍有有效会话。</summary>
    /// <param name="connection">待校验连接。</param>
    /// <param name="role">校验通过时输出数据库中的当前角色，否则输出 null。</param>
    /// <returns>会话仍有效时返回 true。</returns>
    public bool IsCurrentSession(RealtimeConnection connection, out UserRole? role)
    {
        role = null;
        // 每次校验使用独立作用域解析用户服务，避免长连接长期持有数据库上下文。
        using var scope = scopeFactory.CreateScope();
        var userService = scope.ServiceProvider.GetRequiredService<UserService>();
        // 账号被删除或禁用时 GetActiveSession 返回 null。
        var session = userService.GetActiveSession(connection.Username);
        if (session is null)
        {
            return false;
        }

        // 密码修改或重置会轮换安全戳，与连接登记时不一致即失效。
        if (string.IsNullOrWhiteSpace(connection.SecurityStamp) ||
            !string.Equals(connection.SecurityStamp, session.Value.SecurityStamp, StringComparison.Ordinal))
        {
            return false;
        }

        if (SessionLifetime.IsExpired(
                connection.SessionIssuedUnix,
                connection.ConnectedAtUtc,
                DateTimeOffset.UtcNow,
                SessionLifetime.GetAbsoluteLifetime(configuration)))
        {
            return false;
        }

        role = session.Value.Role;
        return true;
    }
}
