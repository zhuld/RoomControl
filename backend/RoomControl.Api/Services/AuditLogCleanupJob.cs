using Quartz;

namespace RoomControl.Api.Services;

/// <summary>Quartz 每日任务：按站点设置清理过期的操作日志。</summary>
/// <summary>执行Audit Log Cleanup Job的定时或后台任务。</summary>
/// <summary>执行Audit Log Cleanup Job的具体处理。</summary>
/// <summary>执行Audit Log Cleanup Job的定时或后台任务。</summary>
/// <summary>执行Audit Log Cleanup Job的具体处理。</summary>
[DisallowConcurrentExecution]
public sealed class AuditLogCleanupJob(
    /// <summary>日志保留与清理服务。</summary>
    AuditLogRetentionService retentionService,
    /// <summary>日志记录器。</summary>
    ILogger<AuditLogCleanupJob> logger) : IJob
{
    /// <summary>执行清理作业。</summary>
    /// <param name="context">Quartz 作业上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            // deleted：保存deleted值。
            var deleted = await retentionService.PurgeExpiredAsync(cancellationToken);
            if (deleted > 0)
            {
                logger.LogInformation("Purged {Count} expired audit log entries.", deleted);
            }
        }
        // exception：当前捕获并用于诊断的异常对象。
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // 清理失败不阻塞后续调度；下次执行仍会按当前保留天数重试。
            logger.LogWarning(exception, "Failed to purge expired audit log entries.");
        }
    }
}
