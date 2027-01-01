using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using RoomControl.Gateway;

namespace RoomControl.Api.Services;

/// <summary>通过受认证的内部 HTTP API 调用独立 CIP 网关并恢复状态事件流。</summary>
/// <remarks>
/// 配置同步使用 POST <c>internal/v1/controllers/apply</c>，状态事件通过
/// GET <c>internal/v1/events?after={sequence}</c> 增量拉取，必要时用 GET <c>internal/v1/snapshot</c> 重建全量状态；
/// 网关断线、超时或返回无效 JSON 时将所有中控标记为离线，并重放期望配置与快照后重试。
/// 控制命令不自动重试，避免重复触发设备；网关返回 503 或网络异常时统一抛出
/// <see cref="ControllerNotConnectedException"/>。
/// </remarks>
public sealed class RemoteControllerGateway(
    HttpClient httpClient,
    ILogger<RemoteControllerGateway> logger) : IControllerGateway, IHostedService
{
    // 控制器 ID 到最近一次网关在线状态的缓存，用于快速判断连接与事件去重。
    private readonly ConcurrentDictionary<Guid, bool> _connections = new();
    // 首次 ApplyAsync 完成后释放一次，用于唤醒事件泵开始同步。
    private readonly SemaphoreSlim _applySignal = new(0, 1);
    // 串行化 ApplyAsync 与事件泵重放配置，避免旧请求覆盖较新的期望配置。
    private readonly SemaphoreSlim _configurationLock = new(1, 1);
    // 服务停止令牌，仅取消事件泵，不影响请求级取消令牌。
    private readonly CancellationTokenSource _stopping = new();
    // 最近一次由 API 下发的期望控制器集合，事件泵重连后据此恢复网关配置。
    private ControllerEndpoint[] _desiredControllers = [];
    private Task? _eventPump;
    private int _disposed;
    private int _activated;
    private long _lastSequence;

    /// <summary>网关上报控制点 Join 状态更新时触发。</summary>
    public event Func<Guid, AdapterJoinUpdate, Task>? JoinUpdated;
    /// <summary>一次全量状态刷新完成并收到上报 Join 号集合时触发。</summary>
    public event Func<Guid, IReadOnlyCollection<int>, Task>? StateRefreshCompleted;
    /// <summary>网关记录到控制器通信流量时触发。</summary>
    public event Func<Guid, AdapterTrafficFrame, Task>? TrafficRecorded;
    /// <summary>控制器或独立网关连接状态变化时触发。</summary>
    public event Func<GatewayConnectionEvent, Task>? ConnectionChanged;
    /// <summary>网关上报控制器活动记录时触发。</summary>
    public event Func<Guid, string, Task>? ActivityRecorded;

    /// <summary>指定中控当前是否已建立远程连接。</summary>
    public bool IsConnected(Guid controllerId) =>
        _connections.TryGetValue(controllerId, out var connected) && connected;

    /// <summary>将 API 中的期望设备连接集合发送给独立网关。</summary>
    /// <param name="controllers">当前启用的控制器端点集合。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task ApplyAsync(
        IReadOnlyCollection<ControllerEndpoint> controllers,
        CancellationToken cancellationToken)
    {
        await _configurationLock.WaitAsync(cancellationToken);
        try
        {
            // 记录期望集合，网关重启或重连后事件泵可据此重新 apply。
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
            // 首次调用后释放一次信号唤醒事件泵；即使本次请求失败也允许其重试恢复配置。
            if (Interlocked.Exchange(ref _activated, 1) == 0)
            {
                _applySignal.Release();
            }
        }
    }

    /// <summary>请求独立网关让指定中控重新上报完整状态。</summary>
    /// <param name="controllerId">中控 ID。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task RequestStateRefreshAsync(Guid controllerId, CancellationToken cancellationToken)
    {
        // 通知网关立即向指定中控发起状态刷新；结果通过事件流异步返回。
        using var response = await httpClient.PostAsync(
            $"internal/v1/controllers/{controllerId:D}/refresh",
            content: null,
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>向独立网关发送一次数字脉冲；命令不自动重试以免重复触发设备。</summary>
    /// <param name="controllerId">中控 ID。</param>
    /// <param name="joinNumber">发送 Join 号。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task SendDigitalPulseAsync(Guid controllerId, int joinNumber, CancellationToken cancellationToken) =>
        SendCommandAsync(controllerId, "pulse", new { joinNumber }, cancellationToken);

    /// <summary>向独立网关设置模拟 Join。</summary>
    /// <param name="controllerId">中控 ID。</param>
    /// <param name="joinNumber">模拟 Join 号。</param>
    /// <param name="value">16 位模拟量值。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task SendAnalogAsync(
        Guid controllerId,
        int joinNumber,
        ushort value,
        CancellationToken cancellationToken) =>
        SendCommandAsync(controllerId, "analog", new { joinNumber, value }, cancellationToken);

    /// <summary>向独立网关设置串口 Join。</summary>
    /// <param name="controllerId">中控 ID。</param>
    /// <param name="joinNumber">串口 Join 号。</param>
    /// <param name="value">要发送的串口字符串值。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task SendSerialAsync(
        Guid controllerId,
        int joinNumber,
        string value,
        CancellationToken cancellationToken) =>
        SendCommandAsync(controllerId, "serial", new { joinNumber, value }, cancellationToken);

    /// <summary>开始后台状态事件同步。</summary>
    /// <param name="cancellationToken">启动取消令牌；事件泵使用独立的服务停止令牌。</param>
    /// <returns>启动完成的已完成任务。</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // 使用独立停止令牌，避免宿主启动令牌生命周期影响长期事件泵。
        _eventPump = PumpEventsAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    /// <summary>停止事件同步并等待后台任务退出。</summary>
    /// <param name="cancellationToken">等待退出时的取消令牌。</param>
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
        // 幂等释放：重复调用直接返回。
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // 先取消并等待事件泵退出，再释放其使用的同步原语与 HttpClient。
        await StopAsync(CancellationToken.None);
        _stopping.Dispose();
        _applySignal.Dispose();
        _configurationLock.Dispose();
        httpClient.Dispose();
    }

    /// <summary>向独立网关发送单条控制命令并映射连接/超时错误为 <see cref="ControllerNotConnectedException"/>。</summary>
    private async Task SendCommandAsync(
        Guid controllerId,
        string command,
        object body,
        CancellationToken cancellationToken)
    {
        try
        {
            // 命令路径：/internal/v1/controllers/{controllerId}/{command}；不自动重试以免重复触发设备。
            using var response = await httpClient.PostAsJsonAsync(
                $"internal/v1/controllers/{controllerId:D}/{command}",
                body,
                cancellationToken);
            // 503 表示网关确认目标中控未连接，可安全归类为未连接。
            if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            {
                throw new ControllerNotConnectedException("独立网关无法向该中控发送指令。");
            }

            response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException exception)
        {
            // 网关已返回明确 HTTP 状态时保留原异常，不伪装成连接问题。
            if (exception.StatusCode is not null)
            {
                throw;
            }

            // 无状态码的网络异常表示无法确认指令是否已送达或执行。
            throw new ControllerNotConnectedException(
                "无法确认独立网关是否已执行该指令；请以设备实际状态为准。",
                exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient 超时（调用者未取消）同样无法确认设备是否执行。
            throw new ControllerNotConnectedException(
                "独立网关指令请求超时，执行结果未知；请以设备实际状态为准。",
                exception);
        }
    }

    /// <summary>事件泵：等待首次配置后同步快照，并按序号增量拉取网关事件；故障时标记离线并重试。</summary>
    private async Task PumpEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            // 启动后等待首次 ApplyAsync 完成（或释放信号），避免在未配置控制器时拉取事件。
            await _applySignal.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // 首次连接或错误恢复后都需要完整同步快照，再切换为增量事件消费。
        var synchronizeSnapshot = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (synchronizeSnapshot)
                {
                    // 网关可能重启或丢失内存配置，先重新 apply 期望控制器集合。
                    await RestoreDesiredConfigurationAsync(cancellationToken);
                    await SynchronizeSnapshotAsync(cancellationToken);
                    synchronizeSnapshot = false;
                }

                while (!cancellationToken.IsCancellationRequested)
                {
                    // 按游标增量拉取事件；仅在成功分发后推进 _lastSequence，避免漏事件。
                    var batch = await httpClient.GetFromJsonAsync<ControllerGatewayEventBatch>(
                        $"internal/v1/events?after={_lastSequence}",
                        cancellationToken)
                        ?? throw new InvalidOperationException("独立网关返回空事件批次。");
                    // 网关事件日志已被截断或游标失效时要求重新拉取快照。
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

                    // 无新事件时短暂休眠，避免空轮询占满网关。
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
                // 重置同步标志，等待后重放配置与快照。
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

    /// <summary>在配置锁保护下将最近一次期望控制器集合重新发送给独立网关。</summary>
    private async Task RestoreDesiredConfigurationAsync(CancellationToken cancellationToken)
    {
        // 与 ApplyAsync 互斥，避免重连恢复覆盖较新的配置。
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

    /// <summary>拉取网关全量快照，转发删除/连接/Join 状态事件并请求所有在线控制器刷新。</summary>
    private async Task SynchronizeSnapshotAsync(CancellationToken cancellationToken)
    {
        var snapshot = await httpClient.GetFromJsonAsync<ControllerGatewaySnapshot>(
            "internal/v1/snapshot",
            cancellationToken)
            ?? throw new InvalidOperationException("独立网关返回空状态快照。");
        // 快照中已不存在的控制器需要单独通知离线/删除。
        var snapshotControllerIds = snapshot.Controllers
            .Select(controller => controller.ControllerId)
            .ToHashSet();

        foreach (var removedControllerId in _connections.Keys
                     .Where(controllerId => !snapshotControllerIds.Contains(controllerId))
                     .ToArray())
        {
            // 仅对之前在线且被删除的控制器补发离线事件并移出缓存。
            var wasOnline = _connections.TryRemove(removedControllerId, out var isOnline) && isOnline;
            if (wasOnline && ConnectionChanged is { } removedConnectionHandler)
            {
                await removedConnectionHandler(new GatewayConnectionEvent(
                    removedControllerId,
                    false,
                    "控制器已从独立网关配置中删除。"));
            }
        }

        foreach (var controller in snapshot.Controllers)
        {
            // 同步连接状态，并转发每个控制器的当前 Join 状态与刷新完成事件。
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

        // 以快照序号作为事件流游标，之后只拉取更新事件。
        _lastSequence = snapshot.Sequence;
        // 请求网关让所有在线控制器重新上报完整状态，确保快照后继续收敛。
        using var response = await httpClient.PostAsync(
            "internal/v1/controllers/refresh",
            content: null,
            cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>将缓存中仍为在线的控制器全部标记离线并通知连接变化事件。</summary>
    private async Task MarkConnectionsOfflineAsync(string reason)
    {
        foreach (var controllerId in _connections
                     .Where(item => item.Value)
                     .Select(item => item.Key)
                     .ToArray())
        {
            // 仅对之前在线的控制器发事件，避免重复离线通知。
            _connections[controllerId] = false;
            if (ConnectionChanged is { } connectionHandler)
            {
                await connectionHandler(new GatewayConnectionEvent(controllerId, false, reason));
            }
        }
    }

    /// <summary>将单条网关事件转换为对应的 .NET 事件回调。</summary>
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
                // 连接变更事件需同步更新本地在线状态缓存。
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

    /// <summary>重试前等待 2 秒；停止时吞掉取消异常以便尽快退出事件泵。</summary>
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
