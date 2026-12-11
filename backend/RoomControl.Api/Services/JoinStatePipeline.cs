using System.Threading.Channels;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

/// <summary>
/// 串行处理 CIP 状态写入：连续到达的 Join 更新合并成一次数据库提交，
/// 状态回放结束的纠正命令严格排在之前所有更新之后执行。
/// </summary>
public sealed class JoinStatePipeline(
    ControllerStateStore stateStore,
    ILogger<JoinStatePipeline> logger) : BackgroundService
{
    private const int MaxBatchSize = 500;
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);
    private readonly Channel<Command> _commands = Channel.CreateBounded<Command>(
        new BoundedChannelOptions(10_000)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    public ValueTask EnqueueAsync(Guid controllerId, AdapterJoinUpdate update, CancellationToken cancellationToken) =>
        _commands.Writer.WriteAsync(new UpdateCommand(controllerId, update), cancellationToken);

    /// <summary>等待此前排队的更新全部落库后，再执行未上报状态的纠正。</summary>
    public async Task ReconcileAsync(
        Guid controllerId,
        IReadOnlyCollection<int> reportedJoinNumbers,
        CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _commands.Writer.WriteAsync(new ReconcileCommand(controllerId, reportedJoinNumbers, completion), cancellationToken);
        await completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>等待所有已排队命令处理完成；主要用于测试和优雅停机。</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _commands.Writer.WriteAsync(new FlushCommand(completion), cancellationToken);
        await completion.Task.WaitAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _commands.Reader.WaitToReadAsync(stoppingToken))
            {
                var batch = new List<Command>(MaxBatchSize);
                while (batch.Count < MaxBatchSize && _commands.Reader.TryRead(out var command))
                {
                    batch.Add(command);
                }

                if (batch.Count > 0)
                {
                    try
                    {
                        await ProcessBatchAsync(batch, stoppingToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogError(exception, "处理 Join 状态管道批次失败");
                        FailBatch(batch, exception);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // 先停止接收新命令并排空队列，避免停机时丢失最后一批状态；
        // 但排空必须有上限，数据库被长时间占用时不能让停机无限等待。
        _commands.Writer.TryComplete();
        if (ExecuteTask is { } executeTask)
        {
            try
            {
                await executeTask.WaitAsync(ShutdownDrainTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                logger.LogWarning(
                    "Join 状态管道在 {Seconds} 秒内未排空，剩余状态更新可能丢失。",
                    ShutdownDrainTimeout.TotalSeconds);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await base.StopAsync(cancellationToken);
    }

    private async Task ProcessBatchAsync(List<Command> batch, CancellationToken cancellationToken)
    {
        var updates = new List<UpdateCommand>();
        foreach (var command in batch)
        {
            if (command is UpdateCommand update)
            {
                updates.Add(update);
                continue;
            }

            // 屏障命令之前的更新先落库，保证回放纠正看到最新快照。
            await SaveUpdatesAsync(updates, cancellationToken);
            updates.Clear();

            switch (command)
            {
                case ReconcileCommand reconcile:
                    try
                    {
                        await stateStore.ReconcileStateSnapshotsAsync(
                            reconcile.ControllerId,
                            reconcile.ReportedJoinNumbers,
                            cancellationToken);
                        reconcile.Completion.TrySetResult();
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogError(exception, "纠正中控 {ControllerId} 的未上报状态失败", reconcile.ControllerId);
                        reconcile.Completion.TrySetException(exception);
                    }

                    break;
                case FlushCommand flush:
                    flush.Completion.TrySetResult();
                    break;
            }
        }

        await SaveUpdatesAsync(updates, cancellationToken);
    }

    private static void FailBatch(List<Command> batch, Exception exception)
    {
        foreach (var command in batch)
        {
            switch (command)
            {
                case ReconcileCommand reconcile:
                    reconcile.Completion.TrySetException(exception);
                    break;
                case FlushCommand flush:
                    flush.Completion.TrySetException(exception);
                    break;
            }
        }
    }

    private async Task SaveUpdatesAsync(List<UpdateCommand> updates, CancellationToken cancellationToken)
    {
        foreach (var group in updates.GroupBy(update => update.ControllerId))
        {
            try
            {
                await stateStore.SaveJoinUpdatesAsync(
                    group.Key,
                    group.Select(update => update.Update).ToList(),
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 单批写入失败不应终止整个管道，后续命令仍需继续处理。
                logger.LogError(exception, "批量保存中控 {ControllerId} 的 Join 状态失败", group.Key);
            }
        }
    }

    private abstract record Command;

    private sealed record UpdateCommand(Guid ControllerId, AdapterJoinUpdate Update) : Command;

    private sealed record ReconcileCommand(
        Guid ControllerId,
        IReadOnlyCollection<int> ReportedJoinNumbers,
        TaskCompletionSource Completion) : Command;

    private sealed record FlushCommand(TaskCompletionSource Completion) : Command;
}
