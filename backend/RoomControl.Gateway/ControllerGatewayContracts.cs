namespace RoomControl.Gateway;

/// <summary>跨进程网关事件类型。</summary>
public enum ControllerGatewayEventKind
{
    /// <summary>收到 Join 状态更新，对应 <see cref="ControllerGatewayEvent.JoinUpdate"/>。</summary>
    JoinUpdated,
    /// <summary>全量状态回放结束，对应 <see cref="ControllerGatewayEvent.ReportedJoinNumbers"/>。</summary>
    StateRefreshCompleted,
    /// <summary>捕获到链路层原始收发，对应 <see cref="ControllerGatewayEvent.Traffic"/>。</summary>
    TrafficRecorded,
    /// <summary>连接上线或离线，对应 <see cref="ControllerGatewayEvent.IsOnline"/> 与 <see cref="ControllerGatewayEvent.Error"/>。</summary>
    ConnectionChanged,
    /// <summary>连接生命周期活动摘要，对应 <see cref="ControllerGatewayEvent.Activity"/>。</summary>
    ActivityRecorded
}

/// <summary>
/// 带单调序号的网关事件；按 <see cref="Kind"/> 仅填充对应负载字段，用于跨进程按序增量推送。
/// </summary>
public sealed record ControllerGatewayEvent(
    long Sequence,
    Guid ControllerId,
    ControllerGatewayEventKind Kind,
    AdapterJoinUpdate? JoinUpdate = null,
    IReadOnlyCollection<int>? ReportedJoinNumbers = null,
    AdapterTrafficFrame? Traffic = null,
    bool? IsOnline = null,
    string? Error = null,
    string? Activity = null);

/// <summary>单个中控的网关当前状态快照，包含在线状态与最近一次 Join 快照。</summary>
public sealed record ControllerGatewayStateSnapshot(
    Guid ControllerId,
    bool IsOnline,
    string? Error,
    IReadOnlyCollection<AdapterJoinUpdate> JoinUpdates,
    IReadOnlyCollection<int> ReportedJoinNumbers);

/// <summary>网关当前状态及其对应的事件序号。</summary>
public sealed record ControllerGatewaySnapshot(
    long Sequence,
    IReadOnlyCollection<ControllerGatewayStateSnapshot> Controllers);

/// <summary>事件轮询结果；历史窗口溢出时要求客户端重新读取快照。</summary>
public sealed record ControllerGatewayEventBatch(
    bool SnapshotRequired,
    ControllerGatewaySnapshot? Snapshot,
    IReadOnlyCollection<ControllerGatewayEvent> Events);
