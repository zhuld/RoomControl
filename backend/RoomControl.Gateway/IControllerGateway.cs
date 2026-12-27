namespace RoomControl.Gateway;

/// <summary>网关向宿主上报的中控连接状态变化。</summary>
public sealed record GatewayConnectionEvent(Guid ControllerId, bool IsOnline, string? Error);

/// <summary>
/// 设备连接网关边界。当前由进程内实现承载；未来可替换为独立进程/远程客户端，
/// 而 API 不需要关心 TCP 长连接、重连与协议细节。
/// </summary>
public interface IControllerGateway : IAsyncDisposable
{
    /// <summary>设备上报的 Join 状态变化。</summary>
    event Func<Guid, AdapterJoinUpdate, Task>? JoinUpdated;

    /// <summary>一次全量状态回放结束，参数为本次回放上报过的 Join 编号。</summary>
    event Func<Guid, IReadOnlyCollection<int>, Task>? StateRefreshCompleted;

    /// <summary>链路层原始收发，供管理员监视通讯。</summary>
    event Func<Guid, AdapterTrafficFrame, Task>? TrafficRecorded;

    /// <summary>连接上线或离线。</summary>
    event Func<GatewayConnectionEvent, Task>? ConnectionChanged;

    /// <summary>连接生命周期的人可读事件（开始连接/已连接/超时/断开）。</summary>
    event Func<Guid, string, Task>? ActivityRecorded;

    /// <summary>指定中控当前是否已建立连接。</summary>
    bool IsConnected(Guid controllerId);

    /// <summary>对齐期望的连接集合：新增、修改参数或删除的控制器会被启动或停止。</summary>
    Task ApplyAsync(IReadOnlyCollection<ControllerEndpoint> controllers, CancellationToken cancellationToken);

    /// <summary>请求已连接中控重新上报完整状态。</summary>
    Task RequestStateRefreshAsync(Guid controllerId, CancellationToken cancellationToken);

    /// <summary>向已连接的中控发送一次数字脉冲。</summary>
    Task SendDigitalPulseAsync(Guid controllerId, int joinNumber, CancellationToken cancellationToken);
    /// <summary>向已连接的中控设置模拟 Join。</summary>
    Task SendAnalogAsync(Guid controllerId, int joinNumber, ushort value, CancellationToken cancellationToken);
    /// <summary>向已连接的中控设置串口 Join。</summary>
    Task SendSerialAsync(Guid controllerId, int joinNumber, string value, CancellationToken cancellationToken);

    /// <summary>停止全部连接工作循环。</summary>
    Task StopAsync(CancellationToken cancellationToken);
}
