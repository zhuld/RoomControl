using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace RoomControl.Gateway;

/// <summary>
/// 进程内网关实现：每台中控一个独立重连工作循环，负责 TCP 连接、协议收发与状态上报。
/// 不访问数据库或 SignalR，便于后续整体迁移到独立进程。
/// </summary>
public sealed class InProcessControllerGateway(
    IControllerAdapterFactory adapterFactory,
    ILogger<InProcessControllerGateway> logger) : IControllerGateway
{
    /// <summary>已完成注册且当前在线、可下发指令的适配器表，按中控 Id 索引。</summary>
    private readonly ConcurrentDictionary<Guid, IControllerAdapter> _connected = new();
    /// <summary>运行中的工作循环句柄表；仅在持有 <see cref="_applyLock"/> 时读写。</summary>
    private readonly Dictionary<Guid, WorkerHandle> _workers = [];
    /// <summary>串行化 ApplyAsync、StopAsync 与 DisposeAsync 对工作循环表的启停操作。</summary>
    private readonly SemaphoreSlim _applyLock = new(1, 1);

    /// <summary>中控上报 Join 状态更新（参数为中控 Id 与更新内容）。</summary>
    public event Func<Guid, AdapterJoinUpdate, Task>? JoinUpdated;
    /// <summary>一次全量状态回放结束（参数为中控 Id 与本次上报的 Join 编号）。</summary>
    public event Func<Guid, IReadOnlyCollection<int>, Task>? StateRefreshCompleted;
    /// <summary>捕获到链路层原始收发（参数为中控 Id 与原始帧）。</summary>
    public event Func<Guid, AdapterTrafficFrame, Task>? TrafficRecorded;
    /// <summary>连接上线或离线。</summary>
    public event Func<GatewayConnectionEvent, Task>? ConnectionChanged;
    /// <summary>连接生命周期的人可读活动摘要（参数为中控 Id 与描述）。</summary>
    public event Func<Guid, string, Task>? ActivityRecorded;

    /// <summary>判断指定中控是否已注册并在线；工作循环启动但尚未连接时为 <c>false</c>。</summary>
    public bool IsConnected(Guid controllerId) => _connected.ContainsKey(controllerId);

    /// <summary>
    /// 使运行中的工作循环与期望配置对齐：停止已删除、参数签名变化或已退出的循环，
    /// 并为新配置启动工作循环；整个操作在 <see cref="_applyLock"/> 下串行执行。
    /// </summary>
    public async Task ApplyAsync(
        IReadOnlyCollection<ControllerEndpoint> controllers,
        CancellationToken cancellationToken)
    {
        await _applyLock.WaitAsync(cancellationToken);
        try
        {
            var desired = controllers.ToDictionary(controller => controller.Id);

            // 删除、停用或连接参数变化时先停止旧任务，再按最新配置创建工作任务。
            foreach (var removedId in _workers.Keys.Where(id => !desired.ContainsKey(id)).ToArray())
            {
                await StopWorkerAsync(removedId);
            }

            foreach (var endpoint in controllers)
            {
                // 配置签名变化或任务已异常结束时，先停止旧工作循环再按新配置重建。
                if (_workers.TryGetValue(endpoint.Id, out var existing) &&
                    (existing.Signature != endpoint.Signature || existing.Task.IsCompleted))
                {
                    await StopWorkerAsync(endpoint.Id);
                }

                if (cancellationToken.IsCancellationRequested || _workers.ContainsKey(endpoint.Id))
                {
                    continue;
                }

                // 每个工作循环使用独立取消源，并与 Apply 的令牌联动，便于单独停止。
                var workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var task = RunControllerAsync(endpoint, workerCancellation.Token);
                _workers[endpoint.Id] = new WorkerHandle(endpoint.Signature, workerCancellation, task);
            }
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>向已连接中控的数字 Join 发送一次按下/释放脉冲；离线或发送中断时抛出 <see cref="ControllerNotConnectedException"/>。</summary>
    public Task SendDigitalPulseAsync(Guid controllerId, int joinNumber, CancellationToken cancellationToken)
    {
        return SendAsync(controllerId, adapter => adapter.SendDigitalPulseAsync(joinNumber, cancellationToken));
    }

    /// <summary>向已连接中控的模拟 Join 设置数值。</summary>
    public Task SendAnalogAsync(Guid controllerId, int joinNumber, ushort value, CancellationToken cancellationToken) =>
        SendAsync(controllerId, adapter => adapter.SendAnalogAsync(joinNumber, value, cancellationToken));

    /// <summary>向已连接中控的串口 Join 发送 ASCII 文本。</summary>
    public Task SendSerialAsync(Guid controllerId, int joinNumber, string value, CancellationToken cancellationToken) =>
        SendAsync(controllerId, adapter => adapter.SendSerialAsync(joinNumber, value, cancellationToken));

    /// <summary>请求已连接中控重新上报完整状态。</summary>
    public Task RequestStateRefreshAsync(Guid controllerId, CancellationToken cancellationToken)
    {
        if (!_connected.TryGetValue(controllerId, out var adapter))
        {
            throw new ControllerNotConnectedException("教室中控离线，无法请求状态回放。");
        }

        return adapter.RequestStateAsync(cancellationToken);
    }

    /// <summary>取消并等待所有中控工作循环退出；与 ApplyAsync 共用同一把锁。</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _applyLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var controllerId in _workers.Keys.ToArray())
            {
                await StopWorkerAsync(controllerId);
            }
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>停止全部中控工作循环并释放 Apply 锁。</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _applyLock.Dispose();
    }

    /// <summary>
    /// 单个中控的重连工作循环：每轮创建适配器、连接并完成注册后登记在线，
    /// 持续运行读取循环；失败时清理适配器、发布离线事件，并按退避策略等待后重试。
    /// </summary>
    private async Task RunControllerAsync(ControllerEndpoint endpoint, CancellationToken cancellationToken)
    {
        // 网络故障采用有上限的指数退避并带随机抖动，初始等待 2 秒，避免大量设备同步重连。
        var delay = TimeSpan.FromSeconds(2);
        // 当前工作循环是否处于已连接状态，用于取消退出时补发断开活动。
        var connected = false;
        // 跟踪是否已发出「已连接」，用于把异常归类为连接失败、超时还是断线。
        var connectionEstablished = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            // 每轮重试都新建适配器，避免复用已损坏的 TCP 连接或半初始化状态。
            IControllerAdapter? adapter = null;
            // 标记本轮失败是否属于配置错误，决定下一次重试等待时长。
            var configurationError = false;
            await RaiseActivityAsync(endpoint.Id, $"开始连接 {endpoint.Host}:{endpoint.Port}");
            try
            {
                adapter = adapterFactory.Create(endpoint);
                adapter.JoinUpdated += update => RaiseJoinUpdatedAsync(endpoint.Id, update);
                adapter.StateRefreshCompleted += reported => RaiseStateRefreshAsync(endpoint.Id, reported);
                adapter.TrafficRecorded += frame => RaiseTrafficAsync(endpoint.Id, frame);
                await adapter.ConnectAsync(cancellationToken);
                connected = true;
                connectionEstablished = true;
                // 先登记在线再发布事件，保证事件处理器查询 IsConnected 时已拿到一致的适配器。
                _connected[endpoint.Id] = adapter;
                await SetConnectionAsync(endpoint.Id, true, null);
                await RaiseActivityAsync(endpoint.Id, "已连接");
                delay = TimeSpan.FromSeconds(2);
                await adapter.RunAsync(cancellationToken);
                // 读取循环正常返回同样视为断线，统一走异常重试流程。
                throw new IOException("CIP 连接已断开，正在重试。");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 主动停止/取消不视为连接失败，直接进入收尾。
                break;
            }
            // 配置或 IPID 被拒绝重试不会自愈，仍保留工作循环但用固定长延迟等待配置修正。
            catch (ControllerConfigurationException exception)
            {
                configurationError = true;
                connected = false;
                logger.LogWarning(exception, "Controller {ControllerId} configuration rejected.", endpoint.Id);
                var reason = exception.Message;
                await RaiseActivityAsync(endpoint.Id, $"连接失败：{reason}");
                await SetConnectionAsync(endpoint.Id, false, reason);
            }
            // 其余异常（IO、Socket、协议数据错误等）按网络故障处理并退避重试。
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Controller {ControllerId} connection failed; retrying.", endpoint.Id);
                connected = false;
                // 提取面向管理员的失败原因；IO 内部 Socket 异常优先展示 SocketErrorCode。
                var reason = exception switch
                {
                    IOException io when io.InnerException is SocketException socket =>
                        $"无法连接中控（{socket.SocketErrorCode}）。",
                    IOException io when io.InnerException is not null => io.InnerException.Message,
                    SocketException socket => $"无法连接中控（{socket.SocketErrorCode}）。",
                    OperationCanceledException => "连接中控超时或已取消。",
                    _ => exception.Message
                };
                // 取消或超时归类为连接超时；曾连接成功后的失败统一称为断线。
                var timedOut = exception is OperationCanceledException ||
                    exception is SocketException { SocketErrorCode: SocketError.TimedOut };
                await RaiseActivityAsync(
                    endpoint.Id,
                    connectionEstablished ? $"连接断开：{reason}"
                        : timedOut ? $"连接超时：{reason}"
                        : $"连接失败：{reason}");
                await SetConnectionAsync(endpoint.Id, false, reason);
            }
            finally
            {
                // 无论成功失败都先摘除在线登记再释放适配器，避免新指令发往正在释放的连接。
                _connected.TryRemove(endpoint.Id, out _);
                if (adapter is not null)
                {
                    await adapter.DisposeAsync();
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                // 等待退避时间后再按本轮失败类型计算下一次延迟；等待被取消则直接退出。
                await Task.Delay(delay, cancellationToken);
                delay = ReconnectPolicy.Next(delay, configurationError);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        // 取消退出时若仍在线，补发断开活动并统一发布离线状态。
        if (connected)
        {
            await RaiseActivityAsync(endpoint.Id, "连接断开：连接已停止。");
        }

        await SetConnectionAsync(endpoint.Id, false, "连接已停止。");
    }

    /// <summary>从工作循环表移除指定句柄，取消其令牌并等待后台任务结束，最后释放取消源。</summary>
    private async Task StopWorkerAsync(Guid controllerId)
    {
        if (!_workers.Remove(controllerId, out var worker))
        {
            return;
        }

        // 取消后等待工作任务退出，确保适配器和取消令牌不会被过早释放。
        worker.Cancellation.Cancel();
        try
        {
            await worker.Task;
        }
        // 工作循环通常自行吞并异常；这里兜底记录意外逃逸的异常，避免停止流程失败。
        catch (Exception exception)
        {
            logger.LogError(exception, "Controller worker {ControllerId} ended unexpectedly.", controllerId);
        }
        finally
        {
            worker.Cancellation.Dispose();
        }
    }

    /// <summary>将适配器上报的 Join 更新转发给外部订阅者；无订阅者时直接完成。</summary>
    private Task RaiseJoinUpdatedAsync(Guid controllerId, AdapterJoinUpdate update) =>
        JoinUpdated is { } handler ? handler(controllerId, update) : Task.CompletedTask;

    /// <summary>按中控 Id 查找在线适配器并执行发送操作，将链路断开异常转换为未连接异常。</summary>
    private Task SendAsync(Guid controllerId, Func<IControllerAdapter, Task> send)
    {
        if (!_connected.TryGetValue(controllerId, out var adapter))
        {
            throw new ControllerNotConnectedException("教室中控离线，无法下发指令。");
        }

        try
        {
            return send(adapter);
        }
        // 同步抛出的链路异常转换为业务可识别的离线错误；异步异常由调用方按原样处理。
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            throw new ControllerNotConnectedException(
                "发送指令时中控连接已断开，请以设备实际状态为准。",
                exception);
        }
    }

    /// <summary>将状态回放完成事件转发给外部订阅者；无订阅者时直接完成。</summary>
    private Task RaiseStateRefreshAsync(Guid controllerId, IReadOnlyCollection<int> reportedJoinNumbers) =>
        StateRefreshCompleted is { } handler ? handler(controllerId, reportedJoinNumbers) : Task.CompletedTask;

    /// <summary>将链路层原始帧转发给通讯监视订阅者；无订阅者时直接完成。</summary>
    private Task RaiseTrafficAsync(Guid controllerId, AdapterTrafficFrame frame) =>
        TrafficRecorded is { } handler ? handler(controllerId, frame) : Task.CompletedTask;

    /// <summary>发布连接生命周期活动摘要；记录失败仅写警告，不能中断工作循环。</summary>
    private async Task RaiseActivityAsync(Guid controllerId, string summary)
    {
        if (ActivityRecorded is not { } handler)
        {
            return;
        }

        try
        {
            await handler(controllerId, summary);
        }
        // 活动记录属于诊断能力，异常不应影响连接与重连流程。
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to record gateway activity for {ControllerId}.", controllerId);
        }
    }

    /// <summary>发布中控在线状态变化；发布失败仅写警告，不能中断重连循环。</summary>
    private async Task SetConnectionAsync(Guid controllerId, bool isOnline, string? error)
    {
        if (ConnectionChanged is not { } handler)
        {
            return;
        }

        try
        {
            await handler(new GatewayConnectionEvent(controllerId, isOnline, error));
        }
        // 状态发布失败不应让工作循环异常退出。
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to publish connection state for {ControllerId}.", controllerId);
        }
    }

    /// <summary>工作循环句柄：保存启动时的配置签名、取消源与后台任务，用于检测变更并优雅停止。</summary>
    private sealed record WorkerHandle(
        string Signature,
        CancellationTokenSource Cancellation,
        Task Task);
}
