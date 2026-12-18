using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Hubs;

/// <summary>按房间分组推送实时状态；连接加入或离开分组前重新验证账号有效性。</summary>
[Authorize]
public sealed class ControlHub : Hub
{
    private readonly UserService _userService;

    public ControlHub(
        /// <summary>用户服务，用于校验当前账号。</summary>
        UserService userService)
    {
        _userService = userService;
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
            Groups.AddToGroupAsync(Context.ConnectionId, ControllerTrafficMonitor.GroupName(controllerId)));

    /// <summary>取消订阅中控通讯；任何已登录账号都可清理自己的订阅。</summary>
    public Task UnsubscribeControllerTraffic(Guid controllerId) =>
        WithActiveUserAsync(() =>
            Groups.RemoveFromGroupAsync(Context.ConnectionId, ControllerTrafficMonitor.GroupName(controllerId)));

    /// <summary>
    /// 长连接只在握手时校验 Cookie：账号被禁用或删除后，在这里断开而不是继续推送状态。
    /// </summary>
    private Task WithActiveUserAsync(Func<Task> action)
    {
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

    private bool IsCurrentSession(string? username) =>
        IsCurrentSession(username, out _);

    private bool IsCurrentSession(string? username, out UserRole? role)
    {
        role = null;
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        var session = _userService.GetActiveSession(username);
        if (session is null)
        {
            return false;
        }

        var cookieStamp = Context.User?.FindFirst(UserService.SecurityStampClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(cookieStamp) ||
            !string.Equals(cookieStamp, session.Value.SecurityStamp, StringComparison.Ordinal))
        {
            return false;
        }

        role = session.Value.Role;
        return true;
    }
}
