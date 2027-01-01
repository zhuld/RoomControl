namespace RoomControl.Api.Services;

/// <summary>业务层向实时客户端推送事件的入口；不依赖具体传输实现，便于替换实时通道。</summary>
public interface IRealtimeNotifier
{
    /// <summary>向订阅指定教室的客户端推送一个事件。</summary>
    /// <param name="roomId">教室主键。</param>
    /// <param name="eventName">事件名，取自 <see cref="Realtime.RealtimeEvents"/>。</param>
    /// <param name="payload">事件载荷，按 JSON 驼峰命名序列化。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task PublishToRoomAsync(
        Guid roomId,
        string eventName,
        object payload,
        CancellationToken cancellationToken = default);

    /// <summary>向订阅指定中控通讯的管理员客户端推送一条通讯记录。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="entry">已格式化的通讯记录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task PublishToControllerTrafficAsync(
        Guid controllerId,
        ControllerTrafficEntry entry,
        CancellationToken cancellationToken = default);
}
