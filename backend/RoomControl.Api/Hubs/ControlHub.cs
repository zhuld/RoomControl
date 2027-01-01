using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Hubs;

/// <summary>按房间分组推送实时状态；连接加入或离开分组前重新验证账号有效性。</summary>
[Authorize]
public sealed class ControlHub : Hub
{
    /// <summary>用于校验账号是否启用、当前角色与安全戳的用户服务。</summary>
    private readonly UserService _userService;
    /// <summary>实时连接登记表；未注册该服务时为空，跳过强制断开。</summary>
    private readonly RealtimeConnectionRegistry? _connections;
    /// <summary>可选配置，用于读取绝对会话寿命；测试直接构造时可为空并使用默认值。</summary>
    private readonly IConfiguration? _configuration;

    /// <summary>创建 ControlHub 实例。</summary>
    /// <param name="userService">用户服务，用于校验当前账号。</param>
    /// <param name="connections">可选的实时连接登记表。</param>
    /// <param name="configuration">可选配置。</param>
    public ControlHub(
        UserService userService,
        RealtimeConnectionRegistry? connections = null,
        IConfiguration? configuration = null)
    {
        _userService = userService;
        _connections = connections;
        _configuration = configuration;
    }

    /// <summary>登记连接，供账号变更时立即断开。</summary>
    /// <remarks>缺少用户名或登记后发现会话已失效时直接中止连接。</remarks>
    public override async Task OnConnectedAsync()
    {
        // 未携带认证身份的连接直接中止，不进入登记表。
        var username = Context.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            Context.Abort();
            return;
        }

        var connectedAtUtc = DateTimeOffset.UtcNow;
        Context.Items[SessionLifetime.ConnectionStartedItemKey] = connectedAtUtc;
        if (_connections is not null)
        {
            _connections.Register(
                Context.ConnectionId,
                username,
                Context.User?.FindFirst(UserService.SecurityStampClaimType)?.Value,
                SessionLifetime.GetIssuedUnix(Context.User),
                connectedAtUtc,
                Context.Abort);
            // 注册后再校验一次，避免账号在握手校验后、登记前被禁用而漏掉。
            if (!IsCurrentSession(username))
            {
                _connections.Unregister(Context.ConnectionId);
                Context.Abort();
                return;
            }
        }

        await base.OnConnectedAsync();
    }

    /// <summary>连接断开后删除登记。</summary>
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _connections?.Unregister(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>加入 <c>room:{roomId}</c> 分组，之后接收该教室的控制点状态与中控连接推送。</summary>
    public Task JoinRoom(Guid roomId) =>
        WithActiveUserAsync(() => Groups.AddToGroupAsync(Context.ConnectionId, $"room:{roomId}"));

    /// <summary>离开教室分组；离开后不再接收该教室的推送。</summary>
    public Task LeaveRoom(Guid roomId) =>
        WithActiveUserAsync(() => Groups.RemoveFromGroupAsync(Context.ConnectionId, $"room:{roomId}"));

    /// <summary>订阅指定中控的原始通讯；仅管理员可订阅。</summary>
    public Task SubscribeControllerTraffic(Guid controllerId) =>
        WithAdminUserAsync(() =>
        {
            _connections?.RequireAdmin(Context.ConnectionId);
            return Groups.AddToGroupAsync(Context.ConnectionId, ControllerTrafficMonitor.GroupName(controllerId));
        });

    /// <summary>取消订阅中控通讯；任何已登录账号都可清理自己的订阅。</summary>
    public Task UnsubscribeControllerTraffic(Guid controllerId) =>
        WithActiveUserAsync(() =>
            Groups.RemoveFromGroupAsync(Context.ConnectionId, ControllerTrafficMonitor.GroupName(controllerId)));

    /// <summary>
    /// 长连接只在握手时校验 Cookie：账号被禁用或删除后，在这里断开而不是继续推送状态。
    /// </summary>
    private Task WithActiveUserAsync(Func<Task> action)
    {
        // 每次分组操作前重新核对会话与安全戳，避免被禁用账号继续接收推送。
        var username = Context.User?.Identity?.Name;
        if (!IsCurrentSession(username))
        {
            Context.Abort();
            return Task.CompletedTask;
        }

        return action();
    }

    /// <summary>通讯数据包含设备原始报文，仅管理员可以订阅。</summary>
    private Task WithAdminUserAsync(Func<Task> action)
    {
        // 角色取自数据库中的当前会话，而不是握手时缓存的 Cookie 声明。
        var username = Context.User?.Identity?.Name;
        if (!IsCurrentSession(username, out var role))
        {
            Context.Abort();
            return Task.CompletedTask;
        }

        if (role != UserRole.Admin)
        {
            throw new HubException("只有管理员可以查看通讯数据。");
        }

        return action();
    }

    /// <summary>判断连接对应的账号当前是否仍有有效会话。</summary>
    /// <param name="username">连接对应的登录用户名。</param>
    /// <returns>账号启用且安全戳与连接一致时返回 <c>true</c>。</returns>
    private bool IsCurrentSession(string? username) =>
        IsCurrentSession(username, out _);

    /// <summary>校验账号会话与安全戳，并输出数据库中的当前角色。</summary>
    /// <param name="username">连接对应的登录用户名。</param>
    /// <param name="role">会话有效时为当前角色，否则为 <c>null</c>。</param>
    /// <returns>账号启用且安全戳与连接一致时返回 <c>true</c>。</returns>
    private bool IsCurrentSession(string? username, out UserRole? role)
    {
        role = null;
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        // 账号被删除或禁用时 GetActiveSession 返回 null。
        var session = _userService.GetActiveSession(username);
        if (session is null)
        {
            return false;
        }

        // 密码修改或重置会轮换安全戳，与连接不匹配时旧连接立即失效。
        var cookieStamp = Context.User?.FindFirst(UserService.SecurityStampClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(cookieStamp) ||
            !string.Equals(cookieStamp, session.Value.SecurityStamp, StringComparison.Ordinal))
        {
            return false;
        }

        var connectedAtUtc = Context.Items.TryGetValue(SessionLifetime.ConnectionStartedItemKey, out var started) &&
            started is DateTimeOffset startedAt
                ? startedAt
                : DateTimeOffset.UtcNow;
        if (SessionLifetime.IsExpired(
                SessionLifetime.GetIssuedUnix(Context.User),
                connectedAtUtc,
                DateTimeOffset.UtcNow,
                SessionLifetime.GetAbsoluteLifetime(_configuration)))
        {
            return false;
        }

        role = session.Value.Role;
        return true;
    }
}
