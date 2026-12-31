using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Gateway;
using GatewayCipFraming = RoomControl.Gateway.CipFraming;

namespace RoomControl.Api.Services;

/// <summary>
/// 后台协调启用的中控连接：把数据库中的连接配置同步给设备网关，
/// 并把网关上报的状态写入状态存储与实时推送链路。
/// </summary>
public sealed class ControllerConnectionService(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>设备连接网关。</summary>
    IControllerGateway gateway,
    /// <summary>中控状态存储。</summary>
    ControllerStateStore stateStore,
    /// <summary>状态写入管道。</summary>
    JoinStatePipeline joinStatePipeline,
    /// <summary>中控通讯监视器。</summary>
    ControllerTrafficMonitor trafficMonitor,
    /// <summary>运行期计数。</summary>
    RoomControlDiagnostics diagnostics,
    /// <summary>宿主应用程序生命周期。</summary>
    IHostApplicationLifetime applicationLifetime,
    /// <summary>配置变更通知。</summary>
    ControllerConfigNotifier configNotifier,
    /// <summary>日志记录器。</summary>
    ILogger<ControllerConnectionService> logger) : BackgroundService, IControlCommandSender
{
    // 配置变更由通知立即触发；兜底轮询只需处理漏掉的信号或外部直接修改数据库的情况。
    private static readonly TimeSpan FallbackReconcileInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 发送一次数字脉冲。手动操作受使能 Join 限制；定时任务忽略使能，只要求中控在线。
    /// </summary>
    /// <param name="mappingId">控制点映射主键。</param>
    /// <param name="enforceEnableJoin">是否强制检查使能 Join。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="KeyNotFoundException">控制点不存在。</exception>
    /// <exception cref="ConflictException">控制点不是数字类型，或使能 Join 未处于高电平。</exception>
    /// <exception cref="ControllerUnavailableException">中控离线，或发送过程中连接断开。</exception>
    public async Task SendDigitalPulseAsync(
        Guid mappingId,
        bool enforceEnableJoin,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mapping = await db.JoinMappings.AsNoTracking()
            .Where(item => item.Id == mappingId)
            .Select(item => new
            {
                item.Kind,
                item.ControllerId,
                item.SendJoinNumber,
                item.EnableJoinNumber,
                ControllerOnline = item.Controller != null && item.Controller.IsOnline
            })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");

        if (mapping.Kind != JoinKind.Digital)
        {
            throw new ConflictException("下发脉冲需要数字控制点。");
        }

        // 同时要求网关缓存与数据库在线状态均为在线：重连时使能快照重置与在线状态在同一事务提交，
        // 避免在网关已标记连接但数据库仍保留旧高电平快照的短暂窗口内放行脉冲。
        if (!gateway.IsConnected(mapping.ControllerId) || !mapping.ControllerOnline)
        {
            throw new ControllerUnavailableException("教室中控离线，无法下发指令。");
        }

        // 配置了使能 Join 时只有高电平才允许手动操作；未上报按低电平处理，直接拒绝。
        if (enforceEnableJoin && mapping.EnableJoinNumber > 0)
        {
            var isEnabled = await db.JoinSnapshots.AsNoTracking()
                .AnyAsync(snapshot =>
                    snapshot.ControllerId == mapping.ControllerId &&
                    snapshot.Kind == JoinKind.Digital &&
                    snapshot.JoinNumber == mapping.EnableJoinNumber &&
                    snapshot.DigitalValue,
                    cancellationToken);
            if (!isEnabled)
            {
                throw new ConflictException("使能 Join 未上报高电平，该控制点当前不可操作。");
            }
        }

        try
        {
            await gateway.SendDigitalPulseAsync(mapping.ControllerId, mapping.SendJoinNumber, cancellationToken);
            diagnostics.RecordPulse(succeeded: true);
        }
        // 网关离线、网络中断或连接对象已释放统一映射为 503，并记录失败计数。
        catch (Exception exception) when (
            exception is ControllerNotConnectedException or IOException or SocketException or ObjectDisposedException)
        {
            diagnostics.RecordPulse(succeeded: false);
            throw new ControllerUnavailableException(
                "发送指令时中控连接已断开，请以设备实际状态为准。",
                exception);
        }
    }

    /// <summary>设置模拟控制点的 16 位数值。</summary>
    public Task SendAnalogAsync(Guid mappingId, ushort value, CancellationToken cancellationToken) =>
        SendMappedJoinAsync(
            mappingId,
            JoinKind.Analog,
            (controllerId, joinNumber) => gateway.SendAnalogAsync(
                controllerId, joinNumber, value, cancellationToken),
            cancellationToken);

    /// <summary>设置串口控制点的 ASCII 文本。</summary>
    public Task SendSerialAsync(Guid mappingId, string value, CancellationToken cancellationToken) =>
        SendMappedJoinAsync(
            mappingId,
            JoinKind.Serial,
            (controllerId, joinNumber) => gateway.SendSerialAsync(
                controllerId, joinNumber, value, cancellationToken),
            cancellationToken);

    /// <summary>后台主循环：等宿主启动后重置残留在线状态，按配置变更通知或兜底间隔把启用中控的配置对齐到网关。</summary>
    /// <param name="stoppingToken">主机停止令牌。</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        WireGatewayEvents(stoppingToken);
        // 等宿主完成启动再连中控：启动阶段服务尚未就绪，过早连接会与数据库初始化争用，
        // 并可能在中控真正可用前写入误导性的连接记录。
        if (!await WaitForApplicationStartedAsync(stoppingToken))
        {
            return;
        }

        // 进程重启后内存连接均已断开，先修正数据库中的在线状态，再周期性对齐配置。
        try
        {
            await stateStore.MarkAllOfflineAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        // 启动时重置失败不阻塞后续连接对齐，等下一轮对齐再修正。
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to reset persisted controller states during startup.");
        }

        // 只保留一个待处理信号；兜底定时器负责处理漏掉的变更。
        var signalTask = configNotifier.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReconcileWorkersAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                // 单轮对齐失败只记日志，后续流程仍按信号或定时器重试。
                catch (Exception exception)
                {
                    logger.LogError(exception, "Failed to reconcile controller connections.");
                }

                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                // 任一事件先到：配置变更信号立即触发下一轮对齐，否则等待兜底间隔。
                var fallback = Task.Delay(FallbackReconcileInterval, stoppingToken);
                var completed = await Task.WhenAny(signalTask, fallback);
                if (completed == signalTask)
                {
                    // 信号任务因停止令牌取消而非成功完成时退出循环。
                    if (!signalTask.IsCompletedSuccessfully)
                    {
                        break;
                    }

                    signalTask = configNotifier.WaitAsync(stoppingToken);
                }
            }
        }
        finally
        {
            await gateway.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>把网关事件接入状态写入管道、通讯监视和状态持久化；事件回调整体异步且吞掉已取消异常。</summary>
    /// <param name="stoppingToken">主机停止令牌，用于取消状态写入管道入队。</param>
    private void WireGatewayEvents(CancellationToken stoppingToken)
    {
        gateway.JoinUpdated += async (controllerId, update) =>
        {
            try
            {
                await joinStatePipeline.EnqueueAsync(controllerId, update, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            // 状态入队失败只记录日志，不能反向影响网关读取循环。
            catch (Exception exception)
            {
                stateStore.LogUpdateFailure(controllerId, exception);
            }
        };

        gateway.StateRefreshCompleted += async (controllerId, reportedJoinNumbers) =>
        {
            try
            {
                await joinStatePipeline.ReconcileAsync(controllerId, reportedJoinNumbers, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            // 回放结束后的纠偏失败同样只记录日志。
            catch (Exception exception)
            {
                stateStore.LogUpdateFailure(controllerId, exception);
            }
        };

        gateway.TrafficRecorded += (controllerId, frame) =>
        {
            trafficMonitor.Record(controllerId, frame);
            return Task.CompletedTask;
        };

        gateway.ActivityRecorded += (controllerId, summary) =>
        {
            trafficMonitor.RecordEvent(controllerId, summary);
            return Task.CompletedTask;
        };

        gateway.ConnectionChanged += async connection =>
            await SetConnectionSafelyAsync(connection.ControllerId, connection.IsOnline, connection.Error);
    }

    /// <summary>宿主启动完成（服务已监听、后台任务已就绪）后才继续；停机时立即返回。</summary>
    /// <param name="stoppingToken">主机停止令牌。</param>
    /// <returns>正常启动后继续返回 <c>true</c>；停机取消时返回 <c>false</c>。</returns>
    private async Task<bool> WaitForApplicationStartedAsync(CancellationToken stoppingToken)
    {
        // ApplicationStarted 在全部托管服务启动后触发，因此这里等待不会阻塞宿主启动本身。
        if (applicationLifetime.ApplicationStarted.IsCancellationRequested)
        {
            return true;
        }

        // 同时注册“已启动”和“已停止”两个回调，任一先发生即完成等待，避免停机时挂起。
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var startedRegistration = applicationLifetime.ApplicationStarted.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
            completion);
        using var stoppingRegistration = stoppingToken.Register(
            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false),
            completion);
        return await completion.Task;
    }

    /// <summary>读取所有启用中控的连接参数并交给网关对齐（建立新连接、断开已停用或删除的连接）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task ReconcileWorkersAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var controllers = await db.Controllers.AsNoTracking()
            .Where(item => item.Enabled)
            .Select(item => new
            {
                item.Id,
                item.AdapterType,
                item.Host,
                item.Port,
                item.Ipid,
                item.Framing
            })
            .ToListAsync(cancellationToken);

        var endpoints = controllers
            .Select(item => new ControllerEndpoint(
                item.Id,
                item.AdapterType,
                item.Host,
                item.Port,
                item.Ipid,
                (GatewayCipFraming)(int)item.Framing))
            .ToArray();
        await gateway.ApplyAsync(endpoints, cancellationToken);
    }

    /// <summary>模拟量/串口控制点的公共发送流程：校验控制点类型与中控在线，把断线异常映射为中控不可用。</summary>
    /// <param name="mappingId">控制点映射主键。</param>
    /// <param name="expectedKind">期望的控制点类型。</param>
    /// <param name="send">实际调用网关发送的委托。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private async Task SendMappedJoinAsync(
        Guid mappingId,
        JoinKind expectedKind,
        Func<Guid, int, Task> send,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mapping = await db.JoinMappings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
            ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");
        if (mapping.Kind != expectedKind)
        {
            throw new ConflictException(
                expectedKind == JoinKind.Analog
                    ? "该操作需要模拟控制点。"
                    : "该操作需要串口控制点。");
        }
        if (!gateway.IsConnected(mapping.ControllerId))
        {
            throw new ControllerUnavailableException("教室中控离线，无法下发指令。");
        }

        try
        {
            await send(mapping.ControllerId, mapping.SendJoinNumber);
        }
        catch (Exception exception) when (
            exception is ControllerNotConnectedException or IOException or SocketException or ObjectDisposedException)
        {
            throw new ControllerUnavailableException(
                "发送指令时中控连接已断开，请以设备实际状态为准。",
                exception);
        }
    }

    /// <summary>持久化网关上报的连接状态；数据库异常只记日志，避免打断网关事件回调。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="isOnline">是否在线。</param>
    /// <param name="error">最近错误信息。</param>
    private async Task SetConnectionSafelyAsync(Guid controllerId, bool isOnline, string? error)
    {
        try
        {
            await stateStore.SetConnectionAsync(controllerId, isOnline, error, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to persist connection state for controller {ControllerId}.", controllerId);
        }
    }
}
