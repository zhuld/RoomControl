using RoomControl.Api.Services;

namespace RoomControl.Api.Realtime;

/// <summary>把业务层的实时推送请求转换为本地 WebSocket 订阅组投递。</summary>
/// <param name="hub">维护订阅组并负责投递的实时中枢。</param>
public sealed class RealtimeNotifier(RealtimeHub hub) : IRealtimeNotifier
{
    /// <inheritdoc />
    public Task PublishToRoomAsync(
        Guid roomId,
        string eventName,
        object payload,
        CancellationToken cancellationToken = default)
    {
        hub.PublishToRoom(roomId, eventName, payload);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task PublishToControllerTrafficAsync(
        Guid controllerId,
        ControllerTrafficEntry entry,
        CancellationToken cancellationToken = default)
    {
        hub.PublishToControllerTraffic(controllerId, entry);
        return Task.CompletedTask;
    }
}
