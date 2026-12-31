using Quartz;

namespace RoomControl.Api.Services;

/// <summary>每日定时备份数据库；失败只记录日志，不阻塞调度器，上一轮未结束时不会并发触发。</summary>
[DisallowConcurrentExecution]
public sealed class BackupJob(
    /// <summary>数据库备份服务。</summary>
    BackupService backupService,
    /// <summary>日志记录器。</summary>
    ILogger<BackupJob> logger) : IJob
{
    /// <summary>执行一次计划备份；非取消除异常仅记录错误日志，避免中断后续调度。</summary>
    /// <param name="context">Quartz 作业上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await backupService.CreateAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Scheduled database backup failed.");
        }
    }
}
