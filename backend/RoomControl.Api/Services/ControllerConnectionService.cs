using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>后台协调启用的中控连接，并为每台设备管理独立重连工作循环。</summary>
public sealed class ControllerConnectionService(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>中控适配器工厂。</summary>
    IControllerAdapterFactory adapterFactory,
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
    /// <summary>日志记录器。</summary>
    ILogger<ControllerConnectionService> logger) : BackgroundService, IControlCommandSender
{
    /// <summary>当前已建立连接的中控适配器，按控制器 ID 索引。</summary>
    private readonly ConcurrentDictionary<Guid, IControllerAdapter> _connectedAdapters = new();
    /// <summary>每台中控的后台工作句柄。</summary>
    private readonly Dictionary<Guid, WorkerHandle> _workers = [];

    /// <summary>
    /// 发送一次数字脉冲。手动操作受使能 Join 限制；自动任务忽略使能，只要求中控在线。
    /// </summary>
    /// <param name="mappingId">控制点映射主键。</param>
    /// <param name="enforceEnableJoin">是否强制检查使能 Join。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task SendDigitalPulseAsync(
        Guid mappingId,
        bool enforceEnableJoin,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mapping = await db.JoinMappings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == mappingId, cancellationToken)
            ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");

        if (mapping.Kind != JoinKind.Digital)
        {
            throw new ConflictException("下发脉冲需要数字控制点。");
        }

        if (!_connectedAdapters.TryGetValue(mapping.ControllerId, out var adapter))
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
            await adapter.SendDigitalPulseAsync(mapping.SendJoinNumber, cancellationToken);
            diagnostics.RecordPulse(succeeded: true);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            diagnostics.RecordPulse(succeeded: false);
            throw new ControllerUnavailableException(
                "发送指令时中控连接已断开，请以设备实际状态为准。",
                exception);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 等宿主完成启动再连中控：启动阶段服务尚未就绪，过早连接会与数据库初始化争用，
        // 并可能在中控真正可用前写入误导性的连接记录。
        await WaitForApplicationStartedAsync(stoppingToken);
        if (stoppingToken.IsCancellationRequested)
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
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to reset persisted controller states during startup.");
        }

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
            catch (Exception exception)
            {
                logger.LogError(exception, "Failed to reconcile controller connections.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        foreach (var controllerId in _workers.Keys.ToArray())
        {
            await StopWorkerAsync(controllerId);
        }
    }

    /// <summary>宿主启动完成（服务已监听、后台任务已就绪）后才继续；停机时立即返回。</summary>
    private async Task WaitForApplicationStartedAsync(CancellationToken stoppingToken)
    {
        // ApplicationStarted 在全部托管服务启动后触发，因此这里等待不会阻塞宿主启动本身。
        if (applicationLifetime.ApplicationStarted.IsCancellationRequested)
        {
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            applicationLifetime.ApplicationStarted);
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // 启动完成或进程停机都会走到这里，由调用方按 stoppingToken 判断。
        }
    }

    private async Task ReconcileWorkersAsync(CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var controllers = await db.Controllers.AsNoTracking()
            .Where(item => item.Enabled)
            .ToListAsync(cancellationToken);
        var currentIds = controllers.Select(item => item.Id).ToHashSet();

        // 删除、停用或连接参数变化时先停止旧任务，再按最新配置创建工作任务。
        foreach (var removedId in _workers.Keys.Where(id => !currentIds.Contains(id)).ToArray())
        {
            await StopWorkerAsync(removedId);
        }

        foreach (var controller in controllers)
        {
            var signature = GetSignature(controller);
            if (_workers.TryGetValue(controller.Id, out var existing) &&
                (existing.Signature != signature || existing.Task.IsCompleted))
            {
                await StopWorkerAsync(controller.Id);
            }

            if (!_workers.ContainsKey(controller.Id))
            {
                var workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var task = RunControllerAsync(controller, workerCancellation.Token);
                _workers[controller.Id] = new WorkerHandle(signature, workerCancellation, task);
            }
        }
    }

    private async Task RunControllerAsync(Controller controller, CancellationToken cancellationToken)
    {
        // 网络故障采用有上限的指数退避，避免离线设备导致紧密重试。
        var delay = TimeSpan.FromSeconds(2);
        // 跟踪是否已发出「已连接」，用于把异常归类为连接失败、超时还是断线。
        var connected = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            IControllerAdapter? adapter = null;
            trafficMonitor.RecordEvent(controller.Id, $"开始连接 {controller.Host}:{controller.Port}");
            try
            {
                adapter = adapterFactory.Create(controller);
                adapter.JoinUpdated += update => PersistJoinUpdateAsync(controller.Id, update, cancellationToken);
                adapter.StateRefreshCompleted += reported => ReconcileStateAsync(controller.Id, reported, cancellationToken);
                adapter.TrafficRecorded += frame =>
                {
                    trafficMonitor.Record(controller.Id, frame);
                    return Task.CompletedTask;
                };
                await adapter.ConnectAsync(cancellationToken);
                connected = true;
                _connectedAdapters[controller.Id] = adapter;
                await stateStore.SetConnectionAsync(controller.Id, true, null, cancellationToken);
                trafficMonitor.RecordEvent(controller.Id, "已连接");
                delay = TimeSpan.FromSeconds(2);
                await adapter.RunAsync(cancellationToken);
                throw new IOException("CIP 连接已断开，正在重试。");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Controller {ControllerId} connection failed; retrying.", controller.Id);
                // 界面会直接显示该原因，框架与系统生成的英文提示统一转为中文。
                var reason = exception switch
                {
                    SocketException socket => $"无法连接中控（{socket.SocketErrorCode}）。",
                    OperationCanceledException => "连接中控超时或已取消。",
                    _ => exception.Message
                };
                var timedOut = exception is OperationCanceledException ||
                    exception is SocketException { SocketErrorCode: SocketError.TimedOut };
                trafficMonitor.RecordEvent(
                    controller.Id,
                    connected ? $"连接断开：{reason}"
                        : timedOut ? $"连接超时：{reason}"
                        : $"连接失败：{reason}");
                connected = false;
                await SetConnectionSafelyAsync(controller.Id, false, reason);
            }
            finally
            {
                _connectedAdapters.TryRemove(controller.Id, out _);
                if (adapter is not null)
                {
                    await adapter.DisposeAsync();
                }
            }

            try
            {
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        if (connected)
        {
            trafficMonitor.RecordEvent(controller.Id, "连接断开：连接已停止。");
        }

        await SetConnectionSafelyAsync(controller.Id, false, "连接已停止。");
    }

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
        catch (Exception exception)
        {
            logger.LogError(exception, "Controller worker {ControllerId} ended unexpectedly.", controllerId);
        }
        finally
        {
            worker.Cancellation.Dispose();
        }

        await SetConnectionSafelyAsync(controllerId, false, "连接已停止。");
    }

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

    private async Task PersistJoinUpdateAsync(Guid controllerId, AdapterJoinUpdate update, CancellationToken cancellationToken)
    {
        try
        {
            await joinStatePipeline.EnqueueAsync(controllerId, update, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            stateStore.LogUpdateFailure(controllerId, exception);
        }
    }

    private async Task ReconcileStateAsync(
        Guid controllerId,
        IReadOnlyCollection<int> reportedJoinNumbers,
        CancellationToken cancellationToken)
    {
        try
        {
            await joinStatePipeline.ReconcileAsync(controllerId, reportedJoinNumbers, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            stateStore.LogUpdateFailure(controllerId, exception);
        }
    }

    private static string GetSignature(Controller controller) =>
        $"{controller.AdapterType}|{controller.Host}|{controller.Port}|{controller.Ipid}";

    private sealed record WorkerHandle(string Signature, CancellationTokenSource Cancellation, Task Task);
}
