using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using RoomControl.Gateway;

namespace RoomControl.Api.Services;

/// <summary>通过受认证的内部 HTTP API 调用独立 CIP 网关并恢复状态事件流。</summary>
public sealed class RemoteControllerGateway(
    HttpClient httpClient,
    ILogger<RemoteControllerGateway> logger) : IControllerGateway, IHostedService
{
    private readonly ConcurrentDictionary<Guid, bool> _connections = new();
    private readonly SemaphoreSlim _applySignal = new(0, 1);
    private readonly SemaphoreSlim _configurationLock = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private ControllerEndpoint[] _desiredControllers = [];
    private Task? _eventPump;
    private int _disposed;
    private int _activated;
    private long _lastSequence;

    public event Func<Guid, AdapterJoinUpdate, Task>? JoinUpdated;
    public event Func<Guid, IReadOnlyCollection<int>, Task>? StateRefreshCompleted;
    public event Func<Guid, AdapterTrafficFrame, Task>? TrafficRecorded;
    public event Func<GatewayConnectionEvent, Task>? ConnectionChanged;
    public event Func<Guid, string, Task>? ActivityRecorded;

    /// <summary>指定中控当前是否已建立远程连接。</summary>
    public bool IsConnected(Guid controllerId) =>
        _connections.TryGetValue(controllerId, out var connected) && connected;

    /// <summary>将 API 中的期望设备连接集合发送给独立网关。</summary>
    public async Task ApplyAsync(
        IReadOnlyCollection<ControllerEndpoint> controllers,
        CancellationToken cancellationToken)
    {
        await _configurationLock.WaitAsync(cancellationToken);
        try
        {
            _desiredControllers = controllers.ToArray();
            using var response = await httpClient.PostAsJsonAsync(
                "internal/v1/controllers/apply",
                _desiredControllers,
                cancellationToken);
            response.EnsureSuccessStatusCode();
        }
        finally
        {
            _configurationLock.Release();
            if (Interlocked.Exchange(ref _activated, 1) == 0)
            {
                _applySignal.Release();
            }
        }
    }

    /// <summary>请求独立网关让指定中控重新上报完整状态。</summary>
    public async Task RequestStateRefreshAsync(Guid controllerId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(
            $"internal/v1/controllers/{controllerId:D}/refresh",
            content: null,
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>向独立网关发送一次数字脉冲；命令不自动重试以免重复触发设备。</summary>
    public Task SendDigitalPulseAsync(Guid controllerId, int joinNumber, CancellationToken cancellationToken) =>
        SendCommandAsync(controllerId, "pulse", new { joinNumber }, cancellationToken);

    /// <summary>向独立网关设置模拟 Join。</summary>
    public Task SendAnalogAsync(
        Guid controllerId,
        int joinNumber,
        ushort value,
        CancellationToken cancellationToken) =>
        SendCommandAsync(controllerId, "analog", new { joinNumber, value }, cancellationToken);

    /// <summary>向独立网关设置串口 Join。</summary>
    public Task SendSerialAsync(
        Guid controllerId,
        int joinNumber,
        string value,
        CancellationToken cancellationToken) =>
        SendCommandAsync(controllerId, "serial", new { joinNumber, value }, cancellationToken);

    /// <summary>开始后台状态事件同步。</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _eventPump = PumpEventsAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    /// <summary>停止事件同步并等待后台任务退出。</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        if (_eventPump is not null)
        {
            await _eventPump.WaitAsync(cancellationToken);
        }
    }

    /// <summary>释放远程网关客户端资源。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync(CancellationToken.None);
        _stopping.Dispose();
        _applySignal.Dispose();
        _configurationLock.Dispose();
        httpClient.Dispose();
    }

    private async Task SendCommandAsync(
        Guid controllerId,
        string command,
        object body,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                $"internal/v1/controllers/{controllerId:D}/{command}",
                body,
                cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            {
                throw new ControllerNotConnectedException("独立网关无法向该中控发送指令。");
            }

            response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException exception)
        {
            if (exception.StatusCode is not null)
            {
                throw;
            }

            throw new ControllerNotConnectedException(
                "无法确认独立网关是否已执行该指令；请以设备实际状态为准。",
                exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ControllerNotConnectedException(
                "独立网关指令请求超时，执行结果未知；请以设备实际状态为准。",
                exception);
        }
    }

    private async Task PumpEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _applySignal.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var synchronizeSnapshot = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (synchronizeSnapshot)
                {
                    await RestoreDesiredConfigurationAsync(cancellationToken);
                    await SynchronizeSnapshotAsync(cancellationToken);
                    synchronizeSnapshot = false;
                }

                while (!cancellationToken.IsCancellationRequested)
                {
                    var batch = await httpClient.GetFromJsonAsync<ControllerGatewayEventBatch>(
                        $"internal/v1/events?after={_lastSequence}",
                        cancellationToken)
                        ?? throw new InvalidOperationException("独立网关返回空事件批次。");
                    if (batch.SnapshotRequired)
                    {
                        await SynchronizeSnapshotAsync(cancellationToken);
                        continue;
                    }

                    foreach (var gatewayEvent in batch.Events)
                    {
                        await DispatchAsync(gatewayEvent);
                        _lastSequence = gatewayEvent.Sequence;
                    }

                    if (batch.Events.Count == 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "独立 CIP 网关暂不可用，事件同步将在稍后重试。");
                await MarkConnectionsOfflineAsync("独立 CIP 网关连接中断。");
                synchronizeSnapshot = true;
                await DelayBeforeRetryAsync(cancellationToken);
            }
            catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "独立 CIP 网关请求超时，事件同步将在稍后重试。");
                await MarkConnectionsOfflineAsync("独立 CIP 网关请求超时。");
                synchronizeSnapshot = true;
                await DelayBeforeRetryAsync(cancellationToken);
            }
            catch (JsonException exception)
            {
                logger.LogError(exception, "独立 CIP 网关返回了无效的事件或状态数据。");
                await MarkConnectionsOfflineAsync("独立 CIP 网关状态数据无效。");
                synchronizeSnapshot = true;
                await DelayBeforeRetryAsync(cancellationToken);
            }
        }
    }

    private async Task RestoreDesiredConfigurationAsync(CancellationToken cancellationToken)
    {
        await _configurationLock.WaitAsync(cancellationToken);
        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                "internal/v1/controllers/apply",
                _desiredControllers,
                cancellationToken);
            response.EnsureSuccessStatusCode();
        }
        finally
        {
            _configurationLock.Release();
        }
    }

    private async Task SynchronizeSnapshotAsync(CancellationToken cancellationToken)
    {
        var snapshot = await httpClient.GetFromJsonAsync<ControllerGatewaySnapshot>(
            "internal/v1/snapshot",
            cancellationToken)
            ?? throw new InvalidOperationException("独立网关返回空状态快照。");
        var snapshotControllerIds = snapshot.Controllers
            .Select(controller => controller.ControllerId)
            .ToHashSet();

        foreach (var removedControllerId in _connections.Keys
                     .Where(controllerId => !snapshotControllerIds.Contains(controllerId))
                     .ToArray())
        {
            var wasOnline = _connections.TryRemove(removedControllerId, out var isOnline) && isOnline;
            if (wasOnline && ConnectionChanged is { } removedConnectionHandler)
            {
                await removedConnectionHandler(new GatewayConnectionEvent(
                    removedControllerId,
                    false,
                    "控制器已从独立网关配置中移除。"));
            }
        }

        foreach (var controller in snapshot.Controllers)
        {
            _connections[controller.ControllerId] = controller.IsOnline;
            if (ConnectionChanged is { } connectionHandler)
            {
                await connectionHandler(new GatewayConnectionEvent(
                    controller.ControllerId,
                    controller.IsOnline,
                    controller.Error));
            }

            if (controller.IsOnline)
            {
                foreach (var update in controller.JoinUpdates)
                {
                    if (JoinUpdated is { } joinHandler)
                    {
                        await joinHandler(controller.ControllerId, update);
                    }
                }

                if (StateRefreshCompleted is { } refreshHandler)
                {
                    await refreshHandler(controller.ControllerId, controller.ReportedJoinNumbers);
                }
            }
        }

        _lastSequence = snapshot.Sequence;
        using var response = await httpClient.PostAsync(
            "internal/v1/controllers/refresh",
            content: null,
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private async Task MarkConnectionsOfflineAsync(string reason)
    {
        foreach (var controllerId in _connections
                     .Where(item => item.Value)
                     .Select(item => item.Key)
                     .ToArray())
        {
            _connections[controllerId] = false;
            if (ConnectionChanged is { } connectionHandler)
            {
                await connectionHandler(new GatewayConnectionEvent(controllerId, false, reason));
            }
        }
    }

    private async Task DispatchAsync(ControllerGatewayEvent gatewayEvent)
    {
        switch (gatewayEvent.Kind)
        {
            case ControllerGatewayEventKind.JoinUpdated when gatewayEvent.JoinUpdate is { } update:
                if (JoinUpdated is { } joinHandler)
                {
                    await joinHandler(gatewayEvent.ControllerId, update);
                }
                break;
            case ControllerGatewayEventKind.StateRefreshCompleted when gatewayEvent.ReportedJoinNumbers is { } reported:
                if (StateRefreshCompleted is { } refreshHandler)
                {
                    await refreshHandler(gatewayEvent.ControllerId, reported);
                }
                break;
            case ControllerGatewayEventKind.TrafficRecorded when gatewayEvent.Traffic is { } traffic:
                if (TrafficRecorded is { } trafficHandler)
                {
                    await trafficHandler(gatewayEvent.ControllerId, traffic);
                }
                break;
            case ControllerGatewayEventKind.ConnectionChanged:
                var isOnline = gatewayEvent.IsOnline ?? false;
                _connections[gatewayEvent.ControllerId] = isOnline;
                if (ConnectionChanged is { } connectionHandler)
                {
                    await connectionHandler(new GatewayConnectionEvent(
                        gatewayEvent.ControllerId,
                        isOnline,
                        gatewayEvent.Error));
                }
                break;
            case ControllerGatewayEventKind.ActivityRecorded when gatewayEvent.Activity is { } activity:
                if (ActivityRecorded is { } activityHandler)
                {
                    await activityHandler(gatewayEvent.ControllerId, activity);
                }
                break;
        }
    }

    private static async Task DelayBeforeRetryAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
