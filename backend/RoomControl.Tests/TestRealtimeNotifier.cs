using RoomControl.Api.Services;

namespace RoomControl.Tests;

/// <summary>测试用实时推送器：记录最近一次推送的目标、事件名、载荷与令牌，并可模拟推送失败。</summary>
internal sealed class TestRealtimeNotifier : IRealtimeNotifier
{
    /// <summary>非空时推送返回该异常，用于验证推送失败不影响已落库状态。</summary>
    public Exception? Failure { get; init; }

    /// <summary>最近一次推送的教室主键。</summary>
    public Guid? LastRoomId { get; private set; }

    /// <summary>最近一次推送的事件名。</summary>
    public string? LastEventName { get; private set; }

    /// <summary>最近一次推送的事件载荷。</summary>
    public object? LastPayload { get; private set; }

    /// <summary>最近一次推送使用的取消令牌。</summary>
    public CancellationToken LastToken { get; private set; }

    /// <summary>最近一次推送的中控通讯主键。</summary>
    public Guid? LastTrafficControllerId { get; private set; }

    /// <summary>最近一次推送的通讯记录。</summary>
    public ControllerTrafficEntry? LastTrafficEntry { get; private set; }

    /// <summary>教室事件推送累计次数。</summary>
    public int RoomPublishCount { get; private set; }

    /// <summary>中控通讯推送累计次数。</summary>
    public int TrafficPublishCount { get; private set; }

    /// <inheritdoc />
    public Task PublishToRoomAsync(
        Guid roomId,
        string eventName,
        object payload,
        CancellationToken cancellationToken = default)
    {
        LastRoomId = roomId;
        LastEventName = eventName;
        LastPayload = payload;
        LastToken = cancellationToken;
        RoomPublishCount++;
        return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
    }

    /// <inheritdoc />
    public Task PublishToControllerTrafficAsync(
        Guid controllerId,
        ControllerTrafficEntry entry,
        CancellationToken cancellationToken = default)
    {
        LastTrafficControllerId = controllerId;
        LastTrafficEntry = entry;
        LastToken = cancellationToken;
        TrafficPublishCount++;
        return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
    }
}
