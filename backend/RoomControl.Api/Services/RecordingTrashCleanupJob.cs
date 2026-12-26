using Quartz;

namespace RoomControl.Api.Services;

/// <summary>按站点设置清理过期的录像回收站文件。</summary>
/// <summary>执行Recording Trash Cleanup Job的定时或后台任务。</summary>
/// <summary>执行Recording Trash Cleanup Job的具体处理。</summary>
/// <summary>执行Recording Trash Cleanup Job的定时或后台任务。</summary>
/// <summary>执行Recording Trash Cleanup Job的具体处理。</summary>
[DisallowConcurrentExecution]
public sealed class RecordingTrashCleanupJob(
    CameraRecordingService recordings,
    ILogger<RecordingTrashCleanupJob> logger) : IJob
{
    /// <summary>执行执行Execute处理。</summary>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await recordings.PurgeExpiredTrashAsync(cancellationToken);
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Failed to clean up recording trash.");
        }
    }
}
