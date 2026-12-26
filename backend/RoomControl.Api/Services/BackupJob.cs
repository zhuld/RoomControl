using Quartz;

namespace RoomControl.Api.Services;

/// <summary>每日定时备份数据库；失败只记录日志，不阻塞调度器。</summary>
/// <summary>执行Backup Job的定时或后台任务。</summary>
/// <summary>执行Backup Job的具体处理。</summary>
/// <summary>执行Backup Job的定时或后台任务。</summary>
/// <summary>执行Backup Job的具体处理。</summary>
[DisallowConcurrentExecution]
public sealed class BackupJob(
    BackupService backupService,
    ILogger<BackupJob> logger) : IJob
{
    /// <summary>执行执行Execute处理。</summary>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await backupService.CreateAsync(cancellationToken);
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Scheduled database backup failed.");
        }
    }
}
