using Quartz;

namespace RoomControl.Api.Services;

/// <summary>每日定时备份数据库；失败只记录日志，不阻塞调度器。</summary>
[DisallowConcurrentExecution]
public sealed class BackupJob(
    BackupService backupService,
    ILogger<BackupJob> logger) : IJob
{
    public async Task Execute(IJobExecutionContext context)
    {
        try
        {
            await backupService.CreateAsync(context.CancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Scheduled database backup failed.");
        }
    }
}
