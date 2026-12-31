using Quartz;

namespace RoomControl.Api.Services;

/// <summary>按站点设置清理过期的录像回收站文件。</summary>
/// <remarks>通过 Quartz 周期触发；同一任务禁止并发执行，避免与手动清理同时操作回收站。</remarks>
[DisallowConcurrentExecution]
public sealed class RecordingTrashCleanupJob(
    IMediaService recordings,
    ILogger<RecordingTrashCleanupJob> logger) : IJob
{
    /// <summary>执行一次过期回收站清理；失败只记录日志，等待下次调度重试。</summary>
    /// <param name="context">Quartz 执行上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await recordings.PurgeExpiredTrashAsync(cancellationToken);
        }
        // 清理失败记录错误后不向 Quartz 重抛，避免影响后续周期调度；取消异常单独放行。
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Failed to clean up recording trash.");
        }
    }
}
