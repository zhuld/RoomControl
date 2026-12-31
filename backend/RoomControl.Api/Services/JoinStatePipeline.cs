using System.Threading.Channels;
using RoomControl.Gateway;

namespace RoomControl.Api.Services;

/// <summary>
/// 串行处理 CIP 状态写入：连续到达的 Join 更新合并成一次数据库提交，
/// 状态回放结束的纠正命令严格排在之前所有更新之后执行。
/// </summary>
/// <remarks>
/// 所有命令进入容量 10,000 的有界单读者队列，写入方在队列满时异步等待；后台循环每批最多取 500 条，
/// 按顺序执行更新与 Reconcile/Flush 屏障，保证纠正命令看到此前全部状态已落库。
/// </remarks>
public sealed class JoinStatePipeline(
    ControllerStateStore stateStore,
    ILogger<JoinStatePipeline> logger) : BackgroundService
{
    /// <summary>单批最多处理的命令数量，用于限制单次批量写入规模。</summary>
    private const int MaxBatchSize = 500;
    /// <summary>停机时等待队列排空的最长时间；超时后放弃剩余更新并记录告警。</summary>
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);
    /// <summary>有界命令队列；满时写入方异步等待，避免状态更新无限堆积占用内存。</summary>
    private readonly Channel<Command> _commands = Channel.CreateBounded<Command>(
        new BoundedChannelOptions(10_000)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    /// <summary>将一次中控 Join 状态更新排入队列。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="update">网关适配器上报的 Join 更新。</param>
    /// <param name="cancellationToken">队列已满时取消排队。</param>
    /// <returns>入队后完成的任务。</returns>
    public ValueTask EnqueueAsync(Guid controllerId, AdapterJoinUpdate update, CancellationToken cancellationToken) =>
        _commands.Writer.WriteAsync(new UpdateCommand(controllerId, update), cancellationToken);

    /// <summary>等待此前排队的更新全部落库后，再执行未上报状态的纠正。</summary>
    /// <param name="controllerId">中控主键。</param>
    /// <param name="reportedJoinNumbers">状态回放中已上报的 Join 编号集合。</param>
    /// <param name="cancellationToken">等待屏障完成时的取消令牌。</param>
    /// <remarks>纠正命令作为队列屏障执行，纠正失败会把异常回传给调用方。</remarks>
    public async Task ReconcileAsync(
        Guid controllerId,
        IReadOnlyCollection<int> reportedJoinNumbers,
        CancellationToken cancellationToken)
    {
        // 先入队屏障命令，再异步等待其完成，确保之前的更新已先落库。
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _commands.Writer.WriteAsync(new ReconcileCommand(controllerId, reportedJoinNumbers, completion), cancellationToken);
        await completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>等待所有已排队命令处理完成；主要用于测试和优雅停机。</summary>
    /// <param name="cancellationToken">等待屏障完成时的取消令牌。</param>
    /// <returns>此前全部命令处理完成后完成的任务。</returns>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        // 插入 Flush 屏障并等待其完成，等价于等待此前所有更新与纠正结束。
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _commands.Writer.WriteAsync(new FlushCommand(completion), cancellationToken);
        await completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>后台循环：批量读取队列命令并串行处理，直到队列完成或停机取消。</summary>
    /// <param name="stoppingToken">宿主停机取消令牌。</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _commands.Reader.WaitToReadAsync(stoppingToken))
            {
                // 尽量凑满一批再处理，减少数据库往返；TryRead 只读取当前已入队的命令。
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
                        // 单批失败不终止后台循环；先记录日志并通知本批等待响应的屏障命令。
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

    /// <summary>停机时先完成队列写入端，并在限定时间内等待后台排空已入队命令。</summary>
    /// <param name="cancellationToken">宿主停机取消令牌。</param>
    /// <returns>排空等待结束并完成基类停止后完成的任务。</returns>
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

    /// <summary>按队列顺序处理一批命令：连续更新累积后批量落库，遇到屏障命令先落库再执行屏障动作。</summary>
    /// <param name="batch">本批命令列表。</param>
    /// <param name="cancellationToken">数据库操作取消令牌。</param>
    private async Task ProcessBatchAsync(List<Command> batch, CancellationToken cancellationToken)
    {
        // 收集屏障命令之前连续到达的更新，遇到屏障或批次结束时统一落库。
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
                        // 纠正失败只通知当前等待者，不中断批次内后续屏障命令。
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

    /// <summary>批次处理异常时，通知批内所有等待响应的屏障命令失败，避免调用方永久等待。</summary>
    /// <param name="batch">失败的批次命令列表。</param>
    /// <param name="exception">导致批次失败的异常。</param>
    private static void FailBatch(List<Command> batch, Exception exception)
    {
        // 普通更新命令没有等待者，只需通知 Reconcile 与 Flush 屏障。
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

    /// <summary>按中控分组批量保存 Join 状态更新；保存失败时记录日志并继续向上抛出。</summary>
    /// <param name="updates">待保存的更新列表，可为空。</param>
    /// <param name="cancellationToken">数据库操作取消令牌。</param>
    private async Task SaveUpdatesAsync(List<UpdateCommand> updates, CancellationToken cancellationToken)
    {
        // 同一中控的多次更新合并为一次 SaveJoinUpdatesAsync 调用，减少事务开销。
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
                logger.LogError(exception, "批量保存中控 {ControllerId} 的 Join 状态失败", group.Key);
                throw;
            }
        }
    }

    /// <summary>队列命令基类。</summary>
    private abstract record Command;

    /// <summary>一次 Join 状态更新命令。</summary>
    /// <param name="ControllerId">中控主键。</param>
    /// <param name="Update">适配器上报的 Join 更新。</param>
    private sealed record UpdateCommand(Guid ControllerId, AdapterJoinUpdate Update) : Command;

    /// <summary>状态回放结束后的纠正屏障命令。</summary>
    /// <param name="ControllerId">中控主键。</param>
    /// <param name="ReportedJoinNumbers">已上报的 Join 编号集合。</param>
    /// <param name="Completion">等待此前更新落库及纠正执行完成的完成源。</param>
    private sealed record ReconcileCommand(
        Guid ControllerId,
        IReadOnlyCollection<int> ReportedJoinNumbers,
        TaskCompletionSource Completion) : Command;

    /// <summary>排空屏障命令，用于等待此前所有命令处理完成。</summary>
    /// <param name="Completion">等待队列排空的完成源。</param>
    private sealed record FlushCommand(TaskCompletionSource Completion) : Command;
}
