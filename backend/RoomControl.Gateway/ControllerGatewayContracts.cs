namespace RoomControl.Gateway;

/// <summary>跨进程网关事件类型。</summary>
public enum ControllerGatewayEventKind
{
    JoinUpdated,
    StateRefreshCompleted,
    TrafficRecorded,
    ConnectionChanged,
    ActivityRecorded
}

/// <summary>带单调序号的网关事件。</summary>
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

/// <summary>单个中控的网关当前状态快照。</summary>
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
