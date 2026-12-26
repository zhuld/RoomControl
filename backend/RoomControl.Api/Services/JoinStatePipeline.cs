using System.Threading.Channels;
using RoomControl.Gateway;

namespace RoomControl.Api.Services;

/// <summary>
/// 串行处理 CIP 状态写入：连续到达的 Join 更新合并成一次数据库提交，
/// 状态回放结束的纠正命令严格排在之前所有更新之后执行。
/// </summary>
public sealed class JoinStatePipeline(
    ControllerStateStore stateStore,
    ILogger<JoinStatePipeline> logger) : BackgroundService
{
    /// <summary>编译时常量；初始化值为 500。</summary>
    private const int MaxBatchSize = 500;
    /// <summary>保存用于Shutdown Drain Timeout的类型级状态。</summary>
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);
    /// <summary>保存所属实例的commands状态。</summary>
    private readonly Channel<Command> _commands = Channel.CreateBounded<Command>(
        new BoundedChannelOptions(10_000)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    /// <summary>执行Enqueue的具体处理。</summary>
    public ValueTask EnqueueAsync(Guid controllerId, AdapterJoinUpdate update, CancellationToken cancellationToken) =>
        _commands.Writer.WriteAsync(new UpdateCommand(controllerId, update), cancellationToken);

    /// <summary>等待此前排队的更新全部落库后，再执行未上报状态的纠正。</summary>
    public async Task ReconcileAsync(
        Guid controllerId,
        IReadOnlyCollection<int> reportedJoinNumbers,
        CancellationToken cancellationToken)
    {
        // completion：保存completion值。
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _commands.Writer.WriteAsync(new ReconcileCommand(controllerId, reportedJoinNumbers, completion), cancellationToken);
        await completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>等待所有已排队命令处理完成；主要用于测试和优雅停机。</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        // completion：保存completion值。
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _commands.Writer.WriteAsync(new FlushCommand(completion), cancellationToken);
        await completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>执行执行Execute处理。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _commands.Reader.WaitToReadAsync(stoppingToken))
            {
                // batch：保存batch值。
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
                    // exception：当前捕获并用于诊断的异常对象。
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

    /// <summary>执行停止Stop处理。</summary>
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

    /// <summary>执行Process Batch的具体处理。</summary>
    private async Task ProcessBatchAsync(List<Command> batch, CancellationToken cancellationToken)
    {
        // updates：新创建的 待批量执行的数据库更新列表。
        var updates = new List<UpdateCommand>();
        // command：当前循环迭代出的元素。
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
                    // exception：当前捕获并用于诊断的异常对象。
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

    /// <summary>执行Fail Batch的具体处理。</summary>
    private static void FailBatch(List<Command> batch, Exception exception)
    {
        // command：当前循环迭代出的元素。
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

    /// <summary>保存Updates。</summary>
    private async Task SaveUpdatesAsync(List<UpdateCommand> updates, CancellationToken cancellationToken)
    {
        // group：当前循环迭代出的元素。
        foreach (var group in updates.GroupBy(update => update.ControllerId))
        {
            try
            {
                await stateStore.SaveJoinUpdatesAsync(
                    group.Key,
                    group.Select(update => update.Update).ToList(),
                    cancellationToken);
            }
            // exception：当前捕获并用于诊断的异常对象。
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "批量保存中控 {ControllerId} 的 Join 状态失败", group.Key);
                throw;
            }
        }
    }

    /// <summary>表示Command相关的数据和职责。</summary>
    private abstract record Command;

    /// <summary>表示Update Command相关的数据和职责。</summary>
    /// <summary>更新Command。</summary>
    private sealed record UpdateCommand(Guid ControllerId, AdapterJoinUpdate Update) : Command;

    /// <summary>表示Reconcile Command相关的数据和职责。</summary>
    /// <summary>执行Reconcile Command的具体处理。</summary>
    private sealed record ReconcileCommand(
        Guid ControllerId,
        IReadOnlyCollection<int> ReportedJoinNumbers,
        TaskCompletionSource Completion) : Command;

    /// <summary>表示Flush Command相关的数据和职责。</summary>
    /// <summary>执行Flush Command的具体处理。</summary>
    private sealed record FlushCommand(TaskCompletionSource Completion) : Command;
}
