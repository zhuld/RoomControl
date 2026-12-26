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
    public async Task SendDigitalPulseAsync(
        Guid mappingId,
        bool enforceEnableJoin,
        CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // mapping：保存mapping值。
        var mapping = await db.JoinMappings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
            ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");

        if (mapping.Kind != JoinKind.Digital)
        {
            throw new ConflictException("下发脉冲需要数字控制点。");
        }

        if (!gateway.IsConnected(mapping.ControllerId))
        {
            throw new ControllerUnavailableException("教室中控离线，无法下发指令。");
        }

        // 配置了使能 Join 时只有高电平才允许手动操作；未上报按低电平处理，直接拒绝。
        if (enforceEnableJoin && mapping.EnableJoinNumber > 0)
        {
            // isEnabled：保存is Enabled值。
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
        // exception：当前捕获并用于诊断的异常对象。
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

    /// <summary>执行执行Execute处理。</summary>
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
        // exception：当前捕获并用于诊断的异常对象。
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
                // exception：当前捕获并用于诊断的异常对象。
                catch (Exception exception)
                {
                    logger.LogError(exception, "Failed to reconcile controller connections.");
                }

                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                // fallback：保存异步任务及其后续完成结果。
                var fallback = Task.Delay(FallbackReconcileInterval, stoppingToken);
                // completed：保存completed值。
                var completed = await Task.WhenAny(signalTask, fallback);
                if (completed == signalTask)
                {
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

    /// <summary>把网关事件接入状态写入管道、通讯监视和状态持久化。</summary>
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
            // exception：当前捕获并用于诊断的异常对象。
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
            // exception：当前捕获并用于诊断的异常对象。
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
    private async Task<bool> WaitForApplicationStartedAsync(CancellationToken stoppingToken)
    {
        // ApplicationStarted 在全部托管服务启动后触发，因此这里等待不会阻塞宿主启动本身。
        if (applicationLifetime.ApplicationStarted.IsCancellationRequested)
        {
            return true;
        }

        // completion：保存completion值。
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // startedRegistration：保存started Registration值。
        using var startedRegistration = applicationLifetime.ApplicationStarted.Register(
            // state：保存state值。
            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
            completion);
        // stoppingRegistration：保存stopping Registration值。
        using var stoppingRegistration = stoppingToken.Register(
            // state：保存state值。
            static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false),
            completion);
        return await completion.Task;
    }

    /// <summary>执行Reconcile Workers的具体处理。</summary>
    private async Task ReconcileWorkersAsync(CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // controllers：保存controllers值。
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

        // endpoints：保存endpoints值。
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

    /// <summary>发送Mapped Join并处理远端响应。</summary>
    private async Task SendMappedJoinAsync(
        Guid mappingId,
        JoinKind expectedKind,
        Func<Guid, int, Task> send,
        CancellationToken cancellationToken)
    {
        // db：异步操作返回的 数据库上下文或当前数据库操作句柄。
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // mapping：保存mapping值。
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
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (
            exception is ControllerNotConnectedException or IOException or SocketException or ObjectDisposedException)
        {
            throw new ControllerUnavailableException(
                "发送指令时中控连接已断开，请以设备实际状态为准。",
                exception);
        }
    }

    /// <summary>设置Connection Safely。</summary>
    private async Task SetConnectionSafelyAsync(Guid controllerId, bool isOnline, string? error)
    {
        try
        {
            await stateStore.SetConnectionAsync(controllerId, isOnline, error, CancellationToken.None);
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to persist connection state for controller {ControllerId}.", controllerId);
        }
    }
}
