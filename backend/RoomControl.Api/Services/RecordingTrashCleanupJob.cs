using Quartz;

namespace RoomControl.Api.Services;

/// <summary>按站点设置清理过期的录像回收站文件。</summary>
[DisallowConcurrentExecution]
public sealed class RecordingTrashCleanupJob(
    CameraRecordingService recordings,
    ILogger<RecordingTrashCleanupJob> logger) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await recordings.PurgeExpiredTrashAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Failed to clean up recording trash.");
        }
    }
}
