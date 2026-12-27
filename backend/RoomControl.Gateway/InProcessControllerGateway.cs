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
    private readonly ConcurrentDictionary<Guid, IControllerAdapter> _connected = new();
    private readonly Dictionary<Guid, WorkerHandle> _workers = [];
    /// <summary>保存所属实例的apply Lock状态。</summary>
    private readonly SemaphoreSlim _applyLock = new(1, 1);

    public event Func<Guid, AdapterJoinUpdate, Task>? JoinUpdated;
    public event Func<Guid, IReadOnlyCollection<int>, Task>? StateRefreshCompleted;
    public event Func<Guid, AdapterTrafficFrame, Task>? TrafficRecorded;
    public event Func<GatewayConnectionEvent, Task>? ConnectionChanged;
    public event Func<Guid, string, Task>? ActivityRecorded;

    /// <summary>判断是否满足Is Connected条件。</summary>
    public bool IsConnected(Guid controllerId) => _connected.ContainsKey(controllerId);

    /// <summary>应用Apply并更新当前状态。</summary>
    public async Task ApplyAsync(
        IReadOnlyCollection<ControllerEndpoint> controllers,
        CancellationToken cancellationToken)
    {
        await _applyLock.WaitAsync(cancellationToken);
        try
        {
            // desired：保存desired值。
            var desired = controllers.ToDictionary(controller => controller.Id);

            // 删除、停用或连接参数变化时先停止旧任务，再按最新配置创建工作任务。
            foreach (var removedId in _workers.Keys.Where(id => !desired.ContainsKey(id)).ToArray())
            {
                await StopWorkerAsync(removedId);
            }

            // endpoint：当前循环迭代出的元素。
            foreach (var endpoint in controllers)
            {
                if (_workers.TryGetValue(endpoint.Id, out var existing) &&
                    (existing.Signature != endpoint.Signature || existing.Task.IsCompleted))
                {
                    await StopWorkerAsync(endpoint.Id);
                }

                if (cancellationToken.IsCancellationRequested || _workers.ContainsKey(endpoint.Id))
                {
                    continue;
                }

                // workerCancellation：保存worker Cancellation值。
                var workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                // task：当前待执行或正在执行的任务。
                var task = RunControllerAsync(endpoint, workerCancellation.Token);
                _workers[endpoint.Id] = new WorkerHandle(endpoint.Signature, workerCancellation, task);
            }
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>发送Digital Pulse并处理远端响应。</summary>
    public Task SendDigitalPulseAsync(Guid controllerId, int joinNumber, CancellationToken cancellationToken)
    {
        return SendAsync(controllerId, adapter => adapter.SendDigitalPulseAsync(joinNumber, cancellationToken));
    }

    /// <summary>发送Analog并处理远端响应。</summary>
    public Task SendAnalogAsync(Guid controllerId, int joinNumber, ushort value, CancellationToken cancellationToken) =>
        SendAsync(controllerId, adapter => adapter.SendAnalogAsync(joinNumber, value, cancellationToken));

    /// <summary>发送Serial并处理远端响应。</summary>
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

    /// <summary>执行停止Stop处理。</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _applyLock.WaitAsync(cancellationToken);
        try
        {
            // controllerId：当前循环迭代出的元素。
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

    /// <summary>释放Dispose。</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _applyLock.Dispose();
    }

    /// <summary>运行Controller。</summary>
    private async Task RunControllerAsync(ControllerEndpoint endpoint, CancellationToken cancellationToken)
    {
        // 网络故障采用有上限的指数退避并带随机抖动，避免大量设备同步重连。
        var delay = TimeSpan.FromSeconds(2);
        // connected：保存布尔控制状态。
        var connected = false;
        // 跟踪是否已发出「已连接」，用于把异常归类为连接失败、超时还是断线。
        var connectionEstablished = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            // adapter：保存adapter值。
            IControllerAdapter? adapter = null;
            // configurationError：保存布尔控制状态。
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
                _connected[endpoint.Id] = adapter;
                await SetConnectionAsync(endpoint.Id, true, null);
                await RaiseActivityAsync(endpoint.Id, "已连接");
                delay = TimeSpan.FromSeconds(2);
                await adapter.RunAsync(cancellationToken);
                throw new IOException("CIP 连接已断开，正在重试。");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            // exception：当前捕获并用于诊断的异常对象。
            catch (ControllerConfigurationException exception)
            {
                configurationError = true;
                connected = false;
                logger.LogWarning(exception, "Controller {ControllerId} configuration rejected.", endpoint.Id);
                // reason：保存reason值。
                var reason = exception.Message;
                await RaiseActivityAsync(endpoint.Id, $"连接失败：{reason}");
                await SetConnectionAsync(endpoint.Id, false, reason);
            }
            // exception：当前捕获并用于诊断的异常对象。
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Controller {ControllerId} connection failed; retrying.", endpoint.Id);
                connected = false;
                // reason：保存reason值。
                var reason = exception switch
                {
                    IOException io when io.InnerException is SocketException socket =>
                        $"无法连接中控（{socket.SocketErrorCode}）。",
                    IOException io when io.InnerException is not null => io.InnerException.Message,
                    // socket：保存socket值。
                    SocketException socket => $"无法连接中控（{socket.SocketErrorCode}）。",
                    OperationCanceledException => "连接中控超时或已取消。",
                    _ => exception.Message
                };
                // timedOut：保存timed Out值。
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
                await Task.Delay(delay, cancellationToken);
                delay = ReconnectPolicy.Next(delay, configurationError);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        if (connected)
        {
            await RaiseActivityAsync(endpoint.Id, "连接断开：连接已停止。");
        }

        await SetConnectionAsync(endpoint.Id, false, "连接已停止。");
    }

    /// <summary>执行停止Worker处理。</summary>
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
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception)
        {
            logger.LogError(exception, "Controller worker {ControllerId} ended unexpectedly.", controllerId);
        }
        finally
        {
            worker.Cancellation.Dispose();
        }
    }

    /// <summary>处理Raise Join Updated事件并执行相应副作用。</summary>
    private Task RaiseJoinUpdatedAsync(Guid controllerId, AdapterJoinUpdate update) =>
        JoinUpdated is { } handler ? handler(controllerId, update) : Task.CompletedTask;

    /// <summary>发送Send并处理远端响应。</summary>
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
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            throw new ControllerNotConnectedException(
                "发送指令时中控连接已断开，请以设备实际状态为准。",
                exception);
        }
    }

    /// <summary>处理Raise State Refresh事件并执行相应副作用。</summary>
    private Task RaiseStateRefreshAsync(Guid controllerId, IReadOnlyCollection<int> reportedJoinNumbers) =>
        StateRefreshCompleted is { } handler ? handler(controllerId, reportedJoinNumbers) : Task.CompletedTask;

    /// <summary>处理Raise Traffic事件并执行相应副作用。</summary>
    private Task RaiseTrafficAsync(Guid controllerId, AdapterTrafficFrame frame) =>
        TrafficRecorded is { } handler ? handler(controllerId, frame) : Task.CompletedTask;

    /// <summary>处理Raise Activity事件并执行相应副作用。</summary>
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
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to record gateway activity for {ControllerId}.", controllerId);
        }
    }

    /// <summary>设置Connection。</summary>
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
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to publish connection state for {ControllerId}.", controllerId);
        }
    }

    /// <summary>表示Worker Handle相关的数据和职责。</summary>
    /// <summary>执行Worker Handle的具体处理。</summary>
    private sealed record WorkerHandle(
        string Signature,
        CancellationTokenSource Cancellation,
        Task Task);
}
